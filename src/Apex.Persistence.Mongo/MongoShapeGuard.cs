using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Bson.Serialization.Serializers;

namespace Apex.Persistence.Mongo;

/// <summary>
/// 状态类型能不能存进 MongoDB 的静态判定：沿 BSON 类映射走一遍，找出「以文档形式存、键却不是字符串」的字典。
///
/// <para>
/// 为什么不能靠「序列化一份样本」：空字典永远序列化得过去，非字符串键只在**字典里有东西**时才抛
/// （<c>When using DictionaryRepresentation.Document key values must serialize as strings</c>）。
/// 新建的状态恰好都是空字典，所以样本检查对它点名要防的那种错是盲的——
/// next 的 <c>PlayerState.Settings</c>（<c>Dictionary&lt;int, string&gt;</c>）就是这样漏过去的：
/// 内存仓储走 JSON 能存，换 Mongo 后玩家改过一次设置，此后他的每次落库都失败。
/// 看类型而不看数据，才和「字典里有没有东西」无关。
/// </para>
/// <para>
/// 公开出来是给业务仓的自测用：没有 mongod 的机器上也能断言「我的状态类型存得进 Mongo」。
/// </para>
/// </summary>
public static class MongoShapeGuard
{
    /// <summary>
    /// 找出 <paramref name="type"/> 里所有存不进 MongoDB 的成员路径；空列表表示形状合法。
    /// </summary>
    public static IReadOnlyList<string> FindProblems(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var problems = new List<string>();
        Walk(BsonSerializer.LookupSerializer(type), type.Name, problems, new HashSet<Type>());
        return problems;
    }

    /// <summary>形状不合法就抛 <see cref="InvalidOperationException"/>，消息里带成员路径与改法。</summary>
    public static void Verify(Type type, string? what = null)
    {
        var problems = FindProblems(type);
        if (problems.Count == 0) return;
        throw new InvalidOperationException(
            $"{what ?? type.Name} 存不进 MongoDB：{string.Join("；", problems)}。" +
            "BSON 文档的键必须是字符串——把字典键改成 string，或给该成员配置 DictionaryRepresentation.ArrayOfDocuments。");
    }

    private static void Walk(IBsonSerializer serializer, string path, List<string> problems, HashSet<Type> visited)
    {
        switch (serializer)
        {
            // 非泛型 IList/IEnumerable 这类接口成员，驱动包的是「隐含实现」序列化器。它同时实现了
            // IBsonDictionarySerializer，但实现类型不是字典时读 DictionaryRepresentation 会抛
            // NotSupportedException——先命中字典分支，守卫就在业务仓启动时自己炸掉。
            // 拆到真正要写的那个实现类型上再判形状。
            case IImpliedImplementationInterfaceSerializer implied:
                Walk(implied.ImplementationSerializer, path, problems, visited);
                return;

            case IBsonDictionarySerializer dictionary:
                if (dictionary.DictionaryRepresentation == DictionaryRepresentation.Document
                    && !SerializesAsString(dictionary.KeySerializer))
                {
                    problems.Add($"{path} 是键类型为 {dictionary.KeySerializer.ValueType.Name} 的字典");
                }
                Walk(dictionary.ValueSerializer, path + "[]", problems, visited);
                return;

            case IBsonArraySerializer array when array.TryGetItemSerializationInfo(out var item):
                Walk(item.Serializer, path + "[]", problems, visited);
                return;

            case IChildSerializerConfigurable wrapper:
                // Nullable<T> 之类的包装：真正决定形状的是里面那一层。
                Walk(wrapper.ChildSerializer, path, problems, visited);
                return;
        }

        var valueType = serializer.ValueType;
        if (!IsClassMapped(serializer) || !visited.Add(valueType)) return;
        foreach (var member in BsonClassMap.LookupClassMap(valueType).AllMemberMaps)
            Walk(member.GetSerializer(), path + "." + member.ElementName, problems, visited);
    }

    private static bool IsClassMapped(IBsonSerializer serializer)
    {
        var type = serializer.GetType();
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(BsonClassMapSerializer<>);
    }

    private static bool SerializesAsString(IBsonSerializer key)
        => key.ValueType == typeof(string)
           || key is IRepresentationConfigurable { Representation: BsonType.String };
}
