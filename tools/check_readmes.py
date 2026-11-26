#!/usr/bin/env python3
"""校验 src/ 下每个模块 README 引用的路径与类型名是否在仓内真实存在。

存在理由：模块 README 最容易烂的方式不是「写得不好」，而是「改代码时忘了改文档」——
半年后读者按 README 里的类名去搜，搜到的是一年前的名字。这个脚本把这件事变成一条命令。

检查两件事：
  1. 反引号里的路径（含 `/` 或已知扩展名）必须能在仓内 glob 到；
  2. 反引号里的 CamelCase 标识符必须能在 src/ tests/ samples/ 的 .cs 里找到，
     或者本身是个已存在的文件名（SelfTestXxx、Xxx.cs、Xxx.txt）。

用法：python3 tools/check_readmes.py
退出码：0 = 全部可复核；1 = 有引用悬空（逐条列出）。
"""

import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
TOKEN = re.compile(r"`([^`\s]+)`")
IDENT = re.compile(r"^[A-Z][A-Za-z0-9_]*$")
EXT = re.compile(r"\.(cs|md|json|sh|py|txt|csproj|sln)$")
# 不是仓内符号的引用：MSBuild/运行时错误码、外部类型名
ALLOW = {"NETSDK1207"}


def main() -> int:
    readmes = sorted(ROOT.glob("src/*/README.md"))
    if not readmes:
        print("没有找到 src/*/README.md")
        return 1

    code = [
        p
        for p in list(ROOT.glob("src/**/*.cs"))
        + list(ROOT.glob("tests/**/*.cs"))
        + list(ROOT.glob("samples/**/*.cs"))
        if "/obj/" not in p.as_posix() and "/bin/" not in p.as_posix()
    ]
    corpus = "\n".join(p.read_text(errors="replace") for p in code)

    bad: list[str] = []
    for readme in readmes:
        for token in TOKEN.findall(readme.read_text()):
            if "://" in token or token in ALLOW:
                continue

            is_path = "/" in token or EXT.search(token)
            if is_path:
                seen_from = [token.lstrip("/"), readme.parent / token, readme.parent.parent / token]
                if any(ROOT.glob(c) for c in (str(x) for x in seen_from)):
                    continue
                # 目录名或裸文件名：按 basename 再兜一次
                if list(ROOT.glob(f"**/{pathlib.Path(token).name}")):
                    continue
                bad.append(f"{readme.relative_to(ROOT)}: 路径不存在 {token}")
                continue

            base = token.split(".")[0]
            if not IDENT.match(base) or len(base) < 3:
                continue
            if re.search(r"\b" + re.escape(base) + r"\b", corpus):
                continue
            if list(ROOT.glob(f"**/{base}.cs")) or list(ROOT.glob(f"**/{base}.txt")):
                continue
            bad.append(f"{readme.relative_to(ROOT)}: 标识符在代码里找不到 {token}")

    for line in bad:
        print(line)
    if bad:
        print(f"\n{len(bad)} 处悬空引用")
        return 1
    print(f"OK: {len(readmes)} 份模块 README，引用的路径与标识符全部可复核")
    return 0


if __name__ == "__main__":
    sys.exit(main())
