# 标识前缀整体改成 Apex：一次硬切，不留旧名兼容分支

- 日期：2026-11-25
- 状态：implemented

## 问题

本仓库的运行时词汇同时出现在四个不同的地方，它们改起来代价不同：

1. **编译期**：程序集名、命名空间、NuGet 包 ID、源生成器诊断号、生成代码的命名空间。
2. **持久化**：MongoDB 库名。已写入 `nexts` 库的状态不会因为代码改名而自己搬家。
3. **运维约定**：环境变量（连接串、TLS 证书路径、探针等待时长）与遥测的 meter/标签前缀。
4. **跨仓接口**：CI 里指向兄弟仓的位置（`NEXTS_ROOT`）、GitHub 仓库名、本机检出目录名。

前两类改名只影响「下一次构建/下一次连接」，第三类影响已经在跑的部署配置，第四类影响另一个仓库的脚本——它们不可能用同一种方式落地。

## 决策

**一次硬切，不留别名、不回退旧值、不做双库双读。** 改名后：

- 程序集、命名空间、包 ID、proto 的 `csharp_namespace` 与 `constants_namespace` 全部换成 `Apex` 前缀；`proto/msg_id.json` 与生成器里的全名字符串必须同时改，否则生成代码与 protoc 产物的命名空间会分叉（这条已在 `docs/mozi/local/ARCHITECTURE.md` 的命名空间约定里）。
- 生成器诊断号前缀换成 `APX`（`APX000`…`APX0xx`），不是 `APEX`——四个字母会长到跟字段名一样宽，而编号表本来就窄。
- **`NextBattle.*` 不改**：战斗内核是领域名，不是框架标识，`src/NextBattle.Core` 的程序集名与命名空间保持原样。
- 遥测 meter 名与标签前缀换成 `apex.*`；MongoDB 库名换成 `apex` / `apex_probe` / `apex_bench` / `apex_aot_guard`。
- 环境变量换成 `APEX_*`（`APEX_MONGO_URL`、`APEX_MONGO_ALLOW_SKIP`、`APEX_TLS_PFX`、`APEX_TLS_PFX_PASSWORD`、`APEX_WAIT_MS`、`APEX_SPEC`）。

**跨仓接口名也不跟着改**：兄弟仓 CI 里的 `NEXTS_ROOT`、`NEXTS_REPO_TOKEN`、checkout 目录 `nexts-src`、GitHub 仓库名，以及本机检出目录 `nexts`。它们是「指向另一个仓库在哪」的坐标，两侧要同时改才有意义；单侧改只会让另一侧的脚本静默找不到人（`check_kcp_vendor.py` 会把这种情况打成 `[skip]` 然后返回 0，即跳过不可见）。

## 为什么硬切而不是兼容

- **没有需要兼容的存量。** 本仓库尚未发布过包，`ApexVersion` 之下没有已安装的下游。
- **兼容分支会永久留在代码里。** 「读 `APEX_MONGO_URL`，没有就退回 `NEXTS_MONGO_URL`」这类回退，在改名完成后没有任何触发条件可以删除，只会变成下一个人要读懂的哑分支。
- **两侧同时改是可验证的。** 兄弟仓的 `ProjectReference`、`check_kcp_vendor.py` 的 vendored 副本比对、跨仓联调用例都在同一工作区里，`scripts/verify.sh` 与 `tools/ci/package-deps-check.sh` 一跑就知道有没有漏。不能验证的兼容层换不来确定性。

## 曾考虑的替代方案

**保留 `NEXTS_*` 环境变量，只改编译期标识。** 落选的直接理由是范围：运维约定里的 `nexts` 与遥测指标前缀同属对外可见名称，只改一半会让「项目叫 Apex」这件事在连接串和监控面板上仍然读作 nexts。代价是既有部署的配置要改一次——接受，因为改名本来就是一次性的动作。

**给 MongoDB 库名做双库读（先读 `apex`，空则读 `nexts`）。** 落选：双库读要引入一次性的「搬家」语义，却没有迁移脚本去保证搬完能读对；半成的双读比干净的硬切更难排查。这里直接接受旧库数据在新版本里不可见。

**把 GitHub 仓库名与检出目录也一起改。** 落选于本次变更：它要动兄弟仓的 CI 变量、checkout 路径与本机目录，属于跨仓的同步动作，而本次的可验证范围是「两仓构建与自测全绿」。留作独立动作。

## 后果

- **旧部署的配置会静默回到默认值。** 仍用 `NEXTS_MONGO_URL` 的机器不会再连到指定 mongod，而是走默认 `mongodb://127.0.0.1:27017`。这是硬切要付的代价，改配置即可。
- **`nexts` 库里的状态不会被新版本读到。** 需要保留数据时手工迁移或改库名。
- **同一套名字在四个位置不再一致**：代码与运维词汇是 `Apex`，跨仓坐标与检出目录仍是 `nexts`（2026-11-30 起仓库名与检出目录已改为 `apex`，见文末「后续」）。看到 `nexts` 时按「另一侧的位置」理解，不要顺手改成 `apex`——那会打断 `check_kcp_vendor.py` 的双份拷贝比对与兄弟仓的联调。
- **打包元数据会先指向一个还没改名的仓库。** `Directory.Build.props` 的 `PackageProjectUrl` / `RepositoryUrl` 已写成 `https://github.com/andycai/apex`，而 GitHub 仓库此刻仍叫 `nexts`——在这两处同步之前，nupkg 里的链接是死链。取舍是：让发布物跟随目标名（改名后即一致），而不是锁定旧名再改一次。
- **收益**：改名之后没有一处需要「先读新名再退回旧名」的分支，诊断号、包 ID 与库名都只有一种写法。

## 后续：仓库名与检出目录已改为 `apex`（2026-11-30）

上次决策把「GitHub 仓库名与检出目录也一起改」留作独立动作，该动作已完成，事实更新如下（决策本体不变）：

- GitHub 仓库名与 origin 均为 `https://github.com/andycai/apex.git`；本机检出目录为 `/Users/andy/Workspace/github/andycai/apex`（旧路径 `.../andycai/nexts` 已不存在）。
- `package.json` / `package-lock.json` 的 `name` 为 `apex`；`USAGE.md` 的 clone 步骤已改成 `cd apex`。
- `Directory.Build.props` 的 `PackageProjectUrl` / `RepositoryUrl` 与仓库名一致，nupkg 里的链接不再是死链。
- 兄弟仓 CI 里的 `NEXTS_ROOT` / `NEXTS_REPO_TOKEN`、checkout 目录 `nexts-src` 不在本仓内，本仓无入站引用，仍需两侧同步时才改。
- MongoDB 旧库 `nexts` 的存量状态依旧不会被读到（原「后果」不变，需要时手工迁移）。
