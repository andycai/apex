# kcp2k（第三方，原样 vendored）

同 `next/packages/com.andycai.next/Runtime/Network/Kcp/` 的同名文件逐字节相同：
**两仓各持一份拷贝，只在本文件所记的提交处一起替换**。分开的理由是仓库边界 ——
`nexts` 不能引用 Unity 包，而给客户端单独发一个 NuGet 包只为共享 17 个源文件不划算；
代价是升级时必须两边一起改（`scripts/verify.sh` 里的协议比对管不到这一层，靠这段文字）。

| 项 | 值 |
| --- | --- |
| 上游 | `https://github.com/MirrorNetworking/kcp2k` |
| 提交 | `66efda6`（`VERSION.txt` 记 v1.41） |
| 许可 | MIT，见 `LICENSE.kcp2k.txt` |
| 与本仓代码的关系 | `../KcpServerTransport.cs` 只把 `KcpServer` 接到 `ITransport` 上，不改库 |
