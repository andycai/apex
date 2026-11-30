#!/usr/bin/env bash
# 分配归因：把「每帧 N 字节」拆成服务端与客户端两半。
#
# 同一进程里跑 soak 时，GC.GetTotalAllocatedBytes 是进程级的，客户端与服务端的垃圾混在一个数字里，
# 只能得到「合计」。这里把它们分成两个进程：服务端自报 /healthz 的 allocatedBytes/frames，
# 客户端自报自己的每帧分配。两个数字摆在一起，才谈得上「服务端的每帧开销是多少」。
set -uo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
bin=${ALLOC_BIN:-$root/samples/Server.Host/bin/Debug/net10.0/Server.Host}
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
# 限速必须关：默认 100 msg/s/连接，而压测每秒发几万帧 —— 一开限速，
# 几乎每个请求都被 429 拒掉，「每帧分配」量到的就是拒绝路径（实测踩过，872B 全无意义）。
HEALTHZ_PORT=$health SERVE_ACCOUNTS=$accounts SERVE_RATE=0 "$bin" --serve >"$log" 2>&1 &
pid=$!
trap 'kill -9 $pid 2>/dev/null; rm -f "$tokens"' EXIT

field() { # field <json> <字段名>
  printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | head -1 | cut -d: -f2
}
healthz() { curl -s --max-time 2 "http://127.0.0.1:$health/healthz" || true; }

# 就绪：既要端口，也要票据（票在 listening 之后才打印）
i=0
while [ "$i" -lt 200 ]; do
  grep -q '^interop-cred=' "$log" 2>/dev/null && \
    [ "$(grep -c '^interop-cred=' "$log")" -ge "$clients" ] && break
  sleep 0.1
  i=$((i + 1))
done
if [ "$i" -ge 200 ]; then echo "服务端没能在 20s 内就绪："; sed -n 1,20p "$log"; exit 1; fi

sed -n 's/^interop-cred=//p' "$log" | head -n "$clients" > "$tokens"
port=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$log" | head -1)
[ -n "$port" ] || { echo "解析不到游戏端口："; grep listening "$log"; exit 1; }

before=$(healthz)
frames0=$(field "$before" frames)
alloc0=$(field "$before" allocatedBytes)
limited0=$(field "$before" rateLimited)
unauth0=$(field "$before" rejectedUnauthenticated)

echo "== 分配归因：$clients 连接 / ${seconds}s / 服务端 $pid / 游戏端口 $port =="
"$bin" --load "$port" --load-seconds "$seconds" --load-clients "$clients" --load-tokens "$tokens" \
  | sed 's/^/  [客户端] /'

after=$(healthz)
frames1=$(field "$after" frames)
alloc1=$(field "$after" allocatedBytes)
limited1=$(field "$after" rateLimited)
unauth1=$(field "$after" rejectedUnauthenticated)

kill -TERM "$pid" 2>/dev/null
wait "$pid" 2>/dev/null
trap - EXIT
rm -f "$tokens"

python3 - "$frames0" "$frames1" "$alloc0" "$alloc1" "$seconds" "$limited0" "$limited1" "$unauth0" "$unauth1" <<'PY'
import sys
f0, f1, a0, a1, secs, l0, l1, u0, u1 = (int(x) for x in sys.argv[1:10])
df, da, dl, du = f1 - f0, a1 - a0, l1 - l0, u1 - u0
print()
print("| 项 | 值 |")
print("| --- | --- |")
print(f"| 服务端处理帧数 | {df} |")
print(f"| 服务端累计分配 | {da / 1024 / 1024:.1f}MB |")
print(f"| 服务端每帧分配 | {da / df if df else 0:.0f}B |")
print(f"| 服务端入站速率 | {df / secs:.0f} msg/s |")
print(f"| 被限速帧数 | {dl} |")
print(f"| 被认证闸门拒掉的帧数 | {du} |")
print()
if df and dl * 100 > df:
    print(f"== 归因无效：{dl * 100 / df:.1f}% 的帧被限速拒掉，量到的是拒绝路径 ==")
    print("   检查服务端是否以 SERVE_RATE=0 启动。")
    sys.exit(1)
if du * 100 > df:
    print(f"== 归因无效：{du * 100 / df:.1f}% 的帧被认证闸门拒掉，量到的是 401 路径 ==")
    print("   登录没真成功：查 --load 的凭据是密码还是票（服务端打印的是 account:password）。")
    sys.exit(1)
print("客户端每帧分配见上面那行「客户端分配」；两者相加≈同进程 soak 的每帧数（差值来自登录帧与探针）。")
PY
