#!/usr/bin/env bash
# MySQL 仓储实测：SaveAsync 的 INSERT / 条件 UPDATE 两条分支 + 并发乐观锁
# + 大小写敏感 + outbox / 定时器往返。
#
# 为什么要单独一条命令：`MySqlStateRepository` 的冲突检测靠
# 「条件 UPDATE 影响 0 行」和连接串的 UseAffectedRows=true，这两件事只经过编译是看不出来的。
#
#   ./scripts/verify_mysql.sh                                   # 默认 127.0.0.1:3306 / 库 apex_probe
#   ./scripts/verify_mysql.sh "Server=host;Port=3306;User ID=u;Password=p;Database=apex_probe"
#   APEX_MYSQL_URL=... ./scripts/verify_mysql.sh
#   ./scripts/verify_mysql.sh --optional                        # 连不上就 skip（verify.sh 用这个）
#
# 幂等：探针只用 `apex_probe_` 表前缀，开跑前 DROP、跑完再 DROP，
# 不碰 `--mysql` 主自测用的表，可以反复执行。
set -euo pipefail
cd "$(dirname "$0")/.."

OPTIONAL=0
MYSQL_URL=""
for arg in "$@"; do
    case "$arg" in
        --optional) OPTIONAL=1 ;;
        --*) echo "未知参数: $arg" >&2; exit 2 ;;
        *)  MYSQL_URL="$arg" ;;
    esac
done
MYSQL_URL="${MYSQL_URL:-${APEX_MYSQL_URL:-Server=127.0.0.1;Port=3306;User ID=root;Database=apex_probe}}"

# 先探端口：没有这一步，没装 mysqld 的机器上要等满连接超时才看到一句 connect failed
if ! python3 - "$MYSQL_URL" <<'PY'
import socket, sys

host, port = "127.0.0.1", 3306
for part in sys.argv[1].split(";"):
    if "=" not in part:
        continue
    key, value = part.split("=", 1)
    key = key.strip().lower()
    if key in ("server", "host", "data source", "datasource", "address", "addr", "network address"):
        host = value.strip()
    elif key == "port":
        port = int(value.strip())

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
        echo "skip: ${MYSQL_URL} 无监听（未装 mysqld 或未启动）—— 仓储实测本次未覆盖"
        exit 0
    fi
    # ${} 必须有：bash 3.2 会把紧跟其后的全角句号首字节吞进变量名
    echo "连不上 ${MYSQL_URL}。启动 mysqld 或传入连接串：" >&2
    echo "  ./scripts/verify_mysql.sh \"Server=127.0.0.1;Port=3306;User ID=root;Database=apex_probe\"" >&2
    echo "  （没有本机实例时：docker run --rm -d -p 3306:3306 -e MYSQL_ROOT_PASSWORD=apex -e MYSQL_DATABASE=apex_probe mysql:8.0）" >&2
    exit 1
fi

# 单独调用时也要能一次跑通，所以自己建（已建过就几秒）
dotnet build samples/Server.Host -v q --nologo >/dev/null

dotnet run --project samples/Server.Host --no-build -- --mysql-probe "$MYSQL_URL"
