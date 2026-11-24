# MEMORY

> Agent 运行记忆：环境事实、工具怪癖与跨会话工作约定。本文件由目标项目拥有，`copy` 只写一次。

## 写什么

一行一条 `- **主题：** 内容`；只写源码、配置与文档里读不到的事实——必须设置的路径与版本号、环境变量名（不写值）、工具怪癖（`X 会怎样 -> 改用 Y`）、跨会话约定（这个项目里谁跑测试、提交前必须做什么）。

## 不写什么

需要事件叙事的教训（`现象 -> 正确做法`）归 [`LESSONS.md`](LESSONS.md)；方案权衡归 Agent Note；沟通人格与偏好归 [`USER.md`](USER.md)。同一个事实只落一处，冲突时以更具体的文件为准。

## 记忆

- **.NET SDK：** 本机装了 10.0.300 / 9.0.307 / 8.0.410，项目目标框架是 `net8.0`；用默认 `dotnet`（10.x SDK）构建 net8.0 工程是正常路径，不需要切 SDK。
- **macOS 无 `timeout`：** 想把长命令封成限时执行，改用 `(cmd & pid=$!; sleep N; kill $pid)`，或让被测程序自己退出。
- **LSP 项目图会过期：** 批量重命名项目目录 / csproj 后，pi-lens 的 LSP 会对每个 .cs 报 `CS0518 Predefined type 'System.Object' is not defined`、`CS0246 The type or namespace name 'System' could not be found`。这是引用程序集未重新加载，不是代码错了——用 `dotnet build` 复核；LSP 报满屏时先怀疑它自己的图。
- **跨项目改名前缀的完整落点：** 改命名空间前缀时要同步 `proto/*.proto` 的 `option csharp_namespace`（DTO 落点，唯一来源）与 `proto/msg_id.json` 的 `constants_namespace`（MsgIds 类落点），以及生成器里的 `HandlerAttribute` 全名字符串——任一处漏改，生成器就静默识别不到任何 handler。号表里**不该**有 `csharp_namespace`，写了会撞 NXT018。
- **本机 mongod 不在 PATH 上：** 二进制在 `~/mongodb/bin/`（MongoDB 7.0，无 `mongosh`，只有 `mongod` / `mongos` / `install_compass`），数据目录 `~/mongodb-data`，已在 `127.0.0.1:27017` 后台跑着。`./scripts/verify_mongo.sh` 直接用默认连接串即可；`pgrep -fl mongod` 查是否在跑。不要为了跑探针去装 Docker 镜像。
