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
# 注意：-p:ApexPublishAot=true 是「由工程自己打开 PublishAot」，不是全局 -p:PublishAot=true。
# 全局属性会流进 restore 的多 TFM 枚举，把 NextBattle.Core 的 netstandard2.1 那一份也要求 AOT，
# 报 NETSDK1207 而整个发布链断掉。

if ! command -v clang >/dev/null 2>&1; then
    echo "[skip] 没有 clang，AOT 链不可用（安装 Xcode Command Line Tools 或 build-essential）"
    exit 0
fi

echo "== AOT 发布（rid=${RID} → ${OUT}） =="
dotnet publish samples/Server.Host -c Release -r "$RID" -p:ApexPublishAot=true -o "${OUT}" -v q --nologo

BIN="${OUT}/Server.Host"
[ -x "${BIN}" ] || { echo "发布件不存在：$BIN"; exit 1; }
echo "  产物 $(du -h "${BIN}" | cut -f1)（对比：JIT 的 dll 目录 $(du -sh samples/Server.Host/bin/Release/net10.0 2>/dev/null | cut -f1)）"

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
pass=$( { grep -oE '  PASS ' "$out" || true; } | wc -l | tr -d ' ')
echo "[aot] PASS ${pass}（应与 JIT 自测的条数一致；不等说明发布件少了什么）"
rm -f "$out"
if [ "$pass" -lt 300 ]; then
    echo "[aot] 断言条数 ${pass} 明显少于基线，拒绝当通过"
    exit 1
fi

# MongoDB 在 AOT 下必须开不了机，而且要用一句话说清为什么。
# 判据不是「报错」而是「报这句错」：不裁剪时它炸 MissingMethodException，裁剪之后它更坏——
# BsonClassMap 映射到 0 个成员，写入只落一个 ObjectId，读回 null，是静默丢数据。
# 所以这条检查的价值是「确定我们拒绝了那条路」，不是「确定它坏了」。
echo "== AOT 下开 MongoDB 必须被明确拒绝 =="
mongo_out=$(mktemp)
set +e
# 子 shell 包一层：进程被 abort 时 bash 会往脚本 stderr 打一行 “Abort trap”，那是噪声不是证据；
# 驱动自己要说的那句在 $mongo_out 里。
( "${BIN}" --mongo-probe "mongodb://127.0.0.1:27017" --mongo-probe-db apex_aot_guard >"$mongo_out" 2>&1 ) 2>/dev/null
mongo_exit=$?
set -e
if [ "$mongo_exit" -eq 0 ]; then
    echo "[aot] MongoDB 居然跑通了——先确认驱动是否真的支持 AOT，再回来删掉这条检查与那句拒绝"
    tail -5 "$mongo_out"
    rm -f "$mongo_out"
    exit 1
fi
if ! grep -q "MongoDB 存储在 Native AOT 下不可用" "$mongo_out"; then
    echo "[aot] 拒绝的理由不对：期望「MongoDB 存储在 Native AOT 下不可用」，实际："
    grep -E 'Unhandled|Exception|不可用' "$mongo_out" | head -5
    rm -f "$mongo_out"
    exit 1
fi
echo "[aot] PASS MongoDB 在 AOT 下被明确拒绝（退出码 ${mongo_exit}）"
rm -f "$mongo_out"

# MySQL 正好相反：它必须能用，因为 AOT 下真正会炸的是我们自己的反射式 JSON，
# 而那是可以靠宿主交元数据解决的（MySqlStateRepository<T>.DefaultTypeInfo）。
# 判据是「AOT 发布件带 --mysql 跑完整自测全绿」，不是「没报错」。
if [ -n "${APEX_MYSQL_URL:-}" ]; then
    echo "== AOT 下 MySQL 仓储必须可用 =="
    # 用探针而不是 --mysql 自测：探针开头会 DROP 掉自己那几张表，反复跑都从空状态开始；
    # --mysql 自测断言的是绝对金币数，库里有上一轮的残留就会报「+1 变 +2」（实测踩过）。
    mysql_out=$(mktemp)
    set +e
    ( "${BIN}" --mysql-probe "${APEX_MYSQL_URL}" >"$mysql_out" 2>&1 ) 2>/dev/null
    mysql_exit=$?
    set -e
    if [ "$mysql_exit" -ne 0 ]; then
        echo "[aot] AOT 发布件下 MySQL 仓储没跑通："
        grep -E '^  FAIL|Unhandled|PlatformNotSupported|Reflection-based' "$mysql_out" | head -10
        rm -f "$mysql_out"
        exit 1
    fi
    mysql_pass=$( { grep -oE '  PASS ' "$mysql_out" || true; } | wc -l | tr -d ' ')
    echo "[aot] PASS MySQL 在 AOT 下可用（${mysql_pass} 条）"
    rm -f "$mysql_out"
else
    echo "[skip] 未设置 APEX_MYSQL_URL，跳过「AOT 下 MySQL 可用」——这一条只能在真有 mysqld 的机器上验"
fi

echo "== AOT 通过 =="
