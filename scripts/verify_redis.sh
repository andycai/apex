#!/usr/bin/env bash
# Redis 实测：跨实例共享表（请求去重 / 玩家分布 / 消息配额）。
#
# 为什么要单独一条命令：三张表的正确性全押在 Lua 脚本上（SET NX 占位、
# 按持有凭据 CAS 完成、令牌桶按 Redis 服务端时间扣减）。这些在编译期一个错都暴露不出来，
# 而错的后果都很安静：去重表写坏 = 同一个幂等键执行两次（双倍发币），
# 配额写坏 = 限流形同虚设。
#
#   ./scripts/verify_redis.sh                    # 默认 127.0.0.1:6379
#   ./scripts/verify_redis.sh redis://host:6379
#   APEX_REDIS_URL=... ./scripts/verify_redis.sh
#   ./scripts/verify_redis.sh --optional         # 连不上就 skip（verify.sh 用这个）
#
# 幂等：探针的键前缀带进程号（`apexprobe<pid>:`），开跑前与跑完各清一次，
# 不碰任何别的键，可以反复执行。
set -euo pipefail
cd "$(dirname "$0")/.."

OPTIONAL=0
REDIS_URL=""
for arg in "$@"; do
    case "$arg" in
        --optional) OPTIONAL=1 ;;
        --*) echo "未知参数: $arg" >&2; exit 2 ;;
        *)  REDIS_URL="$arg" ;;
    esac
done
REDIS_URL="${REDIS_URL:-${APEX_REDIS_URL:-127.0.0.1:6379}}"

# 先探端口：没有这一步，没装 redis-server 的机器上要等满连接超时才看到一句 connect failed
if ! python3 - "$REDIS_URL" <<'PY'
import socket, sys, urllib.parse

raw = sys.argv[1]
if "://" not in raw:
    raw = "redis://" + raw
url = urllib.parse.urlparse(raw)
host = url.hostname or "127.0.0.1"
port = url.port or 6379
sock = socket.socket()
sock.settimeout(1)
try:
    sock.connect((host, port))
except OSError:
    sys.exit(1)
finally:
    sock.close()
PY
then
    if [ "$OPTIONAL" = 1 ]; then
        echo "skip: $REDIS_URL 无监听（未装 redis-server 或未启动）—— 共享表实测本次未覆盖"
        exit 0
    fi
    # ${} 必须有：bash 3.2 会把紧跟其后的全角句号首字节吞进变量名
    echo "连不上 ${REDIS_URL}。启动 redis-server 或传入连接串：" >&2
    echo "  redis-server --port 6379 --daemonize yes --save '' --appendonly no --dir /tmp" >&2
    echo "  ./scripts/verify_redis.sh 127.0.0.1:6379" >&2
    exit 1
fi

# 单独调用时也要能一次跑通，所以自己建（已建过就几秒）
dotnet build samples/Server.Host -v q --nologo >/dev/null

dotnet run --project samples/Server.Host --no-build -- --redis-probe "$REDIS_URL"
