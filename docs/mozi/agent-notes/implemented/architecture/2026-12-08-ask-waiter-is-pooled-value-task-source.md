# Ask 的等待器换成池化 `IValueTaskSource`，超时靠「武装代号」而不是 `WaitAsync`

- 日期：2026-12-08
- 状态：implemented

## 决定

`Actor.AskItem` 不再是 `record AskItem(object Message, TaskCompletionSource<object> Tcs)`，而是
`record AskItem : WorkItem, IValueTaskSource<object?>`：等待状态放在 `ManualResetValueTaskSourceCore<object?> _core`
里，实例从每个 Actor 的 `Stack<AskItem> _askPool` 租还。`AskAsync<TResp>` 由此从
`tcs.Task.WaitAsync(timeout ?? _askTimeout, ct)` 变成 `await item.WaitAsync()`。

配套的不变量（改动任何一条，四态语义就会漏）：

1. **超时/取消必须能被「撤回」，而且迟到的那一炮不能打在下一次请求上**。`WaitAsync` 把这件事外包给了 BCL 的
   CancellationPromise；自己实现就得有代号：字段 `_arm` / `_nextArm` 是武装代号，`TimeOut(long gen, Clock clock)`
   先用 `ReferenceEquals` 认 timer、再用 `Interlocked.CompareExchange(ref _arm, 0, gen)` 丢弃迟到回调。少了这一步，
   消息开始执行后自己的超时仍会把结果置成 `TimeoutException`，「排队中超时 → 普通超时；已开始 →
   `ActorOutcomeUnknownException`」直接崩掉。**但只有代号不够**：等待器是池化的，`Disarm()` 之后才真正跑起来的
   计时器回调读到的是「当前代号」而不是「排这一炮的那一代」，于是会误杀下一个请求；在已取消的 CTS 上
   `CancelAfter` 又是空操作，新请求还会彻底失去计时器。所以 `Clock` 还要记 `_deadline`（`MonotonicTimer.DeadlineAfter`），
   `Arm` 先写 `_deadline` 再写 `_gen`，`Fire` 先读 `_gen` 再判「到点没有」，CTS 已取消时换一个新的。
   **而「迟到的炮不误杀」和「这一代还有计时器」是两件事**：`Cancel()` 会先拆掉本 CTS 上正挂着的 timer 再跑回调，
   所以那一炮就算被正确丢弃，也会把新一代排上的 timer 一起带走——等待器唯一的出口没了，`AskAsync` 永不返回，
   槽位与去重键一起卡住。规矩因此是两条：`Fire` 判定「没到点」且本 CTS 已被取消时必须**补一发**
   （换新 CTS + `Hook()` + 按剩余量重排），`Disarm(long gen)` 只在「挂着的还是我这一代」时才动手；
   `Arm`/`Disarm`/`Fire` 用每实例一把锁串行，别指望「谁先谁后都能过」的凭据；**代号必须在锁内取**——
   锁外读 `_gen` 会拿到下一代的号，拿旧炮判死新的一发。
2. **`DeliveredByActor` 是语义判据，不是调试字段**。`Complete(result, error, fromActor)` 是唯一出口：
   Actor 交结果时 `fromActor: true`，超时/取消时 `false`。`AskAsync` 的 `catch` 只在 `!DeliveredByActor`
   时才翻译成 `ActorOutcomeUnknownException`——否则会把「恰好做完」错报成「结果未知」，去重表随之把一次成功的
   结果缓存成失败。
3. **`Release()` 只在 `DeliveredByActor` 时回池**，判据是「它已经离开邮箱」而不是「等待结束了」。
   `TryAbandon()` 成功那条还在邮箱里；超时/取消那条也还在；被 `Reject` 却输给 `Abort` 的那条同样没被执行过。
   回池会让旧队列项和新请求共用一个实例（主循环下次弹出时 `Message` 已被清空），交给 GC 是唯一安全的处理。
   顺带：回池前先把 `_owner` 摘到本地变量——入池之后它随时可能被别的线程 `Rent` 走，再置空抹掉的是别人的请求。
