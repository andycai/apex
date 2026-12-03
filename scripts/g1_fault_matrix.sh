#!/usr/bin/env bash
# G1 故障矩阵：真单节点副本集（mongo:7）上的三次故障 × 三段进程（fault → retry → verify）。
#
# 三段为什么必须分开起进程：判据之一是「重启后从库里读还是自洽的」，同进程读第二次只证明内存没坏。
# 每个 phase 都退出码非 0 即失败；日志写在 $OUT。
#
# 用法：bash scripts/g1_fault_matrix.sh [A|B|C]（缺省三次都跑）
set -uo pipefail
cd "$(dirname "$0")/.."

FAULTS=("$@")
if [ ${#FAULTS[@]} -eq 0 ]; then FAULTS=(A B C); fi

CONTAINER=apex-rs0
MPORT=27018
MONGO="mongodb://127.0.0.1:${MPORT}/?replicaSet=rs0"
REDIS="${G1_REDIS:-127.0.0.1:6379}"
OUT="${G1_OUT:-/tmp/g1-logs}"
RUN="$(date +%Y%m%d-%H%M%S)"
mkdir -p "$OUT"

# macOS 自带 bash 3.2：没有关联数组，用 case 分发。
port_for() { case "$1" in A) echo 27031;; B) echo 27032;; C) echo 27033;; esac; }
wc_for() { case "$1" in B) echo 2;; *) echo 0;; esac; }

dotnet build Apex.sln -c Release >/dev/null || { echo "build failed"; exit 1; }
export APEX_WAIT_MS=60000

fail=0
for f in "${FAULTS[@]}"; do
  db="apex_g1_$(echo "$f" | tr 'A-Z' 'a-z')"
  key="apexg1:$f:$RUN"
  port="$(port_for "$f")"
  wc="$(wc_for "$f")"

  echo "=== 故障 ${f}（db=${db} port=${port} wc=${wc:-majority} redis-key=${key}） ==="
  docker exec "$CONTAINER" mongosh --port "$MPORT" --quiet \
    --eval "db.getSiblingDB('$db').dropDatabase()" >/dev/null

  for phase in fault retry verify; do
    log="$OUT/$f-$phase.log"
    echo "--- phase=${phase} → ${log}"
    dotnet run --project samples/Server.Host -c Release --no-build -- \
      --g1-fault "$f" --g1-phase "$phase" --g1-mongo "$MONGO" --g1-wc "$wc" \
      --g1-port "$port" --g1-container "$CONTAINER" --g1-redis "$REDIS" \
      --g1-redis-key "$key" --g1-db "$db" >"$log" 2>&1
    code=$?
    cat "$log"
    if [ $code -ne 0 ]; then
      echo "--- phase=${phase} 失败（exit=${code}）"
      fail=1
    fi
    # fault phase 之后要确保容器没被留在暂停/从库状态（失败路径也一样）。
    if [ "$phase" = "fault" ]; then
      docker unpause "$CONTAINER" >/dev/null 2>&1 || true
      for _ in $(seq 1 60); do
        primary=$(docker exec "$CONTAINER" mongosh --port "$MPORT" --quiet \
          --eval 'db.hello().isWritablePrimary' 2>/dev/null | tr -d '\r')
        [ "$primary" = "true" ] && break
        sleep 1
      done
      docker exec "$CONTAINER" mongosh --port "$MPORT" --quiet \
        --eval "db.getSiblingDB('admin').runCommand({configureFailPoint:'failCommand',mode:'off'}).ok" \
        >/dev/null 2>&1
    fi
    [ $code -ne 0 ] && break
  done
done

echo "=== 汇总：$([ ${fail} -eq 0 ] && echo 全绿 || echo 有失败)（日志在 ${OUT}） ==="
exit $fail
