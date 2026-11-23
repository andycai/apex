#!/usr/bin/env python3
"""离线严格校验 proto 注释 <-> msg_ids.json，并模拟 Source Generator 的产出。

    python3 tools/check_contract.py

沙盒/CI 没有 .NET SDK 时用它兜底；有 SDK 时生成器会在编译期再做一次同样的校验。
--emit 参数会把生成器「应该产出」的 C# 打印到 generated/preview/ 便于人工比对。

它多管两件生成器管不到的事：
  1. 编号必须落在 msg_ids.json 声明的号段内，且号段之间不重叠。
  2. 登录契约的字段形状、号值、角色与应答号与游戏端（`next` 仓库）逐项比对。两仓并列检出时它是硬校验，
     单独检出 `nexts` 时明确 skip 并打印原因——跳过必须是可见的。
"""
from __future__ import annotations

import json
import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROTO = ROOT / "proto" / "messages.proto"
SPEC = ROOT / "proto" / "msg_ids.json"

VALID_KINDS = {"rpc_req", "rpc_resp", "notify", "push", "internal"}

# 契约所有权在游戏端：这些消息的形状以那份 proto 为准，这里只是对端副本。
# 键是双方共用的消息名，值不重要（只为可读）。
GAME_OWNED_MESSAGES = ("C2G_LoginRequest", "G2C_LoginResponse")
# 号表侧的归属：号值、角色、应答号同样以游戏端为准。G2C_LoginPush 只出现在号表里，
# 不在上面那张 message 名单里，得单独列。
GAME_OWNED_IDS = GAME_OWNED_MESSAGES + ("G2C_LoginPush",)
GAME_OWNED_ENUMS = ("ErrorCode",)

# 两仓并列检出的默认位置；不在这个布局下用环境变量指过去。
GAME_PROTO_ROOT = Path(os.environ.get(
    "NEXT_PROTO_ROOT", ROOT.parent / "next" / "UnityProject" / "Assets" / "Proto"))

MESSAGE_RE = re.compile(r"^message\s+(\w+)\s*\{")
ENUM_RE = re.compile(r"^enum\s+(\w+)\s*\{")
FIELD_RE = re.compile(r"^(?:(repeated|optional|required)\s+)?([\w.]+)\s+(\w+)\s*=\s*(\d+)\s*(?:\[[^\]]*\]\s*)?;")
ENUM_VALUE_RE = re.compile(r"^([A-Z][A-Z0-9_]*)\s*=\s*(\d+)\s*;")


def parse_id(raw: str | int) -> int:
    """号表里的编号：十进制字符串 / 整数 / 0x 十六进制串都接受。"""
    if isinstance(raw, int):
        return raw
    text = raw.strip()
    return int(text, 16) if text.lower().startswith("0x") else int(text, 10)


def parse_proto(path: Path = PROTO) -> tuple[dict[str, dict[str, str | None]], dict[str, dict[str, int]]]:
    """返回 (消息 -> {kind, resp}, 枚举 -> {值名: 数值})。"""
    messages: dict[str, dict[str, str | None]] = {}
    enums: dict[str, dict[str, int]] = {}
    pending_kind: str | None = None
    pending_resp: str | None = None
    pending_range: str | None = None
    block: str | None = None      # 当前所在的 message / enum 名
    enum_values: dict[str, int] = {}
    depth = 0

    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if line.startswith("//"):
            if "@kind" in line:
                tail = line.split("@kind", 1)[1].strip()
                found = re.match(r"\w+", tail)
                pending_kind = found.group(0) if found else None
            if "@resp" in line:
                tail = line.split("@resp", 1)[1].strip()
                found = re.match(r"\w+", tail)
                pending_resp = found.group(0) if found else None
            if "@range" in line:
                tail = line.split("@range", 1)[1].strip()
                found = re.match(r"\w+", tail)
                pending_range = found.group(0) if found else None
            continue

        if block is None:
            matched = MESSAGE_RE.match(line)
            if matched:
                messages[matched.group(1)] = {"kind": pending_kind, "resp": pending_resp,
                                              "range": pending_range}
                pending_kind = pending_resp = pending_range = None
                block, depth = "message", line.count("{") - line.count("}")
                continue
            matched = ENUM_RE.match(line)
            if matched:
                block, enum_values = "enum", {}
                enums[matched.group(1)] = enum_values
                depth = line.count("{") - line.count("}")
                continue
            continue

        # 块内：只收顶层字段 / 枚举值，块结束时收尾
        if block == "message" and depth == 1:
            matched = FIELD_RE.match(line)
            if matched:
                pass  # 字段形状由 compare_shape 单独解析，这里只跟进花括号
        if block == "enum" and depth == 1:
            matched = ENUM_VALUE_RE.match(line)
            if matched:
                enum_values[matched.group(1)] = int(matched.group(2))
        depth += line.count("{") - line.count("}")
        if depth <= 0:
            block = None
        continue

    return messages, enums