4. **`Clock` 的 CTS 只建一次**，之后用 `CancelAfter` 重排；放过炮的 Clock 由 `IsBroken` 判出来后换新。

5. **拒绝优先于「结果未知」**。`Reject` 先写下 `_rejection` 再 CAS 状态；`AskAsync` 的 `catch` 里 `WasRejected`
   必须判在 `DeliveredByActor` 之前。反过来写（第一版就是）会把一次确定没执行的消息报成「可能做过」，
   宿主于是把可以安全重试的失败钉进 2 分钟去重键。这个分支也绝不能再去 `Consume()` 一次结果：
   等待器的 `GetResult` 已经 `Release` 过它，再取一次就是把同一个实例往池里塞两次。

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
  没有 Task 就没有「没人读的故障任务」，但它只看直接字段与一层内联结构体，是必要条件不是完备证明）+
  运行时兜底（**探针返回之后**强制 GC 三轮，`TaskScheduler.UnobservedTaskException` 计数为 0；跑在探针内部时
  `ActorSystem` 还活着，这个网恒为 0，等于没测）+ `OnHandlerError` 恰好一次。同一文件的 `AskTimeoutSemantics` / `OutcomeUnknownIsNotReplayed` /
  `CommitFailureIsUnknown` / `SealedActorRejectsQueued` / `ShedReleasesDedupeKey` 锁住四态语义。
- `EveryAskHasItsOwnTimerAsync`（同文件）证明上一条最后那句：连续 200 轮「同一 Actor 排队 + 1~3ms 超时」，
  每轮都必须在 `APEX_WAIT_MS`（至少 15s）内以 `TimeoutException` 结束，**首次丢就停**。**先让它变红过**：把「补炮」
  退回旧语义 → `预期 0，实际 1`（宽限 15s，整轮 33s）；换回新语义 0 轮。宽限最初写的 `timeout+2000ms`
  不足以区分「丢计时器」和「线程池饿」，改口径后重做才站得住。
  **补炮不是只给跨代交错用的**：探针实测每次 `--ask-outcome-only` 进入 54 次，`late` 落在 `-0.7 ~ -0.3ms`——
  `CancelAfter` 只收整毫秒而 `DeadlineAfter` 保留亚毫秒，计时器会比截止时刻早零点几毫秒响，`Fire` 看到
  「没到点」就 return 的话这一代就再无计时器。把这条叫「迟到的炮」容易让人以为它只给池复用善后。
  **它钉不到 `Disarm` 的代号守卫**：清空时长里 200 轮各自是新实例新 `Clock`（超时路径不回池），
  只删守卫整套 1467 条仍全绿（实测）——那行守卫是防御性的，目前只有锁序推理（`_timerSync` 最内层、
  `RentAsk` 出锁后才 `Arm`、`ReturnAsk` 在 `Detach` 返回之后），没有测试证据。
  GC 网也自带阳性对照（先故意漏读一条失败的 `Task`，同一套扫描必须报到 `UnobservedTaskException`），
  不再靠 `WeakReference` 猜网活没活。
- `dotnet run --project samples/Server.Host --no-build` 连跑两次均 `PASS=1464 FAIL=0`（断言账本等值比对）；
  加了上面那条用例之后是 `PASS=1467 FAIL=0`，三条传输（tcp/ws/kcp）各一次一致，账本也已跟到 1467。
- 分配：`dotnet run --project samples/Bench.CardSlg -c Release --no-build -- --alloc-attr`（只有它认这个开关，
  `Server.Host` 会静默忽略未知参数、跑成整套自测），见
  `.mozi/reports/2026-12-08-perf-and-slim.md` 阶段 2 执行记录（空 Actor 往返 790.3B → 400.0B）。

第一版实现漏了第 1、2 条不变量，自测当场抓出 5 条 FAIL 与两次 `SIGABRT`（定时器线程上给已 `Reset` 的
`_core` 设异常）。这条记在这里是因为：`WaitAsync` 帮你做的事，一旦自己实现就全是语义，而不是性能。
