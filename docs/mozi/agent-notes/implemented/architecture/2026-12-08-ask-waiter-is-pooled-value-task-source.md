# Ask 的等待器换成池化 `IValueTaskSource`，超时靠「武装代号」而不是 `WaitAsync`

- 日期：2026-12-08
- 状态：implemented

## 决定

`Actor.AskItem` 不再是 `record AskItem(object Message, TaskCompletionSource<object> Tcs)`，而是
`record AskItem : WorkItem, IValueTaskSource<object?>`：等待状态放在 `ManualResetValueTaskSourceCore<object?> _core`
里，实例从每个 Actor 的 `Stack<AskItem> _askPool` 租还。`AskAsync<TResp>` 由此从
`tcs.Task.WaitAsync(timeout ?? _askTimeout, ct)` 变成 `await item.WaitAsync()`。

配套的不变量（改动任何一条，四态语义就会漏）：

1. **超时/取消必须能被「撤回」**。`WaitAsync` 把这件事外包给了 BCL 的 CancellationPromise；自己实现就得有代号：
   字段 `_arm` / `_nextArm` 是武装代号，`TimeOut(long gen, Clock clock)` 先用 `ReferenceEquals` 认 timer、
   再用 `Interlocked.CompareExchange(ref _arm, 0, gen)` 丢弃迟到回调。少了这一步，消息开始执行后自己的超时
   仍会把结果置成 `TimeoutException`，「排队中超时 → 普通超时；已开始 → `ActorOutcomeUnknownException`」直接崩掉。
2. **`DeliveredByActor` 是语义判据，不是调试字段**。`Complete(result, error, fromActor)` 是唯一出口：
   Actor 交结果时 `fromActor: true`，超时/取消时 `false`。`AskAsync` 的 `catch` 只在 `!DeliveredByActor`
   时才翻译成 `ActorOutcomeUnknownException`——否则会把「恰好做完」错报成「结果未知」，去重表随之把一次成功的
   结果缓存成失败。
3. **`TryAbandon()` 成功的那条不能还池**。它还在邮箱里，回池会让旧队列项和新请求共用一个实例；
   交给 GC 是唯一安全的处理。
4. **`Clock` 的 CTS 只建一次**，之后用 `CancelAfter` 重排；放过炮的 Clock 由 `IsBroken` 判出来后换新。

## 为什么不是别的做法

- **`TaskCompletionSource` + `WaitAsync`（改动前）**：每轮 790.3B。`WaitAsync` 本身约 231B（promise + 定时器节点），
  而池化等待器把整个等待压到 400.0B——`alloc-attr` 里五个场景同步降了约 40%。
- **只把 `TCS` 换成池化 `IValueTaskSource`、仍用 `WaitAsync`**：微探针实测 239.9B/次，比 455.1B 的现状只好一半；
  `WaitAsync` 认得 `IValueTaskSource`，但 promise 与定时器节点照建，池化的收益被吃掉。
- **每 Actor 一个 `Timer` 做截止时间轮 + ActorSystem 内联准入去冲 300B**：能再降，但要把超时从「每次等待一个
  定时器」改成「每 Actor 一个扫描器」，语义面变大，而收益只有 ~100B/往返。判据因此改成两条可达且确定性的
  数字（空 Actor 往返 ≤ 600B、服务端每帧分配 ≤ 500B），不为一格数字换掉整个超时模型。
- **`CancellationToken.Register` 做超时**：探针实测 239.9B，等于把 `WaitAsync` 的节点换个名字重建一遍。

## 这件事怎么被验证

- `tests/Apex.SelfTest/SelfTestAskOutcome.cs`：`LateFailureIsReportedAsync` 证明「结果未知之后，那条消息自己的
  失败仍然有人管」——结构性断言 `WaiterHasNoTask()`（`AskItem` 的字段里没有 Task 或其内联结构体字段，因为
  没有 Task 就没有「没人读的故障任务」）+ 运行时兜底（强制 GC 三轮后 `TaskScheduler.UnobservedTaskException`
  计数为 0）+ `OnHandlerError` 恰好一次。同一文件的 `AskTimeoutSemantics` / `OutcomeUnknownIsNotReplayed` /
  `CommitFailureIsUnknown` / `SealedActorRejectsQueued` / `ShedReleasesDedupeKey` 锁住四态语义。
- `dotnet run --project samples/Server.Host --no-build` 连跑两次均 `PASS=1464 FAIL=0`（断言账本等值比对）。
- 分配：`dotnet run --project samples/Server.Host --no-build -- --alloc-attr`，见
  `.mozi/reports/2026-12-08-perf-and-slim.md` 阶段 2 执行记录（空 Actor 往返 790.3B → 400.0B）。

第一版实现漏了第 1、2 条不变量，自测当场抓出 5 条 FAIL 与两次 `SIGABRT`（定时器线程上给已 `Reset` 的
`_core` 设异常）。这条记在这里是因为：`WaitAsync` 帮你做的事，一旦自己实现就全是语义，而不是性能。
