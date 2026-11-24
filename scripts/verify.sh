#!/usr/bin/env bash
# 仓库唯一验证入口：契约 → 架构边界 → 构建 → 端到端自测 → 仓储实测（可选）。
# 「我验证过了」必须是「跑这条命令，输出是这些」。
set -euo pipefail
cd "$(dirname "$0")/.."

step() { printf '\n== %s ==\n' "$1"; }

step "1/5 契约校验（msg_id.json 编号/角色/号段 与 proto 双向一致）"
python3 tools/test_check_contract.py
python3 tools/check_contract.py

step "2/5 架构边界（依赖方向 / 队列 / 时间源 / 零反射 / 落库键 / 所有权）"
python3 tools/check_arch.py

step "3/5 构建全部工程"
dotnet build NexTs.sln -v q --nologo

# 不用 --no-build 之外的花样：dotnet run 会把程序退出码原样带回来，
# Program.cs 的 Check/CheckEq 有任一失败就非 0，set -e 直接终止。
#
# 三种传输都要跑：主自测里连主服务器的那几条客户端会跟着 --ws/--kcp 换实现，
# 只跑默认的 TCP 时，WebSocket 与 KCP 两套客户端代码一次都不会被执行——
# 改坏了也照样「全部通过」。断言条数必须一致，否则说明某条用例在某条传输上被跳过了。
step "4/5 端到端自测（tcp / ws / kcp）"
baseline=''
for transport in "" --ws --kcp; do
    name=${transport#--}
    name=${name:-tcp}
    out=$(mktemp)
    # shellcheck disable=SC2086 # 空串表示默认传输，必须按参数展开而不是引号
    dotnet run --project samples/Server.Host --no-build $transport >"$out" 2>&1 || {
        echo "[$name] 自测失败："
        tail -40 "$out"
        rm -f "$out"
        exit 1
    }
    pass=$(grep -cE '^  PASS' "$out")
    echo "[$name] PASS $pass"
    if [ -z "$baseline" ]; then
        baseline=$pass
    elif [ "$pass" != "$baseline" ]; then
        echo "[$name] 断言条数 $pass 与 tcp 的 $baseline 不一致：某条用例在这条传输上没跑"
        rm -f "$out"
        exit 1
    fi
    rm -f "$out"
done

# 第 5 步要一个真 mongod。本地无 mongod 时跳过并把理由打出来（一条命令仍能跑到
# 「全部通过」）；CI 里跳过按失败算，否则「乐观锁验过吗」这个问题在流水线上永远是空话。
# 口径与跨仓联调一致：确要放过设 NEXTS_MONGO_ALLOW_SKIP=1。
step "5/5 仓储实测（MongoDB）"
if [ -n "${CI:-}${GITHUB_ACTIONS:-}" ] && [ "${NEXTS_MONGO_ALLOW_SKIP:-}" != "1" ]; then
    scripts/verify_mongo.sh
else
    scripts/verify_mongo.sh --optional
fi

step "全部通过"
