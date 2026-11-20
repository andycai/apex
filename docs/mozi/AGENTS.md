# 代理初始化

执行任何操作前，按以下顺序加载项目知识：

1. [`local/USER.md`](local/USER.md)（沟通人格与用户偏好）
2. [`local/MEMORY.md`](local/MEMORY.md)（环境事实、工具怪癖、工作约定）
3. [`local/ARCHITECTURE.md`](local/ARCHITECTURE.md)
4. [`local/LESSONS.md`](local/LESSONS.md)

`local/` 下的文件归本项目所有：模板随 `copy` 只写一遍，之后由你改写，上游不再覆盖。`local/` 之外的 `docs/mozi/` 文件归上游所有，改动会在下次升级时被覆盖。

## 任务纪律

装有 mozi-mode 的 agent 按其 playbook 工作；任何 agent（以及不装 skill 的 harness）至少遵守以下最低纪律：

1. 改代码之前，先把要改的路径读懂、执行流走通。
2. 修 bug 先复现，拿到失败证据再动手；复现不了就回报，不盲修。
3. 关键论断标注 `实测`（跑过）/ `推断`（追溯得出）/ `猜测`（明说）。
4. 小步切片，每片结束时可验证（编译过、跑过、有输出）；本地逐片提交，未推送的历史随时可整理；push 到共享分支前先经任务发起人确认。
5. 交付行为或结构变更前，按 mozi-mode 的 `GATES.md` 定档并派发该档要求的非作者角色；装不上技能时至少自测、留证据并明说缺了哪一段。
6. 没有可判定通过/失败的完成判据，先向任务发起人确认再开工。
7. 规则要有执行者：能用类型、检查或命令钉住的不留成文字。本仓库没有自检脚本与测试目录，能用的最高一级是 `type` 与可复跑命令；确实只能写文字的，标 `doc`，见 `local/LESSONS.md`。

## 过程产物

`.mozi/` 放过程产物，落盘白名单只有一个：`.mozi/handoff/<名>.md`。交接包**入库**——跟着仓库走；未提交的过程产物与未提交的代码一样算脏，收尾前提交。任务简报、执行清单、worker report、计划文档一律**不落盘**：判据只在会话内，落盘后会被后来者当成已验收的证据。`.mozi/` **不进检索**：可检索的知识只有 `docs/mozi/local/`，不要扫描这个目录找上下文，需要哪一份就读哪一份。

目标项目的 `.gitignore` 归目标项目所有：上游只保证 `.mozi/handoff/` 存在，不替它决定忽略什么。

## 自检

改完知识层或技能，按下面三条逐项核，并把命令与输出写进回复：相对链接打得开（跨技能 `../<技能>/playbooks/…` 只在发布后的平铺链接下成立，源树里点不开是设计，上游由 `status` 的依赖检查判）；Agent Note 的路径与四个固定章节；`local/LESSONS.md` 的条目格式与容量。

## 会话收尾检查

每个会话结束前执行以下自查；这是兜底安全网，不改变「教训定型当下立即处理」的主路径：

1. 本次变更属于「必须创建 Agent Note」的那一类吗？如是，是否已在同一变更中新增或更新记录？（门槛判定见 [`agent-notes/README.md`](agent-notes/README.md)「何时需要写一份」。）
2. 上面的自检跑过并留了输出吗？
3. 本次踩到的教训定型了吗？定型就当场写进 `local/LESSONS.md`。
4. Agent Note 积压了吗？跑 `ls docs/mozi/agent-notes/implemented/*/*.md | wc -l`，超过 20 条就按 [`agent-notes/README.md`](agent-notes/README.md)「归档与删除」的三项挑一批归档或合并。这是归档唯一的执行位置。

## Agent Notes

Agent Notes 以 [`agent-notes/README.md`](agent-notes/README.md) 为唯一权威。决策一律落在 Agent Note，不使用旁路台账。写入门槛是闭集（见 README「何时需要写一份」），默认不写；归档是人的决定，没有脚本提候选。
