#!/usr/bin/env bash
# MongoDB 实测：仓储（InsertOne / ReplaceOne + 并发乐观锁）+ 备份恢复演练。
#
# 为什么要单独一条命令：`MongoStateRepository` 在接进这里之前只经过编译，
# 从没在真库上跑过——而乐观锁是这个框架唯一的并发正确性保证。
#
#   ./scripts/verify_mongo.sh                    # 默认 mongodb://127.0.0.1:27017
#   ./scripts/verify_mongo.sh mongodb://host:27017
#   APEX_MONGO_URL=... ./scripts/verify_mongo.sh
#   ./scripts/verify_mongo.sh --optional         # 连不上就 skip（verify.sh 用这个）
#
# 幂等：探针只读写自己的库 `apex_probe`，开跑前 drop、跑完再 drop，
# 不碰 `--mongo` 主自测用的 `apex` 库，可以反复执行。
set -euo pipefail
cd "$(dirname "$0")/.."

OPTIONAL=0
MONGO_URL=""
for arg in "$@"; do
    case "$arg" in
        --optional) OPTIONAL=1 ;;
        --*) echo "未知参数: $arg" >&2; exit 2 ;;
        *)  MONGO_URL="$arg" ;;
    esac
done
MONGO_URL="${MONGO_URL:-${APEX_MONGO_URL:-mongodb://127.0.0.1:27017}}"

# 先探端口：没有这一步，没装 mongod 的机器上要等满三个超时才看到一句 connect failed
if ! python3 - "$MONGO_URL" <<'PY'
import socket, sys, urllib.parse

url = urllib.parse.urlparse(sys.argv[1])
host = url.hostname or "127.0.0.1"
port = url.port or 27017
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
        echo "skip: $MONGO_URL 无监听（未装 mongod 或未启动）—— 仓储实测本次未覆盖"
        exit 0
    fi
    # ${} 必须有：bash 3.2 会把紧跟其后的全角句号首字节吞进变量名
    echo "连不上 ${MONGO_URL}。启动 mongod 或传入连接串：" >&2
    echo "  ./scripts/verify_mongo.sh mongodb://127.0.0.1:27017" >&2
    exit 1
fi

# 单独调用时也要能一次跑通，所以自己建（已建过就几秒）
dotnet build samples/Server.Host -v q --nologo >/dev/null

dotnet run --project samples/Server.Host --no-build -- --mongo-probe "$MONGO_URL"

# 备份恢复演练：证明「导出→装回→逐字节一致→还能继续乐观锁」。
# 它和仓储探针共用同一个 mongod，但读写的是自己的两个库：
# 一条判据挂两次，是因为失败原因不同（仓储写错 / 把半个备份装回了库），混在一起看不出是哪种。
dotnet run --project samples/Server.Host --no-build -- --mongo-backup-probe "$MONGO_URL"
