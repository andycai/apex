#!/usr/bin/env bash
# 仓库唯一验证入口：契约 → 架构边界 → 构建 → 端到端自测 → 仓储实测（MongoDB / MySQL，可选）→ 共享表实测（Redis，可选）。
# 「我验证过了」必须是「跑这条命令，输出是这些」。
set -euo pipefail
cd "$(dirname "$0")/.."

step() { printf '\n== %s ==\n' "$1"; }

step "1/9 契约校验（msg_id.json 编号/角色/号段 与 proto 双向一致）"
python3 tools/test_check_contract.py
python3 tools/check_contract.py

step "2/9 架构边界（依赖方向 / 队列 / 时间源 / 零反射 / 落库键 / 所有权 / 位置透明）"
python3 tools/check_arch.py

step "3/9 构建全部工程"
dotnet build Apex.sln -v q --nologo

# 不用 --no-build 之外的花样：dotnet run 会把程序退出码原样带回来，
# Program.cs 的 Check/CheckEq 有任一失败就非 0，set -e 直接终止。
#
# 三种传输都要跑：主自测里连主服务器的那几条客户端会跟着 --ws/--kcp 换实现，
# 只跑默认的 TCP 时，WebSocket 与 KCP 两套客户端代码一次都不会被执行——
# 改坏了也照样「全部通过」。断言条数必须一致，否则说明某条用例在某条传输上被跳过了。
step "4/9 端到端自测（tcp / ws / kcp）"
baseline=''
for transport in "" --ws --kcp; do
    name=${transport#--}
    name=${name:-tcp}
    out=$(mktemp)
    # shellcheck disable=SC2086 # 空串表示默认传输，必须按参数展开而不是引号
    dotnet run --project samples/Server.Host --no-build $transport >"$out" 2>&1 || {
        echo "[$name] 自测失败："
        # 先列 FAIL 明细：失败行在输出前半，而末尾往往被 KCP 日志的洪水占满，
        # 只 tail 的话一条 FAIL 都看不到（实测踩过）。
        grep -E '^  FAIL' "$out" | head -20 || true
        tail -20 "$out"
        rm -f "$out"
        exit 1
    }
    pass=$( { grep -oE '  PASS ' "$out" || true; } | wc -l | tr -d ' ')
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
# 口径与跨仓联调一致：确要放过设 APEX_MONGO_ALLOW_SKIP=1。
step "5/9 仓储实测（MongoDB）"
if [ -n "${CI:-}${GITHUB_ACTIONS:-}" ] && [ "${APEX_MONGO_ALLOW_SKIP:-}" != "1" ]; then
    scripts/verify_mongo.sh
else
    scripts/verify_mongo.sh --optional
fi

# 第 6 步同理要一个真 mysqld。MySQL 侧的额外风险是「冲突被当成成功」（UseAffectedRows
# 没开时一条无改动的 UPDATE 报 1 行），那是一条只能靠并发实测才看得见的静默丢写。
step "6/9 仓储实测（MySQL）"
if [ -n "${CI:-}${GITHUB_ACTIONS:-}" ] && [ "${APEX_MYSQL_ALLOW_SKIP:-}" != "1" ]; then
    scripts/verify_mysql.sh
else
    scripts/verify_mysql.sh --optional
fi

# 第 6 步只验仓储契约；「整套自测跑在 MySQL 上」（定时器/outbox/审计/围栏一起换实现）
# 是另一件事：内存仓储不会把「已回包但没落库」暴露出来。给了连接串就跑，没给就说清为什么没跑。
step "6b/9 自测（MySQL 仓储）"
if [ -n "${APEX_MYSQL_URL:-}" ]; then
    out=$(mktemp)
    # --reset-store <库名>：自测用的 uid 是固定常量，脏库会让第二遍跑出「预期 10，实际 20」。
    # 要复述库名（只清你点名的那一个库），且库名必须带 probe——指错库会一句话拒绝回来。
    db=$(printf '%s' "$APEX_MYSQL_URL" | sed -n 's/.*[Dd]atabase=\([^;]*\).*/\1/p')
    if [ -z "$db" ]; then
        echo "APEX_MYSQL_URL 里读不出 Database=，6b 需要它来做 --reset-store 的库名复述"
        rm -f "$out"
        exit 1
    fi
    if ! dotnet run --project samples/Server.Host --no-build -- --mysql "$APEX_MYSQL_URL" --reset-store "$db" >"$out" 2>&1; then
        echo "MySQL 仓储下的自测失败："
        # 失败明细在文件前半、汇总行在末尾，只 tail 会一条 FAIL 都看不到（实测过）。
        grep -E '^  FAIL' "$out" | head -20 || true
        tail -20 "$out"
        rm -f "$out"
        exit 1
    fi
    skip=$(grep -cE '^  \[skip\]' "$out")
    pass=$( { grep -oE '  PASS ' "$out" || true; } | wc -l | tr -d ' ')
    echo "[mysql] PASS ${pass}（另有 ${skip} 条 [skip]：真库模式下由第 6 步的仓储实测覆盖）"
    # 与 tcp 的条数对不上时要说得出来差在哪：真库模式会跳过 3 条内存快照断言，
    # 只印一个 PASS 数字的话「少了 3 条」会被当成噪音忽略——那正是之前的形态。
    if [ "$((pass + skip))" != "$baseline" ]; then
        grep -E '^  \[skip\]' "$out" || true
        echo "[mysql] PASS+skip = $((pass + skip))，与 tcp 的 $baseline 不一致：有断言在两条路径上条数不同"
        rm -f "$out"
        exit 1
    fi
    rm -f "$out"
else
    # CI 里「没配就跳过」等于永远没验过——口径与第 5/6 步一致：确要放过设 APEX_MYSQL_ALLOW_SKIP=1。
    if [ -n "${CI:-}${GITHUB_ACTIONS:-}" ] && [ "${APEX_MYSQL_ALLOW_SKIP:-}" != "1" ]; then
        echo "CI 里没设 APEX_MYSQL_URL：整套自测从没在 MySQL 上跑过（确要放过设 APEX_MYSQL_ALLOW_SKIP=1）"
        exit 1
    fi
    echo "[skip] 未设 APEX_MYSQL_URL：只跑了仓储契约（第 6 步），整套自测仍跑在内存仓储上（设 APEX_MYSQL_ALLOW_SKIP=1 可显式放过这条检查）"
fi

# 第 7 步同理要一个真 redis。跨实例三张表的正确性全押在 Lua 脚本上（SET NX 占位、
# 按凭据 CAS 完成、令牌桶原子扣减），编译期一个错都不暴露，而错的后果是「同一幂等键执行两次」
# 或「限流失效」——都只能靠真库实测看见。
step "7/9 共享表实测（Redis）"
if [ -n "${CI:-}${GITHUB_ACTIONS:-}" ] && [ "${APEX_REDIS_ALLOW_SKIP:-}" != "1" ]; then
    scripts/verify_redis.sh
else
    scripts/verify_redis.sh --optional
fi

# 战斗确定性不能只靠自测里的那 100 次：它要拦的是「把 Round() 换成 (int)」
# 「把插入排序换成 Array.Sort」这类改动，而这类改动跑完业务测试全是绿的。
# --battle-bench 每轮都比一次摘要，mismatches != 0 直接非 0 退出，
# 顺带把「单场重算够快，可以全量校验」这个前提也钉住。
step "8/9 战斗确定性（20000 轮同输入，摘要必须逐轮相同）"
./samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg --battle-bench 20000 --battle-units 12

# 黄金向量：跨平台一致性的钉住点。上面那一步只说「自己跑一百次一样」，
# 它保证不了「x86 与 IL2CPP 一样」——那需要一个固定期望值。
# 故意不写成「只更新文件」：如果摘要变了，要么是规则改了（应该升 Version），
# 要么就是定点/随机/排序在某个平台上分叉了，两者都不能静默接受。
step "9/9 战斗黄金向量（与 gold 文件逐字节比对）"
GOLD="src/NextBattle.Core/battle-vectors.gold.txt"
ACTUAL="$(mktemp -t apex-vectors)"
./samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg --battle-vectors > "$ACTUAL"
if ! diff -u "$GOLD" "$ACTUAL"; then
  echo "== 黄金向量不匹配：战斗结果变了或者跨平台分叉了 ==" >&2
  echo "   规则改动请升 BattleSetup.Version 并同步更新 $GOLD" >&2
  rm -f "$ACTUAL"
  exit 1
fi
rm -f "$ACTUAL"
echo "   $(wc -l < "$GOLD" | tr -d ' ') 条向量全部一致"

step "全部通过"
