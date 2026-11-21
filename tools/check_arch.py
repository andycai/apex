#!/usr/bin/env python3
"""架构边界检查：把 ARCHITECTURE.md 里的稳定事实变成会变红的断言。

存在理由：文字纪律不会让任何人失败。下面每一条都对应一条已发布的稳定性事实，
阈值用「当前生产代码命中 0 处」校准过——所以新增一条命中就是真的越界，
不是风格偏好。
"""
from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "src"
SAMPLES = ROOT / "samples"
CORE = "src/NexTs.Core/"

# 仓储调用的前缀。必须容许三种写法，否则规则只看得到最规矩的那一种：
#   SaveAsync(...)            普通
#   SaveAsync<T>(...)         显式泛型实参      <- 原先漏
#   SaveAsync (...)、SaveAsync(id: ...)   空格与具名参数 <- 原先漏
# 实测：改之前这三种写法在 Core 里也全绿。
CALL = r"\b(?:LoadAsync|SaveAsync)\s*(?:<[^<>()]*>)?\s*\(\s*(?:\w+\s*:\s*)?"

# 扫描范围有两层，别把两者混成一个 True：
#   lambda p: True          -> src/ 与 samples/ 都查（纯行为约束，宿主里违规一样是违规）
#   p.startswith(CORE)      -> 只查 Core（分层约束，只对基底库有意义）
#   p.startswith("src/")    -> 跳过 samples（示范代码有意偏离框架纪律的地方，见各自 why）

RULES = [
    (
        "依赖方向（Core 不 using 外部实现）",
        r"^\s*(?:global\s+)?using (?:static\s+)?(MongoDB|Google\.Protobuf)",
        lambda p: p.startswith(CORE),
        "只允许 Core 之外的工程引用具体实现；Core 是零依赖基底。",
    ),
    (
        "队列有界（禁止 Channel.CreateUnbounded）",
        r"Channel\.CreateUnbounded",
        lambda p: True,
        "无界队列把内存交给对端控制；三条过载边界都是有界队列。",
    ),
    (
        "时间源收敛（只允许 Time/ 与 Persistence.Mongo 读墙钟）",
        r"DateTime(?:Offset)?\.(?:Utc)?Now|DateTime\.Today|Environment\.TickCount|Stopwatch\.GetTimestamp|\bTimeProvider\b",
        lambda p: p.startswith("src/") and not p.startswith((CORE + "Time/", "src/NexTs.Persistence.Mongo/")),
        "窗口到期与空闲回收必须走注入的 IClock，否则无法测、无法对齐。本地时间比 UTC 更禁；"
        "Stopwatch/TimeProvider 一并禁——同时存在两套时间抽象，就是下一次不一致的种子。"
        "（不管 samples：宿主里的超时判定与演示令牌过期用的是真墙钟，那是测试自己的时钟，不是框架的判断。）",
    ),
    (
        "禁止 using static System.DateTime（裸 UtcNow 会绕过时间源规则）",
        r"using static System\.DateTime(?:Offset)?\s*;",
        lambda p: True,
        "`using static System.DateTime` / `.DateTimeOffset` 之后写 UtcNow 不会被上面的模式命中，等于开后门。"
        "（别名写法 `using Dt = System.DateTime;` 仍然绕得过：那是给 reviewer 的信号，不是给规则的。）",
    ),
    (
        "零反射（禁止 Assembly.GetTypes / Activator.CreateInstance）",
        r"Assembly\.GetTypes\(|Activator\.CreateInstance",
        lambda p: True,
        "AOT 侧依赖生成器产出的显式注册表。",
    ),
    (
        "落库键单点（禁止用 x.ToString() / Id.ToString() 当仓储键）",
        CALL + r"[\w.]*\.ToString\(|=\s*Id\.ToString\(\)",
        lambda p: True,
        "键格式只有一个生成点 StateKey.Of；手拼等于绕开格式契约。两步写法（先 var k = Id.ToString() 再传入）同样禁止；"
        "接收者不限于 `Id`——`key.ToString()`（key 是 ActorId）同样是手拼，放过它就等于放过了一半。",
    ),
    (
        "落库键参数必须是 StateKey.Of(...)（禁止插值/字面量手拼）",
        r"\b(?:LoadAsync|SaveAsync)\s*(?:<[^<>()]*>)?\s*\(\s*(?!StateKey\.Of\()[^),]",
        lambda p: p.startswith(CORE) and not p.endswith("/Persistence/IStateRepository.cs"),
        "上一条规则只看得到 `Id.ToString()`；插值写法 `SaveAsync($\"{Id.Kind}:{Id.Key}\")` 会先被剥空字符串再漏过。"
        "这里反过来要求第一个参数就是 StateKey.Of(——仓储接口自身定义当然除外。"
        "（不管 samples：探针要反复传同一个键，把它提成局部变量是正常写法，那条规则只适合查 Core。）",
    ),
    (
        "落库键不得是字面量/插值（字符串在扫描前已被剥成 \"\"）",
        CALL + r'[$@]{0,2}""',
        lambda p: True,
        "`SaveAsync(\"k\")` 与 `SaveAsync($\"{kind}:{key}\")` 都是把键格式复制了一份；后者在实时库里会和 StateKey.Of 静默分叉。"
        "注意本规则只能看见「字面量/插值」这一种形态，裸标识符（可能是正确的 StateKey.Of 结果）必须放行，否则探针里提键成局部变量的写法会全红。",
    ),
    (
        "注册表唯一写者（uid→连接 只由连接生命周期改）",
        r"\bPlayers\.(Bind|Unbind)\(",
        lambda p: p != CORE + "Server/ServerHost.cs",
        "登录/断连是唯一的绑定来源，其它模块直接写会让注册表出现第二个真相。",
    ),
]


