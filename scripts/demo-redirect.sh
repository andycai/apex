#!/usr/bin/env bash
# 跑一遍「玩家归别的节点」的客户端视角：先收到 18023 推送，再收到 421，然后按推送重连。
#
# 这不是压测，是**可照着抄的最小例子**：两台 ServerHost 都在本机、都用真端口，
# 客户端用裸 TcpClient + FrameCodec，不依赖任何测试基建。
#
#   ./scripts/demo-redirect.sh
#
# 退出码 0 = 四条客户端契约全部成立；非 0 = 契约被改坏了。
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet build samples/Server.Host/Server.Host.csproj -v q >/dev/null
exec dotnet run --project samples/Server.Host --no-build -- --redirect-demo
