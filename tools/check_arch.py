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
TESTS = ROOT / "tests"
CORE = "src/Apex.Core/"

# 扫描范围有两层，别把两者混成一个 True：
#   lambda p: True          -> src/ samples/ tests/ 都查（纯行为约束，哪儿违规都是违规）
#   p.startswith(CORE)      -> 只查 Core（分层约束，只对基底库有意义）
#   p.startswith("src/")    -> 跳过 samples（示范代码有意偏离框架纪律的地方，见各自 why）

RULES = [
    (
        "依赖方向（Core 不 using 外部实现）",
        r"^\s*(?:global\s+)?using (?:static\s+)?(MongoDB|Google\.Protobuf|StackExchange\.Redis)",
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
        "时间源收敛（只允许 Time/ 与 Persistence.* 读墙钟）",
        r"DateTime(?:Offset)?\.(?:Utc)?Now|DateTime\.Today|Environment\.TickCount|Stopwatch\.GetTimestamp|\bTimeProvider\b",
        lambda p: p.startswith("src/") and not p.startswith(
            (CORE + "Time/", "src/Apex.Persistence.Mongo/", "src/Apex.Persistence.MySql/")),
        "窗口到期与空闲回收必须走注入的 IClock，否则无法测、无法对齐。本地时间比 UTC 更禁；"
        "（持久化适配器是例外：它们要写 updated_at / due_at 这些库侧时间戳，且那是数据不是判断。）"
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
        "位置透明（业务代码不得自己连对端）",
        r"new\s+(?:TcpClient|UdpClient|Socket)\s*\(",
        # tests/ 与 Bench.CardSlg/ 有意豁免：测传输与防火墙行为、或造压测流量时，调用方
        # 必须自己造裸连接，用 ICrossServerCall 就变成「测自己」。business 面只覆盖
        # src/ 与 samples/ 里除压测工具以外的部分。
        lambda p: not p.startswith(
            ("src/Apex.Transport.", CORE + "Distribution/", "tests/", "samples/Bench.CardSlg/")),
        "跨服调用必须走 ICrossServerCall：自己 new 连接等于绕过超时、幂等与归属判定，"
        "而这三样正是跨服事故的全部来源。允许的位置只有传输实现和 Distribution/ 的默认实现。",
    ),
    (
        "注册表唯一写者（uid→连接 只由连接生命周期改）",
        r"\bPlayers\.(Bind|Unbind)\(",
        lambda p: p != CORE + "Server/ServerHost.cs",
        "登录/断连是唯一的绑定来源，其它模块直接写会让注册表出现第二个真相。",
    ),
]

# 工程引用层规则。上面 RULES 都是扫 .cs 文本，捕获不到「谁 ProjectReference 了谁」——
# 而分层恰恰是靠 csproj 表达的那条事实：写代码时看不出来，只有包图能证明。
# 每项： (名字, 被检查的工程 csproj 相对路径, 禁止出现的引用子串, 为什么)
PROJECT_RULES = [
    (
        "分层不逆转（Core 不得引用 Hosting）",
        "src/Apex.Core/Apex.Core.csproj",
        "Apex.Hosting",
        "Hosting 依赖 Core 才成立；反过来就会让「零依赖基底」一夜之间长出装配、"
        "HTTP 探针、TLS 与信号处理——那时候 Core 已经不是可移植的基底了。",
    ),
]


