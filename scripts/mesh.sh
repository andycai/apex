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
# master 用这份：故意把它自己的名字指向一个错的端口，用来钉住「撞名告警只打一行」。
# 表里的地址不会被它改掉（本机条目的地址以监听器为准），所以网格照常工作。
PEERS_SELF_WRONG="logic-a=127.0.0.1:9999,logic-b=127.0.0.1:$NODE_B_PORT"
LOG_A=$(mktemp -t mesh-a.XXXXXX.log)
LOG_B=$(mktemp -t mesh-b.XXXXXX.log)
FAIL=0

cleanup() {
  for pid in "${PID_A:-}" "${PID_B:-}" "${PID_C:-}" "${PID_D:-}"; do
    [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null && kill -TERM "$pid" 2>/dev/null
  done
  wait 2>/dev/null || true
}
trap cleanup EXIT

echo "== 构建 =="
dotnet build samples/Server.Host/Server.Host.csproj -v q -nologo >/dev/null || { echo "构建失败"; exit 1; }

DLL=samples/Server.Host/bin/Debug/net10.0/Server.Host.dll

echo "== 起对端（logic-b）=="
HEALTHZ_PORT=17312 dotnet "$DLL" --serve --port "$PORT_B" \
  --node logic-b --secret "$SECRET" --node-port "$NODE_B_PORT" \
  --peers "logic-a=127.0.0.1:$NODE_A_PORT" >"$LOG_B" 2>&1 &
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
  --peers "$PEERS_SELF_WRONG" >"$LOG_A" 2>&1 &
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
check "master 把表推到了对端" "grep -q '推送 v2：成功 1/1' '$LOG_A'"
check "对端记下了收到的表（接收方视角）" "grep -q '\[membership\] v2 nodes=2' '$LOG_B'"
check "对端日志没有异常" "! grep -qE '\[error\]|Unhandled exception' '$LOG_B'"

# 环的内容（本机 + 对端）：不验那个 是/否 分支——它在构造期就被守卫钉死了
# （「本机不在 ClusterNodes 里」直接抛，见 tests/Apex.SelfTest/SelfTestRouting.cs 的 [46]），
# 所以这里只验「环初值里同时有我和对端」，那才是本脚本能测到的回归
# （比如 --peers 的项被丢掉、初值退化成单节点）。
check "master 环初值含本机与对端" "grep -q '\[placement\] 环初值：logic-a,logic-b' '$LOG_A'"
check "对端环初值含本机与对端" "grep -q '\[placement\] 环初值：logic-a,logic-b' '$LOG_B'"
# --peers 里本机名指向别的端口时要告警，且**只告警一次**：
# 解析被调用两次时这句会打印两遍（真的发生过一次，修复是把解析结果留下来复用）。
check "撞名告警只打一次" "[ \"\$(grep -Fc '[warn] --peers 里「logic-a」' '$LOG_A')\" -eq 1 ]"

echo "== kill 掉对端 =="
kill -TERM "$PID_B" 2>/dev/null
wait "$PID_B" 2>/dev/null
unset PID_B

# 进程级退避：第一次连不上要快速失败（不是挂到 CallTimeout），
# 第二次在 2s 内必须命中退避、几乎不花时间。
# 退避是进程内状态：同一个进程连打两次才看得到，两个进程各打一次永远看不到。
PING=$(dotnet "$DLL" --mesh-ping logic-b --mesh-ping-count 2 --secret "$SECRET" --peers "$PEERS" 2>&1)
echo "$PING" | sed 's/^/  /'
MS2=$(printf '%s' "$PING" | sed -n 's/.*ping#2 .*用时 \([0-9][0-9]*\)ms.*/\1/p')

check "对端没了，调用快速失败（非挂到超时）" "printf '%s' \"\$PING\" | grep -q 'ping#1 logic-b: 失败'"
check "退避中：第二次几乎不花时间" "[ -n \"\$MS2\" ] && [ \"\$MS2\" -lt 500 ]"
check "退避中：错误文本说明原因" "printf '%s' \"\$PING\" | grep -q '退避中'"

echo "== 摘流 =="
kill -TERM "$PID_A" 2>/dev/null
kill -TERM "$PID_B" 2>/dev/null
wait "$PID_A"; CODE_A=$?
# 对端可能在上面的 kill 分支里已经被收走了，这里不能再 wait 一次。
[ -n "${PID_B:-}" ] && { wait "$PID_B"; } 2>/dev/null
unset PID_A PID_B

check "master 退出码 0" "[ ${CODE_A} -eq 0 ]"
# 对端是被 kill 掉的，退出码不参与判定（它有自己那条「主动摘流」的用例）
check "master 走完了排空" "grep -q '== 排空完成 ==' '$LOG_A'"

# --node-port 0（默认值）= 端口让系统分配。本机那条地址的端口要等起监听之后才存在，
# 早先版本先把表建好再起监听，表里本机端口是 0，对端解码要求 Port > 0 → 整帧被拒，
# 症状是 master 反复打「推给 X 失败：成员表帧被拒」、对端永远拿不到表（实测 100%）。
echo "== 再验一次：master 的节点端口由系统分配 =="
LOG_C=$(mktemp -t mesh-c.XXXXXX.log)
LOG_D=$(mktemp -t mesh-d.XXXXXX.log)
# logic-c 用 --node-port 0，它永远不会监听 17403：这里的地址只是个占位。
# 这正是本次修复的局限——非 master 的一方仍必须给一个固定端口，所以多机部署要固定端口或给 --node-listen。
HEALTHZ_PORT=17314 dotnet "$DLL" --serve --port 17304 \
  --node logic-d --secret "$SECRET" --node-port 17404 \
  --peers "logic-c=127.0.0.1:17403" >"$LOG_D" 2>&1 &
PID_D=$!
for i in $(seq 1 60); do nc -z 127.0.0.1 17404 2>/dev/null && break; sleep 0.2; done
HEALTHZ_PORT=17313 dotnet "$DLL" --serve --port 17303 \
  --node logic-c --master logic-c --secret "$SECRET" --node-port 0 \
  --peers "logic-d=127.0.0.1:17404" >"$LOG_C" 2>&1 &
PID_C=$!
for i in $(seq 1 60); do
  grep -q '推送 v3：成功 1/1' "$LOG_C" 2>/dev/null && break
  sleep 0.5
done
check "系统分配的端口进了成员表（主机没被换成监听地址、端口非 0）" \
  "grep -Eq '\\[mesh\\] 本机端口进表：logic-c=127\\.0\\.0\\.1:[1-9][0-9]*' '$LOG_C'"
check "系统分配端口时推表仍然成功" "grep -q '推送 v3：成功 1/1' '$LOG_C'"
check "对端收到带真实端口的表" "grep -q '\\[membership\\] v3 nodes=2' '$LOG_D'"
kill -TERM "$PID_C" 2>/dev/null; kill -TERM "$PID_D" 2>/dev/null
wait "$PID_C" 2>/dev/null; wait "$PID_D" 2>/dev/null
unset PID_C PID_D

echo
if [ "$FAIL" -eq 0 ]; then
  echo "== 网格通过 =="
  rm -f "$LOG_A" "$LOG_B" "$LOG_C" "$LOG_D"
  exit 0
fi
echo "== 网格失败：$FAIL 项（日志：$LOG_A $LOG_B）=="
exit 1