def parse_fields(path: Path) -> dict[str, list[tuple[int, str, str, str]]]:
    """message -> [(编号, 字段名, 归一化类型, 基数/存在性)]。"""
    out: dict[str, list[tuple[int, str, str, str]]] = {}
    current: str | None = None
    depth = 0
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if line.startswith("//"):
            continue
        if current is None:
            matched = MESSAGE_RE.match(line)
            if matched:
                current = matched.group(1)
                out[current] = []
                depth = line.count("{") - line.count("}")
            continue
        if depth == 1:
            matched = FIELD_RE.match(line)
            if matched:
                out[current].append((int(matched.group(4)), matched.group(3),
                                     matched.group(2).split(".")[-1], matched.group(1) or "implicit"))
            elif "=" in line and not line.startswith(("option ", "reserved ")):
                raise ValueError(f"{path}: {current} 字段形状不支持，禁止跳过校验：{line}")
        depth += line.count("{") - line.count("}")
        if depth <= 0:
            current = None
    return out


def compare_shape(errors: list[str], notes: list[str]) -> None:
    """与游戏端的登录契约逐字段比对。缺那仓时明确 skip。"""
    game_proto = GAME_PROTO_ROOT / "login" / "login.proto"
    game_enum = GAME_PROTO_ROOT / "common" / "error_code.proto"
    if not game_proto.exists():
        notes.append(f"[skip] 跨仓登录契约比对：{game_proto} 不存在"
                     "（单独检出 nexts 时的正常情况；设 NEXT_PROTO_ROOT 可启用）")
        return

    ours = parse_fields(PROTO)
    theirs = parse_fields(game_proto)
    compared = 0
    for name in GAME_OWNED_MESSAGES:
        if name not in theirs:
            errors.append(f"{name}: 游戏端 login.proto 里没有这条消息，契约所有权已分叉")
            continue
        if name not in ours:
            errors.append(f"{name}: 本地 messages.proto 缺这条消息")
            continue
        mine, other = sorted(ours[name]), sorted(theirs[name])
        if mine != other:
            errors.append(f"{name}: 与游戏端字段形状不一致\n"
                          f"       本地 {mine}\n       游戏端 {other}")
        else:
            compared += 1

    if game_enum.exists():
        _, game_enums = parse_proto(game_enum)
        _, our_enums = parse_proto(PROTO)
        for name in GAME_OWNED_ENUMS:
            if name not in game_enums:
                errors.append(f"{name}: 游戏端 error_code.proto 里没有这个枚举")
            elif name not in our_enums:
                errors.append(f"{name}: 本地 messages.proto 缺这个枚举")
            elif game_enums[name] != our_enums[name]:
                errors.append(f"{name}: 枚举值与游戏端不一致\n"
                              f"       本地 {our_enums[name]}\n       游戏端 {game_enums[name]}")
            else:
                compared += 1
    else:
        notes.append(f"[skip] 错误码枚举比对：{game_enum} 不存在")

    if compared:
        notes.append(f"跨仓比对通过：{compared} 项（{', '.join(GAME_OWNED_MESSAGES)}"
                     f" + {'/'.join(GAME_OWNED_ENUMS)}）")


