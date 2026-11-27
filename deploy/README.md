# 交付形态

镜像与编排清单在这里。它们不是「示例」——判据是能在本机 `docker build` 起来、
`/healthz` 返回 200、`SIGTERM` 之后退出码 0。

## 为什么镜像用 Native AOT

两个理由，都不是「快一点」：

1. **仓库的架构约束是启动期零反射**，而反射式 `System.Text.Json` 只在 AOT 下才真的会炸。
   只跑 JIT 自测时这类缺陷完全没有信号（见 `scripts/aot.sh` 的注释）。
2. 冷启动从几百毫秒降到几十毫秒。滚动发布时探针更快通过，
   「maxUnavailable=0」的窗口更短，客户端被重置的概率更低。

构建阶段要 `clang` 与 `zlib1g-dev`：Linux 上的 Native AOT 链接依赖它们，
缺了会在 publish 的最后一步报 linker 错（前面全部编译通过，很容易误判成代码问题）。

## 构建与冒烟

```bash
docker build -f deploy/Dockerfile -t apex-game:latest .
./scripts/image.sh          # 构建 + 起容器 + 打 /healthz + SIGTERM 验退出码
```

`scripts/image.sh` 在没有 docker 的机器上 `[skip]` 退出 0（与 `aot.sh` 同样的约定）。

## 部署

```bash
kubectl apply -f deploy/kubernetes/configmap.yaml
# 用真实值生成 Secret（不要 apply secret.example.yaml 里的占位值）
kubectl create secret generic apex-game-secrets \
  --from-literal=token-key="$(openssl rand -base64 32)" \
  --from-literal=mesh-secret="$(openssl rand -base64 32)" \
  --dry-run=client -o yaml | kubectl apply -f -
kubectl apply -f deploy/kubernetes/deployment.yaml
kubectl apply -f deploy/kubernetes/service.yaml
kubectl apply -f deploy/kubernetes/pdb.yaml
```

## 三个容易搞错的地方

**探针分工。** `readinessProbe` 打 `/healthz`（摘流期间故意回 503，这是「不再接新连接」的唯一开关）；
`livenessProbe` 打 TCP。如果 liveness 也打 `/healthz`，正常停机会被判成进程死亡，
kubelet 在排空途中直接 SIGKILL——于是「优雅停机」在集群上从未真正发生过。

**终止预算。** `terminationGracePeriodSeconds` 必须大于
`DRAIN_GRACE_MS`（摘流观察窗，默认 5000）+ 排空预算（框架 10s）+ 收尾余量。
清单里给的是 30s；调到 10s 会稳定出现「少量客户端连接被重置」。

**密钥来源。** 只经 Secret → env 注入。命令行参数会出现在 `ps`、容器 spec 和 CI 日志里；
而 `SecretSource` 会在启动时拒绝空值、过短值和占位值（`changeme`/`example`…），
所以「忘了替换」是启动失败，不是带着人人皆知的密钥跑起来。

## 表结构版本

启动时按版本执行结构变更，并把版本记在 `{prefix}_schema`（MySQL 一行、Mongo 一个文档）。

- 库比代码**新** → 拒绝启动。旧代码跑新库会写坏新增的列，而且不报错。
- 库比代码**旧** → 默认自动迁移（`APEX_SCHEMA=apply`）；`APEX_SCHEMA=check` 只检查、落后就拒绝启动。
- 多节点同时启动 → `GET_LOCK`（MySQL）/ 带过期时间的锁文档（Mongo）保证只有一个节点在迁移，
  等锁超时 30s 后报错而不是并发 `ALTER`。
- 每一步都要求**幂等**：DDL 与版本写入没法进同一个事务（MySQL 的 DDL 隐式提交），
  "执行成功但版本没记上"必然存在，只能靠重跑安全兜住。

框架不做在线变更（大表加列、双写、分批回填）也不做回滚：那些属于具体某次发布的内容，
应写成一个步骤交给这里记录，而不是让框架替业务猜。要撤销一个变更，办法是加一步把它改回去。

## 还没做的

- **多版本协议灰度**（体检清单 #14）：`/debug/config` 已经能看到拓扑，但协议版本协商还没有。
