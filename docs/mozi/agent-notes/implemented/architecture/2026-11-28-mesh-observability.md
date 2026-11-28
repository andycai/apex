# 跨服断连与验签拒绝有了消费者

Status: implemented

## 问题

`CrossServerNode` 早就暴露了 `ConnectionClosed` / `FrameRejects` / `LiveConnections` /
`CloseHandlerFaults`，但全仓没有任何消费者：链路断了、验签被拒、连接数掉了，本端一个字都不说。
`/healthz` 的 `mesh` 段只反映**出站**客户端看到的对端状态，入站那一半是黑盒。
而 `frameRejects` 是安全信号（非零意味着有人能往这条链路写字节，或两端密钥已经不一致），
没人看等于没有。

## 决策

1. 观测能力做成**独立接口** `IMeshObservability`（`LinkClosed` 事件 + `Snapshot()`），
   不塞进 `ICrossServerForwarder`。单节点部署与测试桩没有链路，逼它们实现一组永远返回 0 的
   成员，会让「实现了这个接口」不再等于「真的有观测」。
2. 宿主上开**独立的装配口子** `ServerHost.MeshObservability` / `ServerOptions.MeshObservability`。
   这是第一版做错的地方：最初把订阅挂在 `Forwarder` 的 setter 上，而生产里
   `server.Forwarder = new CrossServerForwarder(meshClient, self)` 那个对象不实现观测接口，
   入站一半的节点对象根本没被装上——自测绿色、生产零数据。
   第二版一度保留「不显式给 `MeshObservability` 时退回『转发表也实现观测接口就用它』」的回退，
   后来删掉了：回退只让装配**看起来**完整，而那种合并实现只看得到出站那一半，
   留着它等于给「我以为装上了」发一张许可证。
3. `_closes` 在 `RaiseConnectionClosed` 里**先加再判订阅者**：没有订阅者时也计数，
   否则「没人订阅」与「没有断连」长得一样。
4. `ServerCounters` 增加 `MeshAttached`，`/healthz` 的 `meshHealth` 段与 `[stats]` 的 mesh 字段
   由它决定出现与否，不再由「四个数非零」决定；`/metrics` 增加 `apex_mesh_installed 0|1`。
   理由：装了而四个数全零（刚启动、对端没连上）与没装是两种相反的处境。
5. 装配并发用 `_meshGate` 排序，并且**已释放之后只拒绝「新装」、不拒绝「拆除」**：
   第一版把两者一起拒掉，释放在退订那一步被自己拦住，订阅永久留在已释放的宿主上。
6. `Snapshot()` 里跨服四个数与其余计数来自两个不同时刻，XML 注释里写明「不要拿它们的比例做判断」。

## 曾考虑的替代方案

- **把四个数塞进 `ServerMetrics`**：那一层不该知道网络，也不该为了探针引入对 `CrossServerNode` 的依赖。
- **让 `CrossServerForwarder` 实现观测接口**：它只有出站客户端，入站的断连与验签拒绝它看不到，
  硬凑只会得到一个永远返回 0 的实现——比没有更糟，因为它看起来装了。
- **把 `meshHealth` 段做成恒在**：单服部署的 `/healthz` 体是脚本按固定字段解析的，恒在会让所有
  既有解析器多一个字段；用 `MeshAttached` 区分，两种部署各自稳定。
- **两个计数合并成一个**：装配之前的关闭只有对端数得到，合并会掩盖装配顺序问题。

## 口径边界

- 四个数**只统计入站**：出站失败在 `ForwardFailed` 上，没有对端连过来时它们确实是 0。
  不写清这一条，运维会把「0」读成「观测没工作」。
- `MeshStats.ConnectionRejects`（连接数超 `MaxConnections`、本端静默拒连）与
  `FrameRejects`（对端发的东西不对）分开计。前者漏计过一次：`OnConnected` 里直接 `Close()`
  什么都不记，表现是「对端一直连不上、本端 links 满着、closes 不动」。
- `/metrics` 里除 `apex_mesh_installed` 以外的跨服家族与 `/healthz` 的 `meshHealth` 同一口径：
  只在装了观测源时出现。恒印 0 会制造「这些数是不是坏了」的疑问。

## 附带：Notice 通道要有上界

接 `DiagnosticsBridge` 之后 `Notice` 第一次真的进了控制台，于是它的量级变成了问题：归属拒绝、
限速拒绝、断连都在热路径上，一个被刷的连接能每秒写几千行，而 `ConsoleLogSink` 里那把锁会把
整台机器的日志一起拖慢（症状是「服务变慢了但 CPU 不高」）。

`DiagnosticsBridge.Attach(server, sink, noticesPerSecond: N)` 给出上界（示例宿主取 100），
超出部分每秒补一行「已省略 N 行」——静默丢弃比刷屏更糟，因为「日志看着正常」本身就是误导。
`Error` 通道不设上界：程序缺陷本来就该叫醒人。

## 后果

- 跨服链路断了会进日志（`[mesh] 与节点「…」的链路关闭：…`）、进计数、进事件
  `ServerHost.MeshLinkClosed`；宿主订阅者抛异常只多打一行，不改写断连语义。
- 三条观测（日志、计数、事件）**互不传染**：先记账再观测，`Notice` 与每个
  `MeshLinkClosed` 订阅者各自兜底。第一版是「Notice 在最外层、事件走多播委托」，
  于是日志管道一抛，这一次断连的账和**所有**事件订阅者一起丢——多播遇第一个异常就停。
  回归入口是 `[117] 日志订阅者抛异常时其它订阅者仍收到事件`（删掉逐个兜底即变红）。
- 单服部署的 `/healthz`、`/metrics`、`[stats]` 输出与改动前逐字节一致（`MeshAttached=false`）。
- `ServerHost.Forwarder` 不再有「顺带订阅」的副作用，装配代码要分别设两个属性。
- 已知缺口：`meshRejects` 仍不会被任何周期任务主动检查（只有 `/healthz` 与告警系统看得到）；
  对端 `meshCloses` 与宿主 `MeshClosesObserved` 的差值没有自动化对账。

## 回归入口

- `[117]` `tests/Apex.SelfTest/SelfTestMeshObservability.cs`：含「真节点接真宿主」一组，
  用一条连上就断的 TCP 链路验证关闭计数、宿主事件与日志。
- 反向检查：把 `AttachMesh` 的订阅短路 → 8 条 `[117]` 变红；把 `MeshAttached` 恒置 false →
  `/healthz` 两条变红；把 `OnMeshLinkClosed` 的逐个订阅者发退回单个 `Invoke` →
  `[117] 日志订阅者抛异常时其它订阅者仍收到事件` 变红。
- `scripts/mesh.sh` 里「撞名告警只打一次」钉住的是 `--peers` 只解析一次：
  把 `seedPeers!` 换回原地再解析，脚本即红。
