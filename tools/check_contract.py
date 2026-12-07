#!/usr/bin/env python3
"""离线严格校验号表（msg_id.json）与 *.proto，并模拟 Source Generator 的判定。

    python3 tools/check_contract.py

沙盒/CI 没有 .NET SDK 时用它兜底；有 SDK 时生成器会在编译期再做一次同样的校验。
--emit 会把生成器「应该产出」的 C# 打印到 generated/preview/ 便于人工比对。

校验分工：号表负责编号、角色（kind）、应答号与号段；proto 负责消息形状与
csharp_namespace。两者都不写对方的职责——注释不参与解析，改了注释不会改变路由。

它多管两件生成器管不到的事：
  1. 编号必须落在声明的号段内，且号段之间不重叠。
  2. 登录契约的字段形状、号值、角色与应答号与游戏端（`next` 仓库）逐项比对。
     两仓并列检出时它是硬校验，单独检出 `apex` 时明确 skip 并打印原因——跳过必须是可见的。
"""
from __future__ import annotations

import json
import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROTO = ROOT / "proto" / "messages.proto"
SPEC = ROOT / "proto" / "msg_id.json"

VALID_KINDS = {"rpc_req", "rpc_resp", "notify", "push", "internal"}

# 契约所有权在游戏端：这些消息的形状以那份 proto 为准，这里只是对端副本。
GAME_OWNED_MESSAGES = ("C2G_LoginRequest", "G2C_LoginResponse")
# 号表侧的归属：号值、角色、应答号同样以游戏端为准。
GAME_OWNED_IDS = GAME_OWNED_MESSAGES + ("G2C_LoginPush",)
GAME_OWNED_ENUMS = ("ErrorCode",)

# 两仓并列检出的默认位置；不在这个布局下用环境变量指过去。
# 协议在 2026-11 从 next 的 Unity 工程里搬到仓库根的 Proto/：默认取新位置，
# 老检出（协议还在 UnityProject/Assets/Proto 下）自动回落到旧位置。
_NEXT = ROOT.parent / "next"
GAME_PROTO_CANDIDATES = (
    _NEXT / "Proto",
    _NEXT / "UnityProject" / "Assets" / "Proto",
)
GAME_PROTO_ROOT = Path(os.environ.get("NEXT_PROTO_ROOT") or next(
    (path for path in GAME_PROTO_CANDIDATES if path.is_dir()), GAME_PROTO_CANDIDATES[0]))

MESSAGE_RE = re.compile(r"^message\s+(\w+)\s*\{")
ENUM_RE = re.compile(r"^enum\s+(\w+)\s*\{")
FIELD_RE = re.compile(r"^(?:(repeated|optional|required)\s+)?([\w.]+)\s+(\w+)\s*=\s*(\d+)\s*(?:\[[^\]]*\]\s*)?;")
ENUM_VALUE_RE = re.compile(r"^([A-Z][A-Z0-9_]*)\s*=\s*(\d+)\s*;")
NAMESPACE_RE = re.compile(r"^option\s+csharp_namespace\s*=\s*\"([\w.]+)\"\s*;")


def parse_id(raw: str | int) -> int:
    """号表里的编号：十进制字符串 / 整数 / 0x 十六进制串都接受。"""
    if isinstance(raw, int):
        return raw
    text = raw.strip()
    return int(text, 16) if text.lower().startswith("0x") else int(text, 10)


def parse_messages(path: Path | None = None) -> set[str]:
    path = path or PROTO
    """proto 里声明的 message 名。形状由 parse_fields 单独解析。"""
    names: set[str] = set()
    for raw in path.read_text(encoding="utf-8").splitlines():
        matched = MESSAGE_RE.match(raw.strip())
        if matched:
            names.add(matched.group(1))
    return names


