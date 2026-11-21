#!/usr/bin/env bash
# 时间维度的检查：连续压几分钟，看邮箱、去重表、Session 表、Actor 容器会不会随请求数涨上去。
# 不属于 verify.sh —— 那个是几秒钟的提交门，这个是分钟级的浸泡，按需手动跑。
set -euo pipefail
cd "$(dirname "$0")/.."

DURATION="${1:-120}"
CLIENTS="${2:-8}"

echo "== soak：${DURATION}s / ${CLIENTS} 连接 =="
dotnet build samples/Server.Host -v q --nologo
dotnet run --project samples/Server.Host --no-build -- --soak "$DURATION" --soak-clients "$CLIENTS"
