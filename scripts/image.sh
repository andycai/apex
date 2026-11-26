#!/usr/bin/env bash
# 构建生产镜像并冒烟：起来 → /healthz 200 → SIGTERM → 退出码 0。
#
# 为什么冒烟必须在容器里做，而不是「本地 dotnet run 过了就行」：
# 镜像里跑的是 Native AOT 产物、非 root 用户、只读根文件系统、探针绑 0.0.0.0 ——
# 这四件事本地一个都验证不到。尤其探针地址：默认值（回环）在集群里根本连不上，
# 而日志里的地址看起来完全正常。
#
# 判据（任意一条不满足即非 0）：
#   ① 镜像构建成功；
#   ② /healthz 返回 200；
#   ③ SIGTERM 之后进程自己退出，退出码 0（不是被 SIGKILL）。
set -euo pipefail
cd "$(dirname "$0")/.."

if ! command -v docker >/dev/null 2>&1; then
    echo "[skip] 没有 docker，镜像冒烟不可用"
    exit 0
fi

TAG="${IMAGE_TAG:-apex-game:dev}"
NAME="apex-image-smoke-$$"
GAME_PORT="${GAME_PORT:-17101}"
HEALTH_PORT="${HEALTH_PORT:-18081}"

cleanup() { docker rm -f "${NAME}" >/dev/null 2>&1 || true; }
trap cleanup EXIT

echo "== 构建镜像 ${TAG} =="
docker build -f deploy/Dockerfile -t "${TAG}" . >/tmp/apex-image-build.log 2>&1 \
    || { echo "构建失败，日志：/tmp/apex-image-build.log"; tail -20 /tmp/apex-image-build.log; exit 1; }
echo "  镜像大小 $(docker image inspect "${TAG}" --format '{{.Size}}' | awk '{printf "%.0fMB", $1/1024/1024}')"

echo "== 起容器 =="
docker run -d --name "${NAME}" \
    -p "${GAME_PORT}:7101" -p "${HEALTH_PORT}:8080" \
    -e HEALTHZ_PORT=8080 -e HEALTHZ_ADDR=any -e DRAIN_GRACE_MS=200 \
    "${TAG}" --serve --port 7101 >/dev/null

echo "== 等 /healthz =="
ok=""
for _ in $(seq 1 100); do
    if curl -fsS "http://127.0.0.1:${HEALTH_PORT}/healthz" >/tmp/apex-image-healthz.json 2>/dev/null; then
        ok=1; break
    fi
    sleep 0.2
done
[ -n "${ok}" ] || { echo "FAIL /healthz 60s 内没有 200"; docker logs "${NAME}" | tail -20; exit 1; }
echo "  $(cat /tmp/apex-image-healthz.json | head -c 160)"
grep -q '"ok":true' /tmp/apex-image-healthz.json || { echo "FAIL /healthz 不是 ok:true"; exit 1; }

echo "== SIGTERM → 退出码必须为 0 =="
docker kill -s TERM "${NAME}" >/dev/null
code=""
for _ in $(seq 1 100); do
    code="$(docker inspect -f '{{.State.ExitCode}}' "${NAME}" 2>/dev/null || echo running)"
    [ "${code}" != "running" ] && break
    sleep 0.2
done
if [ "${code}" = "running" ]; then
    echo "FAIL 20s 内没有退出（排空卡住了）"; docker logs "${NAME}" | tail -20; exit 1
fi
[ "${code}" = "0" ] || { echo "FAIL 退出码 ${code}（应为 0：优雅停机而不是被强杀）"; docker logs "${NAME}" | tail -20; exit 1; }

echo "  PASS 退出码 0"
echo "== PASS 镜像冒烟（/healthz 200 + SIGTERM 退出码 0） =="