def parse_enum(path: Path) -> dict[str, dict[str, int]]:
    """enum 名 -> {值名: 数值}。只收顶层枚举值。"""
    enums: dict[str, dict[str, int]] = {}
    block: str | None = None
    depth = 0
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if line.startswith("//"):
            continue
        if block is None:
            matched = ENUM_RE.match(line)
            if matched:
                name = matched.group(1)
                block = name
                enums[name] = {}
                depth = line.count("{") - line.count("}")
            continue
        if depth == 1:
            matched = ENUM_VALUE_RE.match(line)
            if matched:
                enums[block][matched.group(1)] = int(matched.group(2))
        depth += line.count("{") - line.count("}")
        if depth <= 0:
            block = None
    return enums


def parse_namespace(path: Path | None = None) -> str | None:
    path = path or PROTO
    for raw in path.read_text(encoding="utf-8").splitlines():
        matched = NAMESPACE_RE.match(raw.strip())
        if matched:
            return matched.group(1)
    return None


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
                name = matched.group(1)
                current = name
                out[name] = []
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


def game_file(name: str) -> Path:
    """游戏端的某个 .proto。next 已把协议摊平到 Proto/ 根，老检出还在子目录里。"""
    flat = GAME_PROTO_ROOT / name
    if flat.exists():
        return flat
    nested = {"login.proto": "login/login.proto", "error_code.proto": "common/error_code.proto"}
    return GAME_PROTO_ROOT / nested.get(name, name)


def compare_shape(errors: list[str], notes: list[str], proto_path: Path | None = None) -> None:
    proto_path = proto_path or PROTO
    """与游戏端的登录契约逐字段比对。缺那仓时明确 skip。"""
    game_proto = game_file("login.proto")
    game_enum = game_file("error_code.proto")
    if not game_proto.exists():
        notes.append(f"[skip] 跨仓登录契约比对：{game_proto} 不存在"
                     "（单独检出 apex 时的正常情况；设 NEXT_PROTO_ROOT 可启用）")
        return

    ours = parse_fields(proto_path)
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
        game_enums = parse_enum(game_enum)
        our_enums = parse_enum(proto_path)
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
                kinds: dict[str, dict]) -> None:
    """与游戏端 msg_id.json 比对号值、角色与应答号。缺那仓时明确 skip。

    只比形状是不够的：两侧的 `C2G_LoginRequest` 字段一致、号值却差一位，症状是「请求没人应」，
    既不报错也不会让任何东西变红。角色与应答号同理——`rpc_req` 被改成 `push` 之后，
    服务端会等一个永远不来的应答。
    """
    game_table = GAME_PROTO_ROOT / "msg_id.json"
    if not game_table.exists():
        notes.append(f"[skip] 跨仓号表比对：{game_table} 不存在"
                     "（单独检出 apex 时的正常情况；设 NEXT_PROTO_ROOT 可启用）")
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
            errors.append(f"{name}: 本地 msg_id.json 缺这个协议号")
            continue
        if ids[name] != game_ids[name]:
            errors.append(f"{name}: 协议号与游戏端不一致（本地 {ids[name]}，游戏端 {game_ids[name]}）")
            continue

        declared = game_kinds.get(name)
        if not declared:
            errors.append(f"{name}: 游戏端 msg_id.json 的 kinds 里没有声明")
            continue

        mine = kinds.get(name, {})
        if mine.get("kind") != declared.get("kind"):
            errors.append(f"{name}: 角色与游戏端不一致（本地 {mine.get('kind')}，"
                          f"游戏端 {declared.get('kind')}）")
            continue
        if (mine.get("resp") or None) != (declared.get("resp") or None):
            errors.append(f"{name}: 应答号与游戏端不一致（本地 {mine.get('resp')}，"
                          f"游戏端 {declared.get('resp')}）")
            continue
        compared += 1

    also = ("runtime 二进制 / 客户端 _nextnet 配置" if compared == 0 else "")
    if compared:
        notes.append(f"跨仓号表比对通过：{compared} 项（{', '.join(GAME_OWNED_IDS)}）")
    elif also and not errors:
        notes.append("[skip] 跨仓号表比对：可比的协议号一个都没对上")


