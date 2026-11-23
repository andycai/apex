# kcp2k（第三方，vendored）

同 `next/packages/com.andycai.next/Runtime/Network/Kcp/` 的同名文件**逐字节相同**，
由 `next/tools/ci/check_kcp_vendor.py`（并进 `next/tools/ci/redline.py` ⑮）守着：
改一侧不改另一侧会红，并指出哪一侧是新的。分开的理由是仓库边界 —— `nexts` 不能引用 Unity 包，
而给客户端单独发一个 NuGet 包只为共享 17 个源文件不划算。

| 项 | 值 |
| --- | --- |
| 上游 | `https://github.com/MirrorNetworking/kcp2k` |
| 提交 | `66efda6`（`VERSION.kcp2k.txt` 记 v1.41） |
| 许可 | MIT，见 `LICENSE.kcp2k.txt` |
| 与本仓代码的关系 | `../KcpServerTransport.cs` 只把 `KcpServer` 接到 `ITransport` 上 |

## 相对上游的改动（两份拷贝同步持有）

只此两处，都在 `KcpServer.cs`，都带 `// NexTs:` 注释；升级时先上游整目录替换，再贴回这两处：

1. `Start(IPEndPoint)` 重载：绑定指定端点而不是 `IPAddress.Any`（`port: 0` 时拿不到真实端口，
   `KcpServerTransport.BoundPort` 与联调装置都依赖它）。
2. 每次 `TickIncoming` 最多 256 个数据报、最多新建 16 条连接：未认证对端只是一串 UDP 包，
   不设上限时一次洪泛就能在一帧里分配任意多条 `KcpServerConnection`。
