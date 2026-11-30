# MEMORY

> Agent 运行记忆：环境事实、工具怪癖与跨会话工作约定。本文件由目标项目拥有，`copy` 只写一次。

## 写什么

一行一条 `- **主题：** 内容`；只写源码、配置与文档里读不到的事实——必须设置的路径与版本号、环境变量名（不写值）、工具怪癖（`X 会怎样 -> 改用 Y`）、跨会话约定（这个项目里谁跑测试、提交前必须做什么）。

## 不写什么

需要事件叙事的教训（`现象 -> 正确做法`）归 [`LESSONS.md`](LESSONS.md)；方案权衡归 Agent Note；沟通人格与偏好归 [`USER.md`](USER.md)。同一个事实只落一处，冲突时以更具体的文件为准。

## 记忆

- **.NET SDK：** 本机装了 10.0.300 / 9.0.307 / 8.0.410，项目目标框架是 `net10.0`（`global.json` 钉 10.0.100，`rollForward: latestFeature`）；用默认 `dotnet`（10.x SDK）构建是正常路径，不需要切 SDK。`bin/*/net8.0` 是迁移前遗留的旧产物目录，不是当前构建的输出，别从那里取二进制。
- **macOS 无 `timeout`：** 想把长命令封成限时执行，改用 `(cmd & pid=$!; sleep N; kill $pid)`，或让被测程序自己退出。
- **LSP 项目图会过期：** 批量重命名项目目录 / csproj 后，pi-lens 的 LSP 会对每个 .cs 报 `CS0518 Predefined type 'System.Object' is not defined`、`CS0246 The type or namespace name 'System' could not be found`。这是引用程序集未重新加载，不是代码错了——用 `dotnet build` 复核；LSP 报满屏时先怀疑它自己的图。
- **跨项目改名前缀的完整落点：** 改命名空间前缀时要同步 `proto/*.proto` 的 `option csharp_namespace`（DTO 落点，唯一来源）与 `proto/msg_id.json` 的 `constants_namespace`（MsgIds 类落点），以及生成器里的 `HandlerAttribute` 全名字符串——任一处漏改，生成器就静默识别不到任何 handler。号表里**不该**有 `csharp_namespace`，写了会撞 APX018。
- **本机没有 mysqld，也没有可用的 Docker 镜像源：** `docker.io` 与 `docker.m.daocloud.io` 都在拉取层被墙（前者 connection refused，后者 blob 域 i/o timeout），`brew install mysql` 的 bottle 下载也是 KB/s 级。可用的路子是阿里云镜像站的官方 tarball（约 176 MB，2 MB/s 级）：
  `curl -o /tmp/mysql8.tar.gz https://mirrors.aliyun.com/mysql/MySQL-8.0/mysql-8.0.28-macos11-arm64.tar.gz && tar xzf /tmp/mysql8.tar.gz -C /tmp`，然后
  `/tmp/mysql-8.0.28-macos11-arm64/bin/mysqld --initialize-insecure --basedir=/tmp/mysql-8.0.28-macos11-arm64 --datadir=/tmp/mysql-data`，
  起服务加 `--port=3307 --socket=/tmp/mysql3307.sock --mysqlx=OFF`（避开 3306 的潜在占用），建库用 `bin/mysql -h 127.0.0.1 -P 3307 -u root --protocol=TCP -e "CREATE DATABASE apex_probe"`。
  探针：`./scripts/verify_mysql.sh "Server=127.0.0.1;Port=3307;User ID=root;Database=apex_probe"`。`/tmp` 大小写不敏感，mysqld 会警告 `lower_case_table_names=2`，不影响探针（大小写断言测的是值不是表名）。
- **本机 mongod 不在 PATH 上：** 二进制在 `~/mongodb/bin/`（MongoDB 7.0，无 `mongosh`，只有 `mongod` / `mongos` / `install_compass`），数据目录 `~/mongodb-data`，已在 `127.0.0.1:27017` 后台跑着。`./scripts/verify_mongo.sh` 直接用默认连接串即可；`pgrep -fl mongod` 查是否在跑。不要为了跑探针去装 Docker 镜像。