def check_ranges(errors: list[str], ids: dict[str, int], ranges: dict) -> None:
    if not ranges:
        errors.append("msg_id.json 缺 ranges：没有号段就无法判断新编号是否越界")
        return

    ordered = []
    for name, pair in ranges.items():
        if not (isinstance(pair, list) and len(pair) == 2):
            errors.append(f"ranges.{name} 必须是 [低位, 高位]")
            continue
        low, high = int(pair[0]), int(pair[1])
        if low > high:
            errors.append(f"ranges.{name} 低位 {low} 大于高位 {high}")
        ordered.append((low, high, name))

    ordered.sort()
    for i in range(1, len(ordered)):
        if ordered[i][0] <= ordered[i - 1][1]:
            errors.append(f"号段重叠：{ordered[i - 1][2]} {ordered[i - 1][0]}-{ordered[i - 1][1]} "
                          f"/ {ordered[i][2]} {ordered[i][0]}-{ordered[i][1]}")

    for name, value in ids.items():
        hit = [r for r in ordered if r[0] <= value <= r[1]]
        if not hit:
            errors.append(f"{name}={value} 不在任何号段内（可用号段见 msg_id.json 的 ranges）")


def validate(spec_path: Path | None = None, proto_path: Path | None = None
             ) -> tuple[dict, list[str], list[str], list[str]]:
    """跑完所有校验，返回 (号表, errors, warnings, notes)。不打印、不退出。

    拆出这一层是为了让变异测试能喂临时文件：main() 只负责打印和退出码，
    校验规则本身必须能被单测逐条钉住，否则「改了校验器」这件事无人复核。
    """
    spec_path = spec_path or SPEC
    proto_path = proto_path or PROTO
    spec = json.loads(spec_path.read_text(encoding="utf-8"))

    errors: list[str] = []
    warnings: list[str] = []
    notes: list[str] = []

    if not isinstance(spec.get("contract_version"), int) or spec["contract_version"] < 1:
        errors.append("msg_id.json 缺 contract_version（正整数）：登录握手要靠它判断双方是否同一版契约")

    messages = parse_messages(proto_path)
    ids: dict[str, int] = {}
    for name, raw in spec.get("ids", {}).items():
        try:
            ids[name] = parse_id(raw)
        except ValueError as e:
            errors.append(f"{name}: 编号 {raw!r} 无法解析（{e}）")
    kinds = spec.get("kinds", {})
    extra = set(spec.get("extra", []))
    # dto：.proto 里内嵌在消息里的结构。它们没编号、不单独发包，
    # 但没有这条清单，任何内嵌结构都会被当成「忘编号的路由消息」报错。
    dto = set(spec.get("dto", []))

    if not ids:
        errors.append("msg_id.json 的 ids 为空：没有任何协议号可比对")
    if not spec.get("constants_namespace"):
        errors.append("msg_id.json 缺 constants_namespace：生成代码的 MsgIds 类没有命名空间")

    # 号表里除了编号与角色，还要能分辨一条消息是不是「只在号表里存在」（热更模块自带的消息）。
    # 只在号表里又没写进 extra 的，是拼错名字或漏了管理，必须报错而不是跳过。
    for name in ids:
        if name not in messages and name not in extra:
            errors.append(f"{name}: msg_id.json 有编号，但 .proto 里没有这条 message 且不在 extra 里")
    for name in messages:
        if name not in ids and name not in dto:
            errors.append(f"{name}: .proto 里有 message，但 msg_id.json 没分配编号（内嵌结构请写进 dto）")
    for name in extra:
        if name not in ids:
            errors.append(f"{name}: extra 里点名了，但 ids 里没有编号")
    for name in dto:
        if name in ids:
            errors.append(f"{name}: 同时在 ids 与 dto 里 —— 有编号就会被路由，dto 只能列无编号的结构")
        elif name not in messages:
            errors.append(f"{name}: dto 里点名了，但没有任何 .proto 定义这条 message")

    for name in ids:
        meta = kinds.get(name)
        if not meta:
            errors.append(f"{name}: 缺 kinds 声明（没有角色就不知道默认标记位，按 Notify 猜会把应答当推送）")
            continue
        kind = meta.get("kind")
        if kind not in VALID_KINDS:
            errors.append(f"{name}: 非法 kind={kind}")
        if kind == "rpc_req":
            resp = meta.get("resp")
            if not resp:
                errors.append(f"{name}: rpc_req 缺 resp")
            elif resp not in ids:
                errors.append(f"{name}: resp 指向不存在的 {resp}")
            elif kinds.get(resp, {}).get("kind") != "rpc_resp":
                errors.append(f"{name}: resp {resp} 不是 rpc_resp")
        elif meta.get("resp"):
            errors.append(f"{name}: 只有 rpc_req 能声明 resp（当前 kind={kind}）")

    for name in kinds:
        if name not in ids:
            errors.append(f"kinds 里的 {name} 不在 ids 里（拼错名字时它是唯一的信号）")

    owners: dict[int, str] = {}
    for name, value in ids.items():
        if value in owners:
            errors.append(f"MsgId {value} 重复：{owners[value]} / {name}")
        owners[value] = name

    # proto 侧只被用到两件事：消息名与 csharp_namespace。
    ns = parse_namespace(proto_path)
    if not ns:
        errors.append("proto 缺 option csharp_namespace：DTO 类型无处落脚")
    if spec.get("csharp_namespace"):
        errors.append("msg_id.json 不该写 csharp_namespace：DTO 命名空间只由 proto 的 option 决定"
                      f"（号表写的是 {spec['csharp_namespace']}）；删掉号表那份")

    check_ranges(errors, ids, spec.get("ranges", {}))
    compare_shape(errors, notes, proto_path)
    compare_ids(errors, notes, ids, kinds)
    return spec, errors, warnings, notes


