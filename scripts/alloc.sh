#!/usr/bin/env bash
# 分配归因：把「每帧 N 字节」拆成服务端与客户端两半。
#
# 同一进程里跑 soak 时，GC.GetTotalAllocatedBytes 是进程级的，客户端与服务端的垃圾混在一个数字里，
# 只能得到「合计」。这里把它们分成两个进程：服务端自报 /healthz 的 allocatedBytes/frames，
# 客户端自报自己的每帧分配。两个数字摆在一起，才谈得上「服务端的每帧开销是多少」。
set -uo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
bin=${ALLOC_BIN:-$root/samples/Server.Host/bin/Debug/net8.0/Server.Host}
[ -x "$bin" ] || { echo "找不到可执行文件：$bin（先 dotnet build samples/Server.Host）"; exit 1; }

clients=${ALLOC_CLIENTS:-8}
seconds=${ALLOC_SECONDS:-30}
health=$((18600 + RANDOM % 300))
log=$(mktemp -t alloc-server-XXXXXX.log)
tokens=$(mktemp -t alloc-tokens-XXXXXX.txt)

accounts=""
for i in $(seq 1 "$clients"); do accounts="${accounts}load-$i,"; done
accounts=${accounts%,}

# 每个连接一个独立账号：同一 uid 再登录会把上一条连接踢掉，N 个连接就只剩 1 个在跑
HEALTHZ_PORT=$health SERVE_ACCOUNTS=$accounts "$bin" --serve >"$log" 2>&1 &
pid=$!
trap 'kill -9 $pid 2>/dev/null; rm -f "$tokens"' EXIT

field() { # field <json> <字段名>
  printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | head -1 | cut -d: -f2
}
healthz() { curl -s --max-time 2 "http://127.0.0.1:$health/healthz" || true; }

# 就绪：既要端口，也要票据（票在 listening 之后才打印）
i=0
while [ "$i" -lt 200 ]; do
  grep -q '^interop-token=' "$log" 2>/dev/null && \
    [ "$(grep -c '^interop-token=' "$log")" -ge "$clients" ] && break
  sleep 0.1
  i=$((i + 1))
done
if [ "$i" -ge 200 ]; then echo "服务端没能在 20s 内就绪："; sed -n 1,20p "$log"; exit 1; fi

sed -n 's/^interop-token=//p' "$log" | head -n "$clients" > "$tokens"
port=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$log" | head -1)
[ -n "$port" ] || { echo "解析不到游戏端口："; grep listening "$log"; exit 1; }

before=$(healthz)
frames0=$(field "$before" frames)
alloc0=$(field "$before" allocatedBytes)

echo "== 分配归因：$clients 连接 / ${seconds}s / 服务端 $pid / 游戏端口 $port =="
"$bin" --load "$port" --load-seconds "$seconds" --load-clients "$clients" --load-tokens "$tokens" \
  | sed 's/^/  [客户端] /'

after=$(healthz)
frames1=$(field "$after" frames)
alloc1=$(field "$after" allocatedBytes)

kill -TERM "$pid" 2>/dev/null
wait "$pid" 2>/dev/null
trap - EXIT
rm -f "$tokens"

python3 - "$frames0" "$frames1" "$alloc0" "$alloc1" "$seconds" <<'PY'
import sys
f0, f1, a0, a1, secs = (int(x) for x in sys.argv[1:6])
df, da = f1 - f0, a1 - a0
print()
print("| 项 | 值 |")
print("| --- | --- |")
print(f"| 服务端处理帧数 | {df} |")
print(f"| 服务端累计分配 | {da / 1024 / 1024:.1f}MB |")
print(f"| 服务端每帧分配 | {da / df if df else 0:.0f}B |")
print(f"| 服务端入站速率 | {df / secs:.0f} msg/s |")
print()
print("客户端每帧分配见上面那行「客户端分配」；两者相加≈同进程 soak 的每帧数（差值来自登录帧与探针）。")
PY
