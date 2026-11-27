# 架构体检与加固：交付顺序、判据与验证

2026-11-27。基线 `e88b87b`。这份记录只回答一件事：**这批改动按什么顺序、凭什么判据交付，以及现在能跑哪几条命令复核**。每条决策的「为什么」和「否决了什么」在各自的 note 里，这里不重复。

## 为什么按 S1→S4 分段

体检出来的 14 项不是一个平面。按「一项出事会不会放大成一片」排序，而不是按实现难易：

1. **S1 稳定性**——单项故障会传染的（定时器被一个卡住的 Actor 拖停、等待成环吃满 5s 超时、存储抖动把请求全变成 500）。这一段不修，后面所有能力都建在会雪崩的地基上。
2. **S2 集群**——多机之前必须先有「失败可见」，否则扩容只是把故障面积变大。
3. **S3 可观测**——没有指标和账本，S1/S2 的修复无法在生产里确认有效。
4. **S4 交付**——镜像、编排、密钥、表结构版本、协议灰度：这些决定改动能安全上线，不是功能。

## 各段提交与判据

| 段 | 覆盖 | 关键提交 | 判据（当次实测） |
| --- | --- | --- | --- |
| S1 | #1 定时器 #2 看门狗 #3 仓储韧性 #5 在途上限+判环 | `46b02cb` `f773107` `479c19e` `4933480` | `[88]` 健康 Actor 41ms 到账、`[91]` 6ms 判环；`capacity.sh` 8/64 连接不退化超 5% |
| S2 | #4 幂等账本 #12 网格 #10 分页恢复 | `34e7ee4` `1b4a1a4` `99b9c47` `961a32e` `59cd410` | `mesh.sh` 11 条、`cluster-mesh.sh` 8 条、`[113]` 四条（跨服业务端到端） |
| S3 | #6 Prometheus #7 `/debug/actors` #8 状态账本 #11 `/debug/config` | `c0fb69e` `7d468ba` `d9f1540` `1eb59c9` | `[103]` `[105]`；抓取端 `Content-Type: version=0.0.4` |
| S4 | #13 镜像/编排/密钥/表结构 #14 协议区间灰度 #9 KCP 参数化 | `6c8cabd` `57c2cdc` `d71129e` `3e589a2` | `image.sh`（69MB、SIGTERM 退出码 0）、`[108]` `[109]` `[110]` |

## 复核命令

```bash
./scripts/verify.sh                 # 契约 + 架构边界 + 构建 + 三传输自测 + 真库（约 10 分钟）
./scripts/mesh.sh                   # 两进程网格：推表、探活、杀对端、排空
./scripts/cluster-mesh.sh           # 容器网格：杀掉一个节点，另一个必须还活着
./scripts/verify_mongo.sh           # 真 Mongo 7.0（容器 nextmvp-mongo:13317）
./scripts/verify_mysql.sh "Server=127.0.0.1;Port=13306;User ID=root;Password=root;Database=apex_probe"
./scripts/image.sh                  # 镜像 + /healthz + SIGTERM 退出码
./scripts/alloc.sh                  # 每帧分配 A/B（同机对照才有意义）
```

当前基线：`verify.sh` EXIT=0，`[tcp]/[ws]/[kcp] PASS 1107`。

## 明确没有做的

- **真多机压测**：所有吞吐/延迟数字都来自同机回环；分进程数字（`alloc.sh`）只解决抢核，不解决网卡。
- **k8s 真集群**：清单只过 YAML 解析，本机无 `kubectl`。
- **Grafana 面板与告警规则**：指标都在（`/metrics?format=prometheus`），可视化不在本仓库。
- **在线表结构变更与回滚**：`SchemaMigrations` 只建 v1 基线；大表加列/双写/回填是另一个工程。
- **KCP 多线程泵**：单泵是结构事实（一条 UDP + kcp2k 非线程安全连接表），见 [kcp-single-pump-is-structural](../architecture/2026-11-27-kcp-single-pump-is-structural.md)。

## 复用这条流程时要注意

- **环境先于结论**：这台机器是多 agent 共用。`uptime` load >100 时 3s 等待窗口的自测必然偶发超时（`APEX_WAIT_MS` 是逃生口，不是修复）；残留 `Server.Host` 进程 + 低内存会出现 EXIT=143/137。先看负载再判断是不是自己改坏了。
- **多写者共用一个 checkout**：`git add -A` 会把别人的在途改动卷进自己的提交，必须精确路径；`ServerHost.cs` 这类热点文件被两条线同时改过，取文件级 diff 确认再提交。
- **一片一提交、每片跑同一条命令**：`verify.sh` 是唯一判据，跑绿才提交，红了先分环境与代码。