def main() -> int:
    spec_path = Path(os.environ.get("APEX_SPEC", SPEC))
    try:
        spec, errors, warnings, notes = validate(spec_path)
    except FileNotFoundError:
        print(f"=== 契约校验失败 ===\n - 找不到 {spec_path}")
        return 1
    except json.JSONDecodeError as e:
        print(f"=== 契约校验失败 ===\n - {spec_path} 不是合法 JSON：{e}")
        return 1

    ids = {name: parse_id(raw) for name, raw in spec.get("ids", {}).items()}
    kinds = spec.get("kinds", {})
    extra = set(spec.get("extra", []))
    dto = set(spec.get("dto", []))
    pairs = {n: m["resp"] for n, m in kinds.items()
             if m.get("kind") == "rpc_req" and m.get("resp")}

    print(f"contract_version {spec.get('contract_version')} | proto 消息 {len(parse_messages())} 条 "
          f"| extra {len(extra)} 条 | dto {len(dto)} 条 | MsgId {len(ids)} 个")
    print(f"rpc_req -> resp 配对 {len(pairs)} 组: " +
          ", ".join(f"{k}->{v}" for k, v in sorted(pairs.items())))
    print("kind 分布: " + ", ".join(
        f"{k}={sum(1 for v in kinds.values() if v.get('kind') == k)}" for k in sorted(VALID_KINDS)))

    if "--emit" in sys.argv:
        preview = ROOT / "generated" / "preview"
        preview.mkdir(parents=True, exist_ok=True)
        lines = ["// preview only — 真实产物由 Source Generator 在 obj/generated 生成", ""]
        lines.append("public static class MsgMeta_Preview {")
        lines.append("  // ResponseOf 由 msg_id.json 的 kinds.resp 推导，handler 注册不再手写 ResponseMsgId")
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
    print("=== 契约校验通过（msg_id.json 的编号/角色/号段 与 proto 的消息/namespace 一致） ===")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
