#!/usr/bin/env bash
# 卡牌 + SLG 真实业务基准：跑 N 轮，取中位数并给出波动范围。
#
# 为什么必须多轮取中位数：这台机器同时跑着编辑器与其它进程，单轮 p99 的抖动
# 能差一倍。README 里已有「连跑三次有一次 exit=134」的记录——单轮数字不可信。
#
# 三档口径（同一份代码，量的是三件不同的事）：
#   --rate N    限速档：msg/s 恒等于目标值，只回答「按这个速率进来时延迟多少」
#   --saturate  饱和档：不限速、闭合回路，回答「这个连接数下最多跑多少」
#   --split     分进程档：客户端与服务端各一个进程，回答「服务端自己还剩多少核」
#
# 判据用法：容量类数字（msg/s、每帧分配）必须用 --saturate --split，
# 否则量到的是「客户端与服务端抢核的结果」，README 里同进程 8.6 万 vs 分进程 51 万就是这件事。
#
# 用法：
#   ./scripts/bench-cardslg.sh                        # 默认 Mongo + 2000 actors × 5 轮（限速 5000）
#   ./scripts/bench-cardslg.sh --saturate --runs 3    # 饱和档，同进程
#   ./scripts/bench-cardslg.sh --saturate --split     # 饱和档 + 分进程（容量判据用这个）
#   ./scripts/bench-cardslg.sh --in-memory --runs 3   # 内存仓储对照
set -euo pipefail

cd "$(dirname "$0")/.."

RUNS=5
ACTORS=2000
CONNECTIONS=64
RATE=5000
SECONDS=60
WARMUP=10
MONGO="mongodb://127.0.0.1:27017"
DATABASE="apex_bench"
IN_MEMORY=0
SATURATE=0
SPLIT=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --runs) RUNS="$2"; shift 2 ;;
        --actors) ACTORS="$2"; shift 2 ;;
        --connections) CONNECTIONS="$2"; shift 2 ;;
        --rate) RATE="$2"; shift 2 ;;
        --seconds) SECONDS="$2"; shift 2 ;;
        --warmup) WARMUP="$2"; shift 2 ;;
        --mongo) MONGO="$2"; shift 2 ;;
        --database) DATABASE="$2"; shift 2 ;;
        --in-memory) IN_MEMORY=1; shift ;;
        --saturate) SATURATE=1; shift ;;
        --split) SPLIT=1; shift ;;
        -h|--help) sed -n '2,22p' "$0"; exit 0 ;;
        *) echo "未知参数：$1" >&2; exit 2 ;;
    esac
done

if [[ $SATURATE -eq 1 ]]; then
    RATE=0
fi

MODE="限速 ${RATE}/s"
[[ $SATURATE -eq 1 ]] && MODE="饱和（不限速）"
TOPOLOGY="同进程（客户端与服务端抢核，msg/s 只能当下限看）"
[[ $SPLIT -eq 1 ]] && TOPOLOGY="分进程（客户端与服务端各一个进程）"

echo "== 卡牌+SLG 基准：${RUNS} 轮，${MODE}，${TOPOLOGY} =="
dotnet build samples/Bench.CardSlg/Bench.CardSlg.csproj -v q --nologo

BIN=samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg
[[ -x "$BIN" ]] || { echo "找不到可执行文件：$BIN" >&2; exit 1; }

ARGS=(--actors "$ACTORS" --connections "$CONNECTIONS" --rate "$RATE"
      --seconds "$SECONDS" --warmup "$WARMUP")
SERVER_ARGS=(--serve --actors "$ACTORS" --connections "$CONNECTIONS")
if [[ $IN_MEMORY -eq 0 ]]; then
    ARGS+=(--mongo "$MONGO" --database "$DATABASE")
    SERVER_ARGS+=(--mongo "$MONGO" --database "$DATABASE")
else
    echo "（内存仓储：写放大不代表 Mongo 真实成本）"
fi

LOGDIR=$(mktemp -d)
SRV_PID=""
cleanup() {
    [[ -n "$SRV_PID" ]] && kill -TERM "$SRV_PID" 2>/dev/null || true
    rm -rf "$LOGDIR"
}
trap cleanup EXIT

PORT=""
if [[ $SPLIT -eq 1 ]]; then
    # 服务端单独一个进程。它退出靠 SIGTERM：脚本跑完客户端再发信号，
    # 它退出前会把自己的「处理帧数 / 每帧分配 / 连接数」打出来——那段窗口里没有客户端在抢核。
    "$BIN" "${SERVER_ARGS[@]}" > "$LOGDIR/server.log" 2>&1 &
    SRV_PID=$!
    for _ in $(seq 1 600); do
        PORT=$(sed -n 's/^\[bench\]\[serve\] port=\([0-9]*\)$/\1/p' "$LOGDIR/server.log" | head -1)
        [[ -n "$PORT" ]] && break
        if ! kill -0 "$SRV_PID" 2>/dev/null; then
            echo "服务端进程提前退出：" >&2
            tail -20 "$LOGDIR/server.log" >&2
            exit 1
        fi
        sleep 0.1
    done
    [[ -n "$PORT" ]] || { echo "60s 内没等到服务端端口：" >&2; tail -20 "$LOGDIR/server.log" >&2; exit 1; }
    echo "服务端端口 ${PORT}（pid ${SRV_PID}）"
    ARGS=(--connect "$PORT" "${ARGS[@]}")
