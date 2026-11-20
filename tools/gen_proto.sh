#!/usr/bin/env bash
# .NET 侧的 C# 生成由 samples/Server.Host.csproj 里的 Grpc.Tools <Protobuf> 在 build 时自动完成，
# 不需要手动跑。此脚本用于给客户端 / 其他语言出同一份契约。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="${ROOT}/generated"
PROTO="${ROOT}/proto/messages.proto"

mkdir -p "${OUT}/csharp" "${OUT}/descriptor"

# descriptor 给 TS / Go / Lua 等各端代码生成器用（各端插件自行按需安装）
protoc -I="${ROOT}/proto" \
  --csharp_out="${OUT}/csharp" \
  --descriptor_set_out="${OUT}/descriptor/messages.pb" \
  --include_imports \
  "${PROTO}"

# 例：protoc-gen-go / protoc-gen-ts 接上 descriptor 或 proto 后生成各端代码
# protoc -I="${ROOT}/proto" --go_out="${OUT}/go" "${PROTO}"

echo "proto -> ${OUT}"
echo "提示：MsgId 常量由 proto/msg_ids.json + tools/gen_msgid.py 生成，两端共用同一张表。"
