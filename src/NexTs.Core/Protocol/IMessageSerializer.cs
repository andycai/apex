using System;
using System.Collections.Generic;
using System.Linq;

namespace NexTs.Protocol;

/// <summary>
/// 框架只认「MsgId + object」，不依赖任何序列化库。
/// protobuf / MessagePack / JSON 各写一个适配器即可整体替换。
/// </summary>
public interface IMessageSerializer
{
    byte[] Serialize(int msgId, object message);
    object Deserialize(int msgId, ReadOnlyMemory<byte> payload);
}

public sealed class SerializerRegistry : IMessageSerializer
{
    private sealed class Entry
    {
        public required Func<object, byte[]> Write { get; init; }
        public required Func<ReadOnlyMemory<byte>, object> Read { get; init; }
        public required Type MessageType { get; init; }
        public required string ModuleId { get; init; }
    }

    private readonly Dictionary<int, Entry> _byMsgId = new();
    private readonly object _gate = new();

    /// <summary>注册一个消息的编解码器。moduleId 用于热更时反注册。</summary>
    public SerializerRegistry Register<T>(
        int msgId,
        Func<T, byte[]> write,
        Func<ReadOnlyMemory<byte>, T> read,
        string moduleId = "aot")
    {
        lock (_gate)
        {
            _byMsgId[msgId] = new Entry
            {
                Write = o => write((T)o),
                Read = p => (object)read(p)!,
                MessageType = typeof(T),
                ModuleId = moduleId,
            };
        }
        return this;
    }

    public void UnregisterModule(string moduleId)
    {
        lock (_gate)
        {
            var keys = _byMsgId.Where(kv => kv.Value.ModuleId == moduleId).Select(kv => kv.Key).ToList();
            foreach (var key in keys) _byMsgId.Remove(key);
        }
    }

    public byte[] Serialize(int msgId, object message)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_byMsgId.TryGetValue(msgId, out var found)) throw new UnknownMessageException(msgId);
            entry = found;
        }
        if (!entry.MessageType.IsInstanceOfType(message))
            throw new InvalidOperationException($"MsgId {msgId} 期望 {entry.MessageType.Name}，实际 {message.GetType().Name}");
        return entry.Write(message);
    }

    public object Deserialize(int msgId, ReadOnlyMemory<byte> payload)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_byMsgId.TryGetValue(msgId, out var found)) throw new UnknownMessageException(msgId);
            entry = found;
        }
        return entry.Read(payload);
    }
}

public sealed class UnknownMessageException : Exception
{
    public int MsgId { get; }
    public UnknownMessageException(int msgId) : base($"未注册的 MsgId: {msgId}") => MsgId = msgId;
}
