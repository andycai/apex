using System.Text.Json.Serialization;

namespace NexTs.Demo;

/// <summary>
/// 样例里所有会被 JSON 序列化的类型的 source-gen 元数据。
///
/// <para>
/// Native AOT 下反射式序列化不可用，凡是走 JSON 的地方（内存仓储的状态快照、热更模块的信封）
/// 都必须从这里取元数据。加一个新的会被 JSON 序列化的类型就要在这里登记一行——
/// 漏登记的信号是「JIT 下全绿、AOT 下每次落库都抛 Reflection-based serialization has been disabled」，
/// 所以 <c>./scripts/verify.sh</c> 会跑一次 AOT 发布件（见 <c>scripts/aot.sh</c>）。
/// </para>
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(PlayerState))]
[JsonSerializable(typeof(AppliedOp))]
[JsonSerializable(typeof(HotPing))]
[JsonSerializable(typeof(HotPong))]
internal partial class DemoJson : JsonSerializerContext
{
}