def source_files() -> list[Path]:
    # obj/ 与 bin/ 放的是生成器产物，不是人写的边界。
    # samples/ 与 tests/ 一定在里面：宿主、探针、自测是新增代码最容易被写下
    # `Assembly.GetTypes()` 或绕开数据所有权的地方，只扫 src/ 等于把最没纪律的那半关在门外。
    # tests/ 曾经漏在外面——自测体从 samples/ 搬过去时，扫描文件数从 97 掉到 68，
    # 规则一条没红却少看了 30 个文件。这类"变绿是因为少看了"必须由范围本身兜住。
    return [
        p for root in (SRC, SAMPLES, TESTS) for p in root.rglob("*.cs")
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

    逐行扫会漏掉把参数换行写开的违规（`SaveAsync(` 换行后接 `"…"`）——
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


# 允许携带 NuGet 依赖的工程白名单，附带理由。其余 src/ 工程一旦出现 PackageReference 就是破坏
# 「零依赖」的承诺——而且往往是以「只是个小的工具库」为理由进来的。
# 每项： (工程相对路径, 为什么它可以有)
PACKAGE_WHITELIST = {
    "src/Apex.SourceGenerator/Apex.SourceGenerator.csproj":
        "源生成器必须用 Roslyn（PrivateAssets=all，不进产物）",
    "src/Apex.Protobuf/Apex.Protobuf.csproj":
        "protobuf 运行时本身就是外部库，没有替代品",
    "src/Apex.Persistence.Mongo/Apex.Persistence.Mongo.csproj":
        "仓储实现必然依赖驱动；它已在 src/ 最外层，Core 不引用它",
    "src/Apex.Persistence.MySql/Apex.Persistence.MySql.csproj":
        "同上：MySQL 仓储必然依赖 MySqlConnector，Core 不引用它",
    "src/Apex.Persistence.Redis/Apex.Persistence.Redis.csproj":
        "同上：跨实例状态表必然依赖 StackExchange.Redis，Core 不引用它",
}


def check_no_new_packages() -> list[tuple[str, list[str]]]:
    """src/ 下除白名单外不得出现 PackageReference。

    为什么必须是规则而不是「记得别加」：加一个 NuGet 当次永远编译通过、测试通过，
    代价（AOT 裁剪失败、体积、传递依赖、供应链）要到发布前才暴露。
    这类“现在没事、以后出事”的约束只能由 CI 拦。
    """
    offenders = []
    for project in sorted((ROOT / "src").rglob("*.csproj")):
        rel = project.relative_to(ROOT).as_posix()
        if rel in PACKAGE_WHITELIST:
            continue
        text = re.sub(r"<!--.*?-->", "", project.read_text(encoding="utf-8"), flags=re.S)
        for no, line in enumerate(text.splitlines(), 1):
            if "<PackageReference" in line:
                offenders.append(f"{rel}:{no}: {line.strip()}")
    return [("零依赖（src/ 不得新增 NuGet）", offenders)] if offenders else []


def check_project_rules() -> list[tuple[str, list[str]]]:
    """按 csproj 文本查工程引用。读文本而不是解析 MSBuild：同一份文件里漂开一个
    Directory.Build.props 引用时，文本检查会漏（那时该补的是另一条规则），
    但换掉 XML 解析器并不会让那条漏变成不漏。"""
    failures = []
    for name, project, forbidden, _why in PROJECT_RULES:
        path = ROOT / project
        if not path.exists():
            failures.append((name, [f"{project}: 文件不存在"]))
            continue
        for no, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if forbidden in line and ("ProjectReference" in line or "PackageReference" in line):
                failures.append((name, [f"{project}:{no}: {line.strip()}"]))
    return failures


def main() -> int:
    files = source_files()
    failures: list[tuple[str, list[str]]] = []

    core_csproj = ROOT / "src/Apex.Core/Apex.Core.csproj"
    manifest = core_csproj.read_text(encoding="utf-8")
    if "<PackageReference" in manifest or "<ProjectReference" in manifest:
        failures.append((
            "依赖方向（Core 零外部引用）",
            ["src/Apex.Core/Apex.Core.csproj: 出现 PackageReference/ProjectReference"],
        ))

    for name, pattern, in_scope, _why in RULES:
        offenders = find(pattern, files, in_scope)
        if offenders:
            failures.append((name, offenders))

    for name, offenders in check_project_rules():
        # 同一个工程可能多行越界，按规则名合并成一条，报告里别出现同名两遍。
        for existing_name, existing in failures:
            if existing_name == name:
                existing.extend(offenders)
                break
        else:
            failures.append((name, offenders))

    for name, offenders in check_no_new_packages():
        failures.append((name, offenders))

    if failures:
        for name, offenders in failures:
            print(f"FAIL {name}")
            for o in offenders:
                print(f"     {o}")
        print(f"=== 架构检查失败：{len(failures)} 项 ===")
        return 1

    print(f"=== 架构检查通过（{len(RULES) + len(PROJECT_RULES) + 2} 项 / {len(files)} 个源文件） ===")
    return 0


if __name__ == "__main__":
    sys.exit(main())
