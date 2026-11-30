# Agent Note: WebSocket 握手自己做，不再用 HttpListener

Status: implemented

## 问题

WebSocket 传输建在 `HttpListener` 上，前缀只能写监听地址，而 `HttpListener` 按 Host 头匹配前缀：客户端用域名连进来、或经过保留 Host 头的七层代理，一律 404（实测：绑 127.0.0.1 时 `Host: localhost` 就是 404）。改成通配前缀（`+`）又会绑到所有网卡，等于绕过配置的绑定地址。接入循环还逐个 await 握手，一个慢客户端能拖住后面所有人的接入。

## 决策

`TcpListener` 接入，自己完成 RFC 6455 升级握手，再交给 `WebSocket.CreateFromStream`：

- 绑定地址就是配置的那个；不看 Host 头。
- 握手并发执行，10 秒超时，在途握手上限 256（超了直接关）。
- 请求行与头逐项核对：GET + HTTP/1.1、路径（含/不含末尾斜杠，忽略查询串）、`Upgrade: websocket`、`Connection` 含 upgrade、版本 13、Key 是 16 字节的 base64。状态码：路径不对 404；版本不是 13 回 426 并带 `Sec-WebSocket-Version: 13`（RFC 6455 §4.2.2，客户端才知道该改成哪个版本）；请求头超过 16KB 回 431（静默关连接的话，客户端只看到「连上又断了」，运维看不到提示）；其余 400。握手完成前就跟着发数据，直接关。
- 接入循环的失败不能让停止失败：监听器已停而取消信号还没到时 `AcceptTcpClientAsync` 会抛 `InvalidOperationException`，按正常停机处理；`StopAsync` 吞掉接入循环的所有异常、改由 `AcceptError` 上报——宿主只在传输停成功后才置「输入已关」，这里一抛，每次停机重试都会再 await 同一个已失败的任务，永远走不到 Actor 的最终落库。
- 订阅方在 `OnConnected` 里拒收（抛异常）：连接从在线表摘掉并关闭，再把异常交给 `AcceptError`。
- 事件触发统一走 `TransportEvents.Raise`（TCP 与 WS 都在用）：逐个调订阅方、各自接住，失败计数并写一行 stderr。订阅方自己抛（样例宿主的 `AcceptError` 处理器是 `Console.WriteLine`，stdout 管道一关就抛 `IOException`）不能把接入循环或 `StopAsync` 带塌。
- 一次 Send 是一条 WebSocket 消息，`PreservesMessageBoundaries = true`：出站队列在这类连接上不合批（WebGL 客户端按一条消息一帧解）。

## 曾考虑的替代方案

- **HttpListener + 通配前缀**：解决了 Host 头，但绑到所有网卡，绕过了绑定地址与明文闸门的前提。
- **Kestrel / ASP.NET Core**：现成、支持 TLS，但把整个 Web 栈拉进零外部依赖的基底。
- **复用 TCP 传输的 TLS**：WS 工程需要引用 Tcp 工程（传输之间互不引用是既有约束）；生产里 TLS 在前置代理终止，暂不需要。

## 后果

- 自测 `[RWs]` 12 条（三种 Host 头都能升级、404/400/426/431 判定、订阅方拒收后的在线表摘除），`--ws-handshake-only` 可单跑；自测在 `--ws` 下与 tcp 条数一致。
- WS 这一层没有 TLS：非环回地址上仍需 `allowPlaintextPublicBind` 声明。
