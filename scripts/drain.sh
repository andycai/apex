#!/usr/bin/env bash
# 停机的端到端证据：真进程、真信号、真退出码。
#
# 自测里的 [65] 只断言了标志与探针的语义；这里验的是「部署系统实际会做的事」——
# 给进程发 SIGTERM，然后看三样东西：探针在摘流窗口里回 503、进程自己排空后退出、
# 退出码是 0 而不是被信号打断的 143。没有这一条，「支持优雅停机」只是代码里的一句话。
set -uo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
bin=${DRAIN_BIN:-$root/samples/Server.Host/bin/Debug/net10.0/Server.Host}
[ -x "$bin" ] || { echo "找不到可执行文件：$bin（先 dotnet build samples/Server.Host）"; exit 1; }

fails=0
check() { # check <判定> <描述> [细节]
  if [ "$1" = 1 ]; then printf '  PASS %s\n' "$2"
  else printf '  FAIL %s%s\n' "$2" "${3:+ ($3)}"; fails=$((fails + 1)); fi
}

code_of() { # code_of <url>  -> HTTP 状态码，连不上时是 000
  curl -s -o /dev/null -w '%{http_code}' --max-time 2 "$1" 2>/dev/null || true
}

wait_for_log() { # wait_for_log <文件> <模式> <最长秒>
  local i=0
  while [ "$i" -lt "$((3 * 10))" ]; do
    grep -q "$2" "$1" 2>/dev/null && return 0
    sleep 0.1
    i=$((i + 1))
  done
  return 1
}

run_case() { # run_case <信号名> <信号> <摘流窗口ms> <期望退出码>
  local name=$1 sig=$2 grace=$3 expect=$4
  local port log pid http_before http_during http_code
  port=$((18100 + RANDOM % 500))
  log=$(mktemp -t drain-$name-XXXXXX.log)

  HEALTHZ_PORT=$port DRAIN_GRACE_MS=$grace "$bin" --serve >"$log" 2>&1 &
  pid=$!

  if ! wait_for_log "$log" '\[healthz\] http' 15; then
    printf '  FAIL [%s] 服务没起来（15s 内没有 healthz 就绪行）\n' "$name"
    sed -n '1,20p' "$log"
    kill -9 "$pid" 2>/dev/null
    fails=$((fails + 1))
    return
  fi

  http_before=$(code_of "http://127.0.0.1:$port/healthz")
  check "$([ "$http_before" = 200 ] && echo 1 || echo 0)" \
    "[$name] 运行时 /healthz 回 200" "实际 $http_before"

  kill -$sig "$pid"

  # 摘流窗口内探针必须已经变成 503：这是负载均衡唯一会看的东西
  if [ "$grace" -gt 0 ]; then
    sleep 0.4
    http_during=$(code_of "http://127.0.0.1:$port/healthz")
    check "$([ "$http_during" = 503 ] && echo 1 || echo 0)" \
      "[$name] 摘流窗口内 /healthz 回 503" "实际 $http_during"
  fi

  wait "$pid"
  http_code=$?

  check "$([ "$http_code" = "$expect" ] && echo 1 || echo 0)" \
    "[${name}] 退出码是 ${expect}（不是被信号打断的 143）" "实际 $http_code"
  check "$(grep -q '== 排空完成 ==' "$log" && echo 1 || echo 0)" \
    "[$name] 日志里有排空完成标记"
  rm -f "$log"
}

echo "== 停机端到端（真信号）=="
# 只测 SIGTERM：部署系统发的是它。SIGINT 在这里测不出来——非交互 shell 用 & 起的进程
# 会按 POSIX 继承 SIGINT=SIG_IGN，kill -INT 递给它等于扔进水里；Ctrl-C 的路径由
# Console.CancelKeyPress 覆盖，只能在真终端里验。
run_case sigterm TERM 1500 0
run_case sigterm-nograce TERM 0 0
echo "== $([ "$fails" -eq 0 ] && echo 停机通过 || echo 停机失败：$fails 项) =="
[ "$fails" -eq 0 ]
