# Agent Note: 由会话独占对端 RPC 等待表

Status: implemented

## 问题

宿主全局等待表只用 RequestId 认领响应，另一个连接猜中编号便能完成或失败目标连接的等待；断开连接也无法立即释放属于它的挂起调用。

## 决策

每个 Session 独占一个 RpcManager。Session.CallAsync 是发起对端调用的入口，响应只提交到接收会话自己的等待表；连接拆除时关闭该表，之后不能注册新的等待。ServerHost 不再暴露无法绑定对端身份的全局 Rpc 属性，线格式保持不变。

## 曾考虑的替代方案

**在全局表键中加入 SessionId。** 这也能隔离连接，但要求每一条成功、错误、取消、断开路径都携带身份。等待的生命周期本来就等于连接，直接由 Session 拥有表可以避免某条路径漏传身份。

## 后果

公开 ServerHost.Rpc 属性移除；调用方通过 Session.CallAsync 发起调用。连接之间可以使用相同 RequestId，响应编号始终只有连接内语义。Session 完成时在途调用以 ObjectDisposedException 失败，不再等到原定超时。
