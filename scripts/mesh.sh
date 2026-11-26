#!/usr/bin/env bash
# 两进程网格：master 起表并推给对端，两个进程都能正常摘流退出。
#
# 判据（任一不满足即失败）：
#   1. master 的日志里有 [mesh] 行且表内节点数为 2
#   2. 对端进程起来后它的 /healthz 仍是 200（推表没有把对端弄挂）
#   3. 两个进程收到 SIGTERM 后都自行退出，退出码 0
#
# 这里还没有「A 调 B 一条业务消息」：宿主目前没有跨服业务路由，客户端只被推送器用。
# 等到有跨服路由时再加这一条——现在加只会测到推送器自己。
set -o pipefail
cd "$(dirname "$0")/.."

SECRET="mesh-secret-0123456789abcdef0123"
PORT_A=17301
PORT_B=17302
NODE_A_PORT=17401
NODE_B_PORT=17402
PEERS="logic-a=127.0.0.1:$NODE_A_PORT,logic-b=127.0.0.1:$NODE_B_PORT"
LOG_A=$(mktemp -t mesh-a.XXXXXX.log)
LOG_B=$(mktemp -t mesh-b.XXXXXX.log)
FAIL=0

cleanup() {
  for pid in "${PID_A:-}" "${PID_B:-}"; do
    [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null && kill -TERM "$pid" 2>/dev/null
  done
  wait 2>/dev/null
}
trap cleanup EXIT

echo "== 构建 =="
dotnet build samples/Server.Host/Server.Host.csproj -v q -nologo >/dev/null || { echo "构建失败"; exit 1; }

DLL=samples/Server.Host/bin/Debug/net8.0/Server.Host.dll

echo "== 起对端（logic-b）=="
HEALTHZ_PORT=17312 dotnet "$DLL" --serve --port "$PORT_B" \
  --node logic-b --secret "$SECRET" --node-port "$NODE_B_PORT" \
  --peers "$PEERS" >"$LOG_B" 2>&1 &
PID_B=$!


# 等对端的节点端口真的在监听：master 起来就会推表，对端没监听时那一推是「连不上」，
# 而推送器不重试（下一版表才会再推），所以顺序反了这个用例永远红。
for i in $(seq 1 60); do
  nc -z 127.0.0.1 "$NODE_B_PORT" 2>/dev/null && break
  sleep 0.2
done

echo "== 起 master（logic-a）=="
HEALTHZ_PORT=17311 dotnet "$DLL" --serve --port "$PORT_A" \
  --node logic-a --master logic-a --secret "$SECRET" --node-port "$NODE_A_PORT" \
  --peers "$PEERS" >"$LOG_A" 2>&1 &
PID_A=$!

# 等两边把监听拉起来（最多 30s，AOT/冷启动比 Debug 慢的多）
for i in $(seq 1 60); do
  a=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:17311/healthz" 2>/dev/null)
  b=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:17312/healthz" 2>/dev/null)
  [ "$a" = "200" ] && [ "$b" = "200" ] && break
  sleep 0.5
done

check() { # 名称 条件命令
  if eval "$2"; then echo "  PASS $1"; else echo "  FAIL $1"; FAIL=$((FAIL + 1)); fi
}

check "master 打印了网格装配行" "grep -q '\[mesh\] 节点 logic-a' '$LOG_A'"
check "master 表内有 2 个节点" "grep -q '表内 2 个节点' '$LOG_A'"
check "对端在推表之后仍健康" "[ \"\$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:17312/healthz)\" = 200 ]"
check "master 把表推到了对端" "grep -q '推送 v1：成功 1/1' '$LOG_A'"
check "对端日志没有异常" "! grep -qE '\[error\]|Unhandled exception' '$LOG_B'"

echo "== 摘流 =="
kill -TERM "$PID_A" 2>/dev/null
kill -TERM "$PID_B" 2>/dev/null
wait "$PID_A"; CODE_A=$?
wait "$PID_B"; CODE_B=$?
unset PID_A PID_B

check "master 退出码 0" "[ ${CODE_A} -eq 0 ]"
check "对端退出码 0" "[ ${CODE_B} -eq 0 ]"
check "master 走完了排空" "grep -q '== 排空完成 ==' '$LOG_A'"

echo
if [ "$FAIL" -eq 0 ]; then
  echo "== 网格通过 =="
  rm -f "$LOG_A" "$LOG_B"
  exit 0
fi
echo "== 网格失败：$FAIL 项（日志：$LOG_A $LOG_B）=="
exit 1
