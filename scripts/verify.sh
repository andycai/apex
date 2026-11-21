#!/usr/bin/env bash
# 仓库唯一验证入口：契约 → 架构边界 → 构建 → 端到端自测 → 仓储实测（可选）。
# 「我验证过了」必须是「跑这条命令，输出是这些」。
set -euo pipefail
cd "$(dirname "$0")/.."

step() { printf '\n== %s ==\n' "$1"; }

step "1/5 契约校验（proto 注释 / msg_ids.json 双向一致）"
python3 tools/test_check_contract.py
python3 tools/check_contract.py

step "2/5 架构边界（依赖方向 / 队列 / 时间源 / 零反射 / 落库键 / 所有权）"
python3 tools/check_arch.py

step "3/5 构建全部工程"
dotnet build NexTs.sln -v q --nologo

# 不用 --no-build 之外的花样：dotnet run 会把程序退出码原样带回来，
# Program.cs 的 Check/CheckEq 有任一失败就非 0，set -e 直接终止。
step "4/5 端到端自测"
dotnet run --project samples/Server.Host --no-build

# 第 5 步要一个真 mongod，而内存仓储与它无关，所以默认跳过并把跳过的理由打出来。
# 无 mongod 的机器上仍然一条命令跑到「全部通过」，有 mongod 时乐观锁就真的被验过。
step "5/5 仓储实测（MongoDB；无 mongod 时 skip）"
scripts/verify_mongo.sh --optional

step "全部通过"
