#!/usr/bin/env bash
# 容器网格：两个独立进程，杀一个，另一个必须还活着。
#
# 判据（任一不满足即失败）：
#   1. 两个节点的 /healthz 都是 200，且网格视图里各有 2 个对端
#   2. 硬杀（SIGKILL）logic-b 之后，logic-a 的 /healthz 仍是 200
#      —— 单点故障不能被算成「我自己也不健康」，否则摘流会摘掉活着的容量
#   3. logic-b 死后，从 logic-a 发起的探活失败；同一进程里第二次立刻命中退避
#   4. 重新起 logic-b，探活恢复成功（退避会过期，不是永久拉黑）
#   5. 两个节点收到 SIGTERM 后自行退出（退出码 0）
#
# 与 scripts/mesh.sh 的分工：那是两个本机进程（同一内核、同一套 socket），
# 这里是两个容器（独立网络命名空间与 cgroup），所以能看见「对端直接消失」。
set -o pipefail
cd "$(dirname "$0")/.."

COMPOSE=(docker compose -f deploy/docker-compose.mesh.yml)
SECRET=${APEX_MESH_SECRET:-cluster-mesh-0123456789abcdef0}
export APEX_MESH_SECRET="$SECRET"
HEALTH_A=http://127.0.0.1:17111/healthz
HEALTH_B=http://127.0.0.1:17112/healthz
FAIL=0

if ! command -v docker >/dev/null 2>&1; then
  echo "[skip] 本机没有 docker：容器网格验证不适用（真集群验证仍是缺口）"
  exit 0
fi
if ! docker info >/dev/null 2>&1; then
  echo "[skip] docker 守护进程不可用"
  exit 0
fi

pass() { echo "  PASS $*"; }
fail() { echo "  FAIL $*"; FAIL=$((FAIL + 1)); }

cleanup() { "${COMPOSE[@]}" down --remove-orphans >/dev/null 2>&1 || true; }
trap cleanup EXIT

echo "== 构建镜像 =="
"${COMPOSE[@]}" build logic-a >/dev/null || { echo "构建失败"; exit 1; }

echo "== 起两个节点 =="
"${COMPOSE[@]}" up -d >/dev/null || { echo "启动失败"; exit 1; }

wait_health() {
  local url=$1 deadline=$((SECONDS + 60))
  while [ $SECONDS -lt $deadline ]; do
    if curl -fsS "$url" >/dev/null 2>&1; then return 0; fi
    sleep 1
  done
  return 1
}

wait_health "$HEALTH_A" || { echo "logic-a 没起来"; docker logs "$("${COMPOSE[@]}" ps -q logic-a)" 2>&1 | tail -20; exit 1; }
wait_health "$HEALTH_B" || { echo "logic-b 没起来"; docker logs "$("${COMPOSE[@]}" ps -q logic-b)" 2>&1 | tail -20; exit 1; }

# master 推表要等一下：对端可能晚就绪，推送器按 500ms 起步重试（最多 5 次）。
BODY_A=""
for _ in $(seq 1 20); do
  BODY_A=$(curl -fsS "$HEALTH_A")
  case "$BODY_A" in *'"up":1'*) break ;; esac
  sleep 1
done
case "$BODY_A" in
  *'"node":"logic-b"'*) pass "[111] master 的网格视图里有 logic-b" ;;
  *) fail "[111] 网格视图不完整：$BODY_A" ;;
esac
case "$BODY_A" in
  *'"up":1'*) pass "[111] master 推表成功，对端链路已连通" ;;
  *) fail "[111] 对端一直没连上（推表没送到）：$BODY_A" ;;
esac
case "$BODY_A" in
  *'"node":"logic-a"'*) fail "[111] 网格视图把自己也算成对端了：$BODY_A" ;;
  *) pass "[111] 网格视图只列对端，不列自己" ;;
esac
case "$BODY_A" in
  *'"ok":true'*) pass "[111] 起表后 logic-a 仍然健康（推表没有把接收方弄挂）" ;;
  *) fail "[111] logic-a 不健康：$BODY_A" ;;
esac

echo "== 硬杀 logic-b（SIGKILL，不给排空机会）=="
"${COMPOSE[@]}" kill -s KILL logic-b >/dev/null 2>&1
sleep 2
CODE_A=$(curl -s -o /dev/null -w '%{http_code}' "$HEALTH_A")
if [ "$CODE_A" = "200" ]; then
  pass "[111] 对端消失不影响本节点存活判定（/healthz 仍 200）"
else
  fail "[111] 对端死掉把本节点判成了不健康（/healthz $CODE_A）——摘流会摘掉活着的容量"
fi

echo "== 从 logic-a 探活已死的 logic-b =="
PING_ARGS=(--mesh-ping logic-b --node logic-a --secret "$SECRET" \
  --node-port 17401 --peers "logic-a=logic-a:17401,logic-b=logic-b:17401")
PING1=$("${COMPOSE[@]}" exec -T logic-a /app/Server.Host "${PING_ARGS[@]}" 2>&1)
case "$PING1" in
  *失败*|*fail*|*错误*|*Error*) pass "[111] 对端不可达时探活明确失败：$(printf '%s' "$PING1" | tail -1)" ;;
  *) fail "[111] 对端已死但探活没报失败：$PING1" ;;
esac

PING2=$("${COMPOSE[@]}" exec -T logic-a /app/Server.Host \
  "${PING_ARGS[@]}" --mesh-ping-count 2 2>&1)
case "$PING2" in
  *退避*) pass "[111] 同一进程内第二次探活立刻命中退避（不重连、不排队）" ;;
  *) fail "[111] 第二次探活没有命中退避：$(printf '%s' "$PING2" | tail -2)" ;;
esac

echo "== 起回 logic-b =="
"${COMPOSE[@]}" start logic-b >/dev/null
wait_health "$HEALTH_B" || { fail "[111] logic-b 重启后没恢复健康"; }
sleep 3
PING3=$("${COMPOSE[@]}" exec -T logic-a /app/Server.Host "${PING_ARGS[@]}" 2>&1)
case "$PING3" in
  *退避*) fail "[111] 对端恢复后仍在退避里：$PING3" ;;
  *失败*|*fail*) fail "[111] 对端恢复后探活仍失败：$PING3" ;;
  *) pass "[111] 对端恢复后探活重新成功" ;;
esac

echo "== SIGTERM 排空 =="
"${COMPOSE[@]}" stop -t 20 >/dev/null 2>&1
for name in logic-a logic-b; do
  cid=$("${COMPOSE[@]}" ps -aq "$name" | head -1)
  code=$(docker inspect -f '{{.State.ExitCode}}' "$cid" 2>/dev/null || echo "?")
  if [ "$code" = "0" ]; then
    pass "[111] $name 收到 SIGTERM 后退出码 0"
  else
    fail "[111] $name 退出码 $code（排空没走完，或退出码没被如实上报）"
    docker logs "$cid" 2>&1 | tail -10
  fi
done

echo
if [ "$FAIL" -eq 0 ]; then
  echo "RESULT PASS 容器网格验证通过"
else
  echo "RESULT FAIL $FAIL 条判据失败"
  exit 1
fi
