# Agent Note: 从属性语法读 MsgId 常量名，而不是要求字面量编号

Status: implemented

## 问题

`[MessageHandler(MsgIds.C2G_LoginRequest)]` 里的 `MsgIds` 由同一个增量生成器产出。生成期读 `AttributeData.ConstructorArguments[0].Value` 得到的是 `ErrorType` 而非常量值，MsgId 恒为 0，所有 handler 都会撞 `NXT006`（MsgId 不在契约里）。可选的出路有三条，需要定一条：

- 让 handler 属性写字面量编号：`[MessageHandler(0x1001)]`；
- 拆成两趟生成（先生成 `MsgIds`，再在第二个生成器里读常量）；
- 保持 `MsgIds.X` 写法，生成器退回语法树读常量名，再用契约表还原编号。

## 决策

保留 `MsgIds.X`，生成器在 `AttributeData` 拿不到常量值时退回语法树：见 `src/NexTs.SourceGenerator/NexTsGenerator.cs:70-75`，`info.MsgNameHint = LastName(args.Arguments[0].Expression)`，`LastName` 拆 `MemberAccessExpression` / `IdentifierName` / `nameof(...)` 三种形状，取最后一段标识符。`src/NexTs.SourceGenerator/CodeEmitter.cs` 的 `ResolveMsgId` 用 `MsgNameHint` 查 `ContractSpec.ByName` 还原编号，`NXT006` 因此报常量名而不是 `0x0000`。

契约校验的边界由此固定：handler 属性里的 MsgId 表达式必须能折成「最后一段标识符 == msg_ids.json 里的消息名」。新增写法（如先赋给局部常量再传）会退回到 `NXT006`，这是有意的——它逼着编号只出现在契约文件里。

## 曾考虑的替代方案

**为什么不在 handler 上写字面量编号？** 那会把同一份编号抄进 `.proto`、`msg_ids.json` 和每个 handler 三处，改号时要靠人肉找齐；而 `[MessageHandler(MsgIds.C2G_LoginRequest)]` 让 handler 只依赖符号，编号仍由契约文件独占。可读性上，`MsgIds.C2G_LoginRequest` 也比 `0x1001` 更能说明路由意图。

**为什么不拆两趟生成？** 需要保证两次生成的输入/输出顺序在增量编译下稳定，且第二趟要重新绑定第一趟的产物；一旦用户改动触发部分重生成，顺序保证就会脆。语法名回退是单趟内的局部处理，代价是一个 6 行的 `LastName`，且不引入跨生成器的顺序耦合。

## 后果

收益：handler 侧零编号重复，改号只动 `proto/msg_ids.json`；错误信息可读（报 `TypoReq` 而不是 `0x0000`），改名拼错能立刻定位。

代价：生成器里多了一条「属性实参必须是可折叠的常量名」的隐式约定，只写在 `NexTsGenerator.cs:70-75` 的注释与 `NXT006` 的文案里，没有编译期护栏去阻止未来把该表达式复杂化；`LastName` 对 `nameof` 之外的一层包装（如强制转换）会取错标识符，此时靠 `NXT006` 的报错兜底。
