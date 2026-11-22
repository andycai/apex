#!/usr/bin/env bash
# 容量基线：在几个连接数上各跑一遍 soak，把吞吐与延迟抄成一张表。
#
# 为什么要有它：README 里的「14 万 msg/s / p99 7ms」是一个数字，没有说明它在几个连接、
# 什么机器、什么时长下取得。没有边界的数字会被当成承诺引用，而它只是某一刻的观测。
# 这个脚本把「哪台机器、几个连接、跑多久、跑出来多少」固定成一条可复跑命令。
#
# 用法：scripts/capacity.sh [输出文件]；连接数与时长可用 CAPACITY_CLIENTS / CAPACITY_SECONDS 覆盖。
set -euo pipefail
cd "$(dirname "$0")/.."

out=${1:-}
clients=${CAPACITY_CLIENTS:-"8 64 256"}
# 默认 60 秒：量的是容量，不是冷启动。
# 实测过的差异：同一台机器、同 8 连接，跑 20s 量出 3.7 万 msg/s、p99 48ms，
# 跑 60s 量出 11.1 万 msg/s、p99 11ms——前几秒在 JIT 与线程池爬坡。
# 拿 20s 的数字当容量，会把冷启动成本写成服务器上限。
seconds=${CAPACITY_SECONDS:-60}

dotnet build NexTs.sln -v q --nologo >/dev/null

emit() { printf '%s\n' "$*"; if [ -n "$out" ]; then printf '%s\n' "$*" >>"$out"; fi; return 0; }
[ -n "$out" ] && : >"$out"

emit "## 容量基线（$(date '+%Y-%m-%d %H:%M')，$(git rev-parse --short HEAD)）"
emit ""
emit "- 机器：$(sysctl -n machdep.cpu.brand_string 2>/dev/null || uname -m) / $(nproc 2>/dev/null || sysctl -n hw.ncpu) 核"
emit "- 系统：$(sw_vers -productName 2>/dev/null || uname -s) $(sw_vers -productVersion 2>/dev/null || uname -r)"
emit "- 运行时：$(dotnet --version)"
emit "- 拓扑：客户端与服务端同机回环（**不是**真实网络，也没有跨机网关）"
emit "- 存储：InMemoryStateRepository（真 Mongo 的数字见 scripts/verify_mongo.sh 与缺口清单）"
emit ""
emit "| 连接 | 时长 | 吞吐 msg/s | p50 | p99 | max | 托管堆增长 | 每帧分配 | 服务端错误 |"
emit "| --- | --- | --- | --- | --- | --- | --- | --- | --- |"

for n in $clients; do
    log=$(mktemp)
    # 判据红了也要把数字抄下来：这正是「在哪个连接数、哪一项开始红」的那一行数据。
    # 整条命令失败就 exit 会让我们只拿到第一行，表永远是缺的。
    status=0
    dotnet run --project samples/Server.Host --no-build -- --soak "$seconds" --soak-clients "$n" >"$log" 2>&1 || status=$?
    rate=$(grep -oE '吞吐 [0-9]+ msg/s' "$log" | grep -oE '[0-9]+' | head -1 || true)
    lat=$(grep -oE '延迟 p50 [0-9.]+ms  p99 [0-9.]+ms  max [0-9.]+ms' "$log" | head -1 || true)
    p50=$(printf '%s' "$lat" | sed -E 's/.*p50 ([0-9.]+)ms.*/\1/')
    p99=$(printf '%s' "$lat" | sed -E 's/.*p99 ([0-9.]+)ms.*/\1/')
    mx=$(printf '%s' "$lat" | sed -E 's/.*max ([0-9.]+)ms.*/\1/')
    heap=$(grep -oE '托管堆 [0-9.]+MB → [0-9.]+MB' "$log" | head -1 || true)
    alloc=$(grep -oE '每帧 [0-9]+B' "$log" | head -1 || true)
    errs=$(grep -c 'FAIL' "$log" || true)
    if [ "$status" -ne 0 ] && [ -z "$lat" ]; then
        emit "| $n | ${seconds}s | **运行失败（退出 ${status}）** | | | | | 见 $log |"
        tail -20 "$log"
        continue
    fi
    emit "| $n | ${seconds}s | ${rate:-?} | ${p50:-?}ms | ${p99:-?}ms | ${mx:-?}ms | ${heap:-?} | ${alloc:-?} | ${errs} 条 FAIL |"
    rm -f "$log"
done

emit ""
emit "「每帧分配」是进程内客户端+服务端合计（GC.GetTotalAllocatedBytes 差值 / 收发包数），
不是服务端专属数字；它回答「每搬一帧要造多少垃圾」，回答不了「这些垃圾是谁造的」。

判据：soak 自带的 p99 <= 50ms、托管堆增长 <= 10MB、收帧数 == 发帧数、Session/Actor 归零。"
emit "读法：这张表回答「本机回环、内存仓储、这个连接数下」能跑多少，不能外推到公网或跨机部署。"

if [ -n "$out" ]; then
    echo
    echo "已写入 $out"
fi
