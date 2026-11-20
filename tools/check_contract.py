#!/usr/bin/env python3
"""离线严格校验 proto 注释 <-> msg_ids.json，并模拟 Source Generator 的产出。

    python3 tools/check_contract.py

沙盒/CI 没有 .NET SDK 时用它兜底；有 SDK 时生成器会在编译期再做一次同样的校验。
--emit 参数会把生成器「应该产出」的 C# 打印到 generated/preview/ 便于人工比对。
"""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROTO = ROOT / "proto" / "messages.proto"
SPEC = ROOT / "proto" / "msg_ids.json"

VALID_KINDS = {"rpc_req", "rpc_resp", "notify", "push", "internal"}


def parse_proto() -> dict[str, dict[str, str | None]]:
    out: dict[str, dict[str, str | None]] = {}
    pending_kind: str | None = None
    pending_resp: str | None = None
    for raw in PROTO.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if line.startswith("//"):
            if "@kind" in line:
                tail = line.split("@kind", 1)[1].strip()
                pending_kind = re.match(r"\w+", tail).group(0) if re.match(r"\w+", tail) else None
            if "@resp" in line:
                tail = line.split("@resp", 1)[1].strip()
                m = re.match(r"\w+", tail)
                pending_resp = m.group(0) if m else None
            continue
        m = re.match(r"^message\s+(\w+)\s*\{", line)
        if m:
            out[m.group(1)] = {"kind": pending_kind, "resp": pending_resp}
            pending_kind = pending_resp = None
    return out


def main() -> int:
    spec = json.loads(SPEC.read_text(encoding="utf-8"))
    proto = parse_proto()
    ids: dict[str, int] = {}
    for item in spec["proto_messages"] + spec.get("extra_ids", []):
        ids[item["name"]] = int(item["id"], 16)

    errors: list[str] = []
    warnings: list[str] = []

    for name, meta in proto.items():
        if meta["kind"] is None:
            errors.append(f"{name}: 缺 // @kind 注释")
        elif meta["kind"] not in VALID_KINDS:
            errors.append(f"{name}: 非法 @kind={meta['kind']}")
        if name not in ids:
            errors.append(f"{name}: .proto 有消息但 msg_ids.json 没分配编号")
        if meta["kind"] == "rpc_req":
            resp = meta["resp"]
            if not resp or resp not in proto:
                errors.append(f"{name}: rpc_req 的 @resp 缺失或指向不存在消息 ({resp})")
            elif proto.get(resp, {}).get("kind") != "rpc_resp":
                errors.append(f"{name}: @resp {resp} 不是 rpc_resp")

    extra_names = {i["name"] for i in spec.get("extra_ids", [])}
    for name in ids:
        if name not in proto and name not in extra_names:
            errors.append(f"{name}: msg_ids.json 有编号但 .proto 找不到 message")
    for name in spec["proto_messages"]:
        if name["name"] not in proto:
            errors.append(f"{name['name']}: 登记为 proto 消息但 .proto 里不存在")

    owners: dict[int, str] = {}
    for name, value in ids.items():
        if value in owners:
            errors.append(f"MsgId 0x{value:X} 重复：{owners[value]} / {name}")
        owners[value] = name

    for item in spec.get("extra_ids", []):
        if item.get("kind") == "rpc_req":
            resp = item.get("resp")
            if not resp or resp not in ids:
                errors.append(f"{item['name']}: extra rpc_req 的 resp 无效 ({resp})")
        if item.get("kind") and item["kind"] not in VALID_KINDS:
            errors.append(f"{item['name']}: extra 消息非法 kind={item['kind']}")

    # 模拟生成结果：@resp 配对表
    pairs = {n: m["resp"] for n, m in proto.items() if m["kind"] == "rpc_req" and m["resp"]}
    for item in spec.get("extra_ids", []):
        if item.get("kind") == "rpc_req" and item.get("resp"):
            pairs[item["name"]] = item["resp"]

    kinds = {}
    for name, meta in proto.items():
        kinds[name] = meta["kind"]
    for item in spec.get("extra_ids", []):
        kinds[item["name"]] = item.get("kind", "internal")

    print(f"proto 消息 {len(proto)} 条 | extra {len(extra_names)} 条 | MsgId {len(ids)} 个")
    print(f"rpc_req -> resp 配对 {len(pairs)} 组: " +
          ", ".join(f"{k}->{v}" for k, v in sorted(pairs.items())))
    print("kind 分布: " + ", ".join(
        f"{k}={sum(1 for v in kinds.values() if v == k)}" for k in sorted(VALID_KINDS)))

    if "--emit" in sys.argv:
        preview = ROOT / "generated" / "preview"
        preview.mkdir(parents=True, exist_ok=True)
        lines = ["// preview only — 真实产物由 Source Generator 在 obj/generated 生成", ""]
        lines.append("public static class MsgMeta_Preview {")
        lines.append("  // ResponseOf 由 @resp 推导，handler 注册不再手写 ResponseMsgId")
        for req, resp in sorted(pairs.items()):
            lines.append(f"  // MsgIds.{req} -> MsgIds.{resp}")
        lines.append("}")
        (preview / "MsgMeta.preview.cs").write_text("\n".join(lines) + "\n", encoding="utf-8")
        print(f"preview -> {preview.relative_to(ROOT)}/MsgMeta.preview.cs")

    for w in warnings:
        print(f"[warn] {w}")
    if errors:
        print("\n=== 契约校验失败 ===")
        for e in errors:
            print(" -", e)
        return 1
    print("=== 契约校验通过（proto 注释 / MsgId / @resp 三者一致） ===")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