fi

for i in $(seq 1 "$RUNS"); do
    echo "--- run $i/$RUNS ---"
    if ! "$BIN" "${ARGS[@]}" > "$LOGDIR/run${i}.log" 2>&1; then
        echo "run $i 失败，最后 20 行：" >&2
        tail -20 "$LOGDIR/run${i}.log" >&2
        exit 1
    fi
    grep -E '^(吞吐|延迟 p50|延迟 p99|GC|客户端 GC|落库吞吐|落库/actor|服务端分配/帧|常驻内存)' "$LOGDIR/run${i}.log" || true
done

if [[ $SPLIT -eq 1 ]]; then
    kill -TERM "$SRV_PID" 2>/dev/null || true
    for _ in $(seq 1 600); do
        kill -0 "$SRV_PID" 2>/dev/null || break
        sleep 0.1
    done
    kill -9 "$SRV_PID" 2>/dev/null || true
    wait "$SRV_PID" 2>/dev/null || true
    SRV_PID=""
    echo
    echo "== 服务端自述（分进程窗口，无客户端抢核）=="
    grep -E '^(服务端处理帧数|服务端累计分配|服务端分配/帧|Actor 实例|连接数|GC)' "$LOGDIR/server.log" || true
fi

echo
# 分进程档下客户端日志里没有服务端的行（它们本来就不应该在那里）。
# 把 server.log 交给汇总，让「服务端分配/帧」「服务端入站速率」两行能填上，
# 否则表里一个「—」会让人以为指标没量到。
SERVER_LOG=""
[[ $SPLIT -eq 1 ]] && SERVER_LOG="$LOGDIR/server.log"
echo "== 汇总（${RUNS} 轮中位数，${MODE}，${TOPOLOGY}）=="
python3 - "$LOGDIR" "$RUNS" "$SERVER_LOG" <<'PY'
import re, statistics, sys, pathlib

logdir, runs = pathlib.Path(sys.argv[1]), int(sys.argv[2])
server_log = pathlib.Path(sys.argv[3]) if len(sys.argv) > 3 and sys.argv[3] else None
keys = {
    "吞吐 msg/s": r"^吞吐\s+([\d.]+) msg/s",
    "p50 ms": r"^延迟 p50\s+([\d.]+)",
    "p99 ms": r"^延迟 p99\s+([\d.]+)",
    "落库 MB/s": r"^落库吞吐\s+([\d.]+)",
    "落库 KB/actor/5s": r"^落库/actor\s+([\d.]+)",
    "服务端分配 B/帧": r"^服务端分配/帧\s+([\d.]+) B（最近",
    "服务端入站 msg/s": r"^服务端入站速率\s+([\d.]+)",
    "常驻内存 MB": r"^常驻内存\s+([\d.]+)",
    "GC gen2": r"^GC\s+gen0=\d+ gen1=\d+ gen2=(\d+)",
}

values = {k: [] for k in keys}
for i in range(1, runs + 1):
    text = (logdir / f"run{i}.log").read_text(encoding="utf-8")
    for name, pattern in keys.items():
        m = re.search(pattern, text, re.M)
        if m:
            values[name].append(float(m.group(1)))

# 分进程档：服务端的两个数字只有一份（服务端进程自己算的 10s 窗口）
if server_log is not None and server_log.exists():
    srv = server_log.read_text(encoding="utf-8")
    m = re.search(keys["服务端分配 B/帧"], srv, re.M)
    if m: values["服务端分配 B/帧"] = [float(m.group(1))]
    m = re.search(keys["服务端入站 msg/s"], srv, re.M)
    if m: values["服务端入站 msg/s"] = [float(m.group(1))]

width = max(len(k) for k in keys)
for name in keys:
    seen = values[name]
    if not seen:
        print(f"{name:<{width}}  —")
        continue
    median = statistics.median(seen)
    spread = f"{min(seen):.1f}–{max(seen):.1f}"
    # 波动幅度用「(max-min)/median」：不加这一列，范围看着窄也看不出它相对中位数是多少
    swing = (max(seen) - min(seen)) / median * 100 if median else 0
    print(f"{name:<{width}}  {median:.2f}   (范围 {spread}，摆动 {swing:.1f}%)")
PY
