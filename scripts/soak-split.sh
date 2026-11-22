#!/usr/bin/env bash
# 分进程长稳：服务端跑在 `--serve` 进程里，压测客户端是另一个进程。
#
# 为什么不直接用 `--soak N`：同进程里客户端与服务端抢同一个线程池，连接数一多，
# 量到的 p99 里混着「压测客户端自己排队」的时间。8 连接时两条路由都还好（同进程 8.6 万、
# 分进程 51 万 msg/s，差 6 倍已经说明抢核是主因），到 128 / 300 连接时这个混淆会大到
# 把「服务端排队」和「测量工具排队」搅在一起。所以连接数 ≥100 的长稳必须分进程测。
#
# 判据（服务端真相，不看客户端自述）：
#   1. 客户端进程自检全绿（不丢帧、登录全成功）——它是唯一知道「发出去了几帧」的一端
#   2. 服务端日志里没有 [error] / Unhandled / 慢消费者 / 拒绝连接
#   3. 摘流前 /healthz 仍是 200，排空后进程自己退出（退出码 0）
# 延迟、吞吐只作观测值进表，不用作阈值：同一台机器上别的构建会把它们抬起来。
set -uo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
bin=${SOAK_SPLIT_BIN:-$root/samples/Server.Host/bin/Release/net8.0/Server.Host}
[ -x "$bin" ] || { echo "找不到可执行文件：$bin（先 dotnet build samples/Server.Host -c Release）"; exit 1; }

clients=${SOAK_SPLIT_CLIENTS:-128}
seconds=${SOAK_SPLIT_SECONDS:-600}
health=$((18900 + RANDOM % 200))
log=$(mktemp -t soak-split-server-XXXXXX.log)
tokens=$(mktemp -t soak-split-tokens-XXXXXX.txt)
client_log=$(mktemp -t soak-split-client-XXXXXX.log)

accounts=""
for i in $(seq 1 "$clients"); do accounts="${accounts}load-$i,"; done
accounts=${accounts%,}

echo "== 分进程长稳：${clients} 连接 / ${seconds}s =="
# 未认证名额默认只到 MaxConnections 的 25%（256），300 连接会有一批在登录前被拒，
# 那时量到的就不是服务端吞吐而是名额上限。演练同时登录，就要把名额设到 >= 连接数。
MAX_UNAUTH=$((clients + 8)) HEALTHZ_PORT=$health SERVE_ACCOUNTS=$accounts "$bin" --serve >"$log" 2>&1 &
pid=$!
trap 'kill -9 $pid 2>/dev/null; rm -f "$tokens"' EXIT

field() { printf '%s' "$1" | grep -o "\"$2\":[0-9]*" | head -1 | cut -d: -f2; }
healthz() { curl -s --max-time 2 -o /dev/stdout -w '\n%{http_code}' "http://127.0.0.1:$health/healthz" || true; }

# 就绪要等到票全部打出来：listening 行早于账号登录，只等端口会拿到不足的票
i=0
while [ "$i" -lt 600 ]; do
  # 用 grep -c 的输出，别接 `|| echo 0`：没有匹配时它会打印 0 并以 1 退出，
  # 拼接会得到两行，[ ] 直接报 integer expression expected
  count=$(grep -c '^interop-token=' "$log" 2>/dev/null)
  [ "${count:-0}" -ge "$clients" ] && break
  sleep 0.1
  i=$((i + 1))
done
if [ "$i" -ge 600 ]; then echo "服务端没能在 60s 内就绪："; sed -n 1,20p "$log"; exit 1; fi

sed -n 's/^interop-token=//p' "$log" | head -n "$clients" > "$tokens"
port=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$log" | head -1)
[ -n "$port" ] || { echo "解析不到游戏端口："; grep listening "$log"; exit 1; }

before=$(healthz)
frames0=$(field "$before" frames)
alloc0=$(field "$before" allocatedBytes)
conns0=$(field "$before" connections)

"$bin" --load "$port" --load-seconds "$seconds" --load-clients "$clients" --load-tokens "$tokens" \
  >"$client_log" 2>&1
client_exit=$?
sed 's/^/  [客户端] /' "$client_log"

after=$(healthz)
frames1=$(field "$after" frames)
alloc1=$(field "$after" allocatedBytes)
conns1=$(field "$after" connections)
ok0=$(printf '%s' "$before" | grep -c '"ok":true' || true)

# 排空：SIGTERM 之后进程必须自己退出 0；退出码 143/134 说明它在排空之前就被打死了
kill -TERM "$pid" 2>/dev/null
drain=1
for _ in $(seq 1 100); do
  if ! kill -0 "$pid" 2>/dev/null; then drain=0; break; fi
  sleep 0.1
done
serve_exit=0
[ "$drain" -eq 0 ] && { wait "$pid" 2>/dev/null; serve_exit=$?; } || { kill -9 "$pid" 2>/dev/null; serve_exit=99; }
trap - EXIT
rm -f "$tokens"

errors=$(grep -cE '\[error\]|Unhandled Exception|慢消费者|拒绝连接' "$log" || true)

python3 - "$frames0" "$frames1" "$alloc0" "$alloc1" "$seconds" "$conns0" "$conns1" <<'PY'
import sys
f0, f1, a0, a1, secs, s0, s1 = (int(x) for x in sys.argv[1:8])
df, da = f1 - f0, a1 - a0
print()
print("| 项 | 值 |")
print("| --- | --- |")
print(f"| 服务端处理帧数 | {df} |")
print(f"| 服务端入站速率 | {df / secs:.0f} msg/s |")
print(f"| 服务端累计分配 | {da / 1024 / 1024:.1f}MB |")
print(f"| 服务端每帧分配 | {da / df if df else 0:.0f}B |")
print(f"| 在线连接（起 → 止） | {s0} → {s1} |")
PY

fail=0
# 别把 fail 计数写进 $( )：子 shell 里的自增出不来，脚本会永远报「通过」。
report() {
  if [ "$2" -eq 0 ]; then
    echo "  PASS $1${3:+（$3）}"
  else
    echo "  FAIL $1${3:+（$3）}"
    fail=$((fail + 1))
  fi
}
report "[split] 客户端自检全绿（不丢帧、登录全成功）" "$client_exit" "退出码 $client_exit"
report "[split] 服务端日志无错误（[error]/Unhandled/慢消费者/拒绝连接）" "$([ "$errors" -eq 0 ] && echo 0 || echo 1)" "${errors} 行"
report "[split] 压测期间 /healthz 仍是 200" "$([ "$ok0" -ge 1 ] && echo 0 || echo 1)"
report "[split] SIGTERM 后进程自己退出（排空成功）" "$serve_exit" "退出码 $serve_exit"
report "[split] 压测后在线连接回落到 0" "$([ "${conns1:-1}" -eq 0 ] && echo 0 || echo 1)" "connections=${conns1:-?}"

rm -f "$log" "$client_log"
if [ "$fail" -gt 0 ]; then echo "== 分进程长稳失败：${fail} 项 =="; exit 1; fi
echo "== 分进程长稳通过 =="
