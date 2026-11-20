using System;
using System.Buffers;
using Google.Protobuf;
using NexTs.Protocol;

namespace NexTs.Protobuf;

/// <summary>
/// protobuf 只负责 Payload 的「对象 <-> 字节」；信封、路由、RPC 全在 Core 里，
/// 所以生成出来的 .proto 类不需要实现任何框架接口，也无需 partial 补丁。
/// </summary>
public static class ProtobufSerializerExtensions
{
    public static SerializerRegistry RegisterProto<T>(
        this SerializerRegistry registry,
        int msgId,
        Google.Protobuf.MessageParser<T> parser,
        string moduleId = "aot")
        where T : class, Google.Protobuf.IMessage<T>, new()
    {
        registry.Register<T>(
            msgId,
            write: msg => msg.ToByteArray(),
            read: payload => parser.ParseFrom(new ReadOnlySequence<byte>(payload)),
            moduleId: moduleId);
        return registry;
    }
}