def compare_ids(errors: list[str], notes: list[str], ids: dict[str, int],
                proto: dict[str, dict[str, str | None]]) -> None:
    """与游戏端 msg_id.json 比对号值、角色与应答号。缺那仓时明确 skip。

    只比形状是不够的：两侧的 `C2G_LoginRequest` 字段一致、号值却差一位，症状是「请求没人应」，
    既不报错也不会让任何东西变红。角色与应答号同理——`rpc_req` 被改成 `push` 之后，
    服务端会等一个永远不来的应答。
    """
    game_table = GAME_PROTO_ROOT / "msg_id.json"
    if not game_table.exists():
        notes.append(f"[skip] 跨仓号表比对：{game_table} 不存在"
                     "（单独检出 nexts 时的正常情况；设 NEXT_PROTO_ROOT 可启用）")
        return

    try:
        game = json.loads(game_table.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        errors.append(f"游戏端 msg_id.json 不是合法 JSON：{exc}")
        return

    game_ids = {name: parse_id(str(raw)) for name, raw in game.get("ids", {}).items()}
    game_kinds = game.get("kinds", {})
    compared = 0
    for name in GAME_OWNED_IDS:
        if name not in game_ids:
            errors.append(f"{name}: 游戏端 msg_id.json 里没有这个协议号，契约所有权已分叉")
            continue
        if name not in ids:
            errors.append(f"{name}: 本地 msg_ids.json 缺这个协议号")
            continue
        if ids[name] != game_ids[name]:
            errors.append(f"{name}: 协议号与游戏端不一致（本地 {ids[name]}，游戏端 {game_ids[name]}）")
            continue

        declared = game_kinds.get(name)
        if not declared:
            errors.append(f"{name}: 游戏端 msg_id.json 的 kinds 里没有声明")
            continue

        mine = proto.get(name, {})
        if mine.get("kind") != declared.get("kind"):
            errors.append(f"{name}: 角色与游戏端不一致（本地 {mine.get('kind')}，"
                          f"游戏端 {declared.get('kind')}）")
            continue
        if (mine.get("resp") or None) != (declared.get("resp") or None):
            errors.append(f"{name}: 应答号与游戏端不一致（本地 {mine.get('resp')}，"
                          f"游戏端 {declared.get('resp')}）")
            continue
        compared += 1

    if compared:
        notes.append(f"跨仓号表比对通过：{compared} 项（{', '.join(GAME_OWNED_IDS)}）")


def check_ranges(errors: list[str], ids: dict[str, int], spec: dict,
                 proto: dict[str, dict[str, str | None]]) -> None:
    ranges = spec.get("ranges")
    if not ranges:
        errors.append("msg_ids.json 缺 ranges：没有号段就无法判断新编号是否越界")
        return

    spans = {}
    ordered = []
    for name, pair in ranges.items():
        if not (isinstance(pair, list) and len(pair) == 2):
            errors.append(f"ranges.{name} 必须是 [低位, 高位]")
            continue
        low, high = int(pair[0]), int(pair[1])
        if low > high:
            errors.append(f"ranges.{name} 低位 {low} 大于高位 {high}")
        spans[name] = (low, high)
        ordered.append((low, high, name))

    ordered.sort()
    for i in range(1, len(ordered)):
        if ordered[i][0] <= ordered[i - 1][1]:
            errors.append(f"号段重叠：{ordered[i - 1][2]} {ordered[i - 1][0]}-{ordered[i - 1][1]} "
                          f"/ {ordered[i][2]} {ordered[i][0]}-{ordered[i][1]}")

    for name, value in ids.items():
        hit = [r for r in ordered if r[0] <= value <= r[1]]
        if not hit:
            errors.append(f"{name}={value} 不在任何号段内（可用号段见 msg_ids.json 的 ranges）")
            continue
        # 归属校验：消息声明的 @range 必须正是这个编号落进去的那一段。
        # 只校验「落在某段里」抓不到「把 C2G_LoginRequest 塞进 Quest 段」——那不会撞重号，但语义已经错位。
        meta = proto.get(name)
        if meta is None:
            continue  # extra_ids（热更示范消息）不在 .proto 里，没有 @range 可查
        declared = meta.get("range")
        if not declared:
            errors.append(f"{name}: 缺 // @range 注释（应写 {hit[0][2]}）")
        elif declared not in spans:
            errors.append(f"{name}: @range {declared} 不是 msg_ids.json 里声明的号段")
        elif not (spans[declared][0] <= value <= spans[declared][1]):
            errors.append(f"{name}={value} 声明在 {declared} 段，但该段是 "
                          f"{spans[declared][0]}-{spans[declared][1]}")


def main() -> int:
    try:
        spec = json.loads(SPEC.read_text(encoding="utf-8"))
    except FileNotFoundError:
        print(f"=== 契约校验失败 ===\n - 找不到 {SPEC}")
        return 1
    except json.JSONDecodeError as e:
        print(f"=== 契约校验失败 ===\n - {SPEC} 不是合法 JSON：{e}")
        return 1
    proto, _ = parse_proto()
    ids: dict[str, int] = {}
    for item in spec["proto_messages"] + spec.get("extra_ids", []):
        ids[item["name"]] = parse_id(item["id"])

    errors: list[str] = []
    warnings: list[str] = []
    notes: list[str] = []

    if not isinstance(spec.get("contract_version"), int) or spec["contract_version"] < 1:
        errors.append("msg_ids.json 缺 contract_version（正整数）：登录握手要靠它判断双方是否同一版契约")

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
            errors.append(f"MsgId {value} 重复：{owners[value]} / {name}")
        owners[value] = name

    for item in spec.get("extra_ids", []):
        if item.get("kind") == "rpc_req":
            resp = item.get("resp")
            if not resp or resp not in ids:
                errors.append(f"{item['name']}: extra rpc_req 的 resp 无效 ({resp})")
        if item.get("kind") and item["kind"] not in VALID_KINDS:
            errors.append(f"{item['name']}: extra 消息非法 kind={item['kind']}")

    check_ranges(errors, ids, spec, proto)
    compare_shape(errors, notes)
    compare_ids(errors, notes, ids, proto)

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

    print(f"contract_version {spec.get('contract_version')} | proto 消息 {len(proto)} 条 "
          f"| extra {len(extra_names)} 条 | MsgId {len(ids)} 个")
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

    for note in notes:
        print(note)
    if "--strict" in sys.argv:
        errors.extend(note for note in notes if note.startswith("[skip]"))
    for w in warnings:
        print(f"[warn] {w}")
    if errors:
        print("\n=== 契约校验失败 ===")
        for e in errors:
            print(" -", e)
        return 1
    print("=== 契约校验通过（proto 注释 / MsgId / 号段 / @resp 四者一致） ===")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
