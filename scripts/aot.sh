#!/usr/bin/env bash
# Native AOT 发布 + 用同一套断言跑发布件。
#
# 为什么不并进 verify.sh：AOT 要 clang、要几十秒发布，它是「出发布件之前」的检查，
# 不是每次提交的检查。但判据和第 4 步一样——同一套自测、任意一条失败就非 0。
#
# 为什么必须有这一条：仓库的架构约束是「启动期零反射」（见 docs/mozi/local/ARCHITECTURE.md），
# 而反射式 System.Text.Json 在 AOT 下是被关掉的，它是在运行时才炸、而且炸在 Actor 提交路径上。
# 只在 JIT 上跑自测时，这类「JIT 绿、AOT 红」的缺陷完全没有信号。
set -euo pipefail
cd "$(dirname "$0")/.."

RID="${1:-$(dotnet --info | sed -n 's/^ *RID: *//p' | head -1)}"
OUT="${AOT_OUT:-$(mktemp -d)}"

if ! command -v clang >/dev/null 2>&1; then
    echo "[skip] 没有 clang，AOT 链不可用（安装 Xcode Command Line Tools 或 build-essential）"
    exit 0
fi

echo "== AOT 发布（rid=${RID} → ${OUT}） =="
dotnet publish samples/Server.Host -c Release -r "$RID" -p:PublishAot=true -o "${OUT}" -v q --nologo

BIN="${OUT}/Server.Host"
[ -x "${BIN}" ] || { echo "发布件不存在：$BIN"; exit 1; }
echo "  产物 $(du -h "${BIN}" | cut -f1)（对比：JIT 的 dll 目录 $(du -sh samples/Server.Host/bin/Release/net8.0 2>/dev/null | cut -f1)）"

# 自测跑在发布件上：Check/CheckEq 有任一失败就非 0，set -e 直接终止。
# 只跑默认传输：ws/kcp 的实现差异在 verify.sh 第 4 步由 JIT 覆盖，AOT 要验的是「有没有反射依赖」。
echo "== AOT 发布件自测 =="
out=$(mktemp)
if ! "${BIN}" >"$out" 2>&1; then
    echo "[aot] 自测失败："
    grep -E '^  FAIL|Reflection-based|Unhandled' "$out" | head -20
    tail -20 "$out"
    rm -f "$out"
    exit 1
fi
pass=$(grep -cE '^  PASS' "$out")
echo "[aot] PASS ${pass}（应与 JIT 自测的条数一致；不等说明发布件少了什么）"
rm -f "$out"
if [ "$pass" -lt 300 ]; then
    echo "[aot] 断言条数 ${pass} 明显少于基线，拒绝当通过"
    exit 1
fi
echo "== AOT 通过 =="
