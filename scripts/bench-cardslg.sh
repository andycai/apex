#!/usr/bin/env bash
# 卡牌 + SLG 真实业务基准：跑 N 轮，取中位数。
#
# 为什么必须多轮取中位数：这台机器同时跑着编辑器与其它进程，单轮 p99 的抖动
# 能差一倍。README 里已有「连跑三次有一次 exit=134」的记录——单轮数字不可信。
#
# 用法：
#   ./scripts/bench-cardslg.sh                        # 默认 Mongo + 2000 actors × 5 轮
#   ./scripts/bench-cardslg.sh --in-memory --runs 3   # 内存仓储对照
#   ./scripts/bench-cardslg.sh --actors 5000 --rate 5000 --seconds 60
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
        -h|--help) sed -n '2,15p' "$0"; exit 0 ;;
        *) echo "未知参数：$1" >&2; exit 2 ;;
    esac
done

echo "== 卡牌+SLG 基准：$RUNS 轮 =="
dotnet build samples/Bench.CardSlg/Bench.CardSlg.csproj -v q --nologo

BIN=samples/Bench.CardSlg/bin/Debug/net10.0/Bench.CardSlg
[[ -x "$BIN" ]] || { echo "找不到可执行文件：$BIN" >&2; exit 1; }

ARGS=(--actors "$ACTORS" --connections "$CONNECTIONS" --rate "$RATE"
      --seconds "$SECONDS" --warmup "$WARMUP")
if [[ $IN_MEMORY -eq 0 ]]; then
    ARGS+=(--mongo "$MONGO" --database "$DATABASE")
else
    echo "（内存仓储：写放大不代表 Mongo 真实成本）"
fi

LOGDIR=$(mktemp -d)
trap 'rm -rf "$LOGDIR"' EXIT

for i in $(seq 1 "$RUNS"); do
    echo "--- run $i/$RUNS ---"
    if ! "$BIN" "${ARGS[@]}" > "$LOGDIR/run$i.log" 2>&1; then
        echo "run $i 失败，最后 20 行：" >&2
        tail -20 "$LOGDIR/run$i.log" >&2
        exit 1
    fi
    grep -E '^(吞吐|延迟 p50|延迟 p99|GC|落库吞吐|落库/actor|服务端分配/帧|常驻内存)' "$LOGDIR/run$i.log" || true
done

echo
echo "== 汇总（${RUNS} 轮中位数）=="
python3 - "$LOGDIR" "$RUNS" <<'PY'
import re, statistics, sys, pathlib

logdir, runs = pathlib.Path(sys.argv[1]), int(sys.argv[2])
keys = {
    "吞吐 msg/s": r"^吞吐\s+([\d.]+) msg/s",
    "p50 ms": r"^延迟 p50\s+([\d.]+)",
    "p99 ms": r"^延迟 p99\s+([\d.]+)",
    "落库 MB/s": r"^落库吞吐\s+([\d.]+)",
    "落库 KB/actor/5s": r"^落库/actor\s+([\d.]+)",
    "服务端分配 B/帧": r"^服务端分配/帧\s+([\d.]+)",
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

width = max(len(k) for k in keys)
for name in keys:
    seen = values[name]
    if not seen:
        print(f"{name:<{width}}  —")
        continue
    median = statistics.median(seen)
    spread = f"{min(seen):.1f}–{max(seen):.1f}"
    print(f"{name:<{width}}  {median:.2f}   (范围 {spread})")
PY