def source_files() -> list[Path]:
    # obj/ 与 bin/ 放的是生成器产物，不是人写的边界。
    # samples/ 一定在里面：宿主与探针是新增代码最容易被写下 `Assembly.GetTypes()`
    # 或手拼落库键的地方，只扫 src/ 等于把最没纪律的那一半关在门外。
    return [
        p for root in (SRC, SAMPLES) for p in root.rglob("*.cs")
        if "obj" not in p.parts and "bin" not in p.parts
    ]


def strip_block_comments(text: str) -> str:
    """把 /* ... */ 换成同数量的换行，保留行号。

    只按行剥 `//` 是不够的：块注释里的示例代码会被当成真代码判红，
    然后人就会去把整条规则关掉。代价是「字符串里写了 /* 的行」会被误剥，
    本仓库当前 0 处，出现时按字符串规则改写即可。
    """
    return re.sub(r"/\*.*?\*/", lambda m: "\n" * m.group(0).count("\n"), text, flags=re.S)


def strip_comments_and_strings(line: str) -> str:
    """只留真正的代码，去掉行注释与字符串字面量。

    注释和字符串里出现 Assembly.GetTypes 之类字样是说明，不是调用；
    不剥掉它们，规则就会被自己的注释判红，然后被迫被关掉。
    """
    line = re.sub(r"'(?:[^'\\]|\\.)'", "''", line)   # 先剥字符字面量：'"' 会把后面的整行吞掉
    line = re.sub(r'"(?:[^"\\]|\\.)*"', '""', line)
    return re.sub(r"//.*$", "", line)


def find(pattern: str, files: list[Path], in_scope) -> list[str]:
    r"""跨行匹配，但仍报真实行号。

    逐行扫会漏掉把参数换行写开的违规（`SaveAsync(` 换行后接 `\"…\"`）——
    而那正是人躲避一条行长规则时最自然的写法。把剥完的行用 `\n` 拼回去再匹配，
    `\s*` 就能跨行；匹配起点换算回行号，报告位置不变。
    """
    rx = re.compile(pattern, re.M)
    offenders: list[str] = []
    for f in files:
        path = f.relative_to(ROOT).as_posix()
        if not in_scope(path):
            continue
        text = strip_block_comments(f.read_text(encoding="utf-8"))
        lines = [strip_comments_and_strings(line) for line in text.splitlines()]
        joined = "\n".join(lines)
        for m in rx.finditer(joined):
            no = joined.count("\n", 0, m.start()) + 1
            offenders.append(f"{path}:{no}: {text.splitlines()[no - 1].strip()}")
    return offenders


def main() -> int:
    files = source_files()
    failures: list[tuple[str, list[str]]] = []

    core_csproj = ROOT / "src/NexTs.Core/NexTs.Core.csproj"
    manifest = core_csproj.read_text(encoding="utf-8")
    if "<PackageReference" in manifest or "<ProjectReference" in manifest:
        failures.append((
            "依赖方向（Core 零外部引用）",
            ["src/NexTs.Core/NexTs.Core.csproj: 出现 PackageReference/ProjectReference"],
        ))

    for name, pattern, in_scope, _why in RULES:
        offenders = find(pattern, files, in_scope)
        if offenders:
            failures.append((name, offenders))

    if failures:
        for name, offenders in failures:
            print(f"FAIL {name}")
            for o in offenders:
                print(f"     {o}")
        print(f"=== 架构检查失败：{len(failures)} 项 ===")
        return 1

    print(f"=== 架构检查通过（{len(RULES) + 1} 项 / {len(files)} 个源文件） ===")
    return 0


if __name__ == "__main__":
    sys.exit(main())
