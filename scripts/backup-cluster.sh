#!/usr/bin/env bash
# 跨节点备份：每个节点只导自己名下那部分，并核对「各份之和 = 全库」。
#
#   ./scripts/backup-cluster.sh <输出目录>
#   APEX_MONGO='mongodb://127.0.0.1:27017/?replicaSet=rs0' ./scripts/backup-cluster.sh /backup/2026-11-28
#
# 切分规则与运行时归属同源：player:{uid} 按 uid 环，其它 kind 按 proto/topology.json。
# 账对不上时退出码 3（与 drain 超时、租约丢失不同码，编排能分清「备份不完整」和「进程没排空」）。
set -euo pipefail
cd "$(dirname "$0")/.."

out="${1:-}"
if [ -z "$out" ]; then
  echo "用法：$0 <输出目录>" >&2
  echo "  例：APEX_MONGO='mongodb://127.0.0.1:27017' $0 /backup/\$(date +%F)" >&2
  exit 2
fi

mongo="${APEX_MONGO:-mongodb://127.0.0.1:27017/?serverSelectionTimeoutMS=5000}"
db="${APEX_DB:-apex}"

dotnet build samples/Server.Host/Server.Host.csproj -v q >/dev/null
exec dotnet run --project samples/Server.Host --no-build -- --mongo "$mongo" --backup-cluster "$out" --db "$db"
