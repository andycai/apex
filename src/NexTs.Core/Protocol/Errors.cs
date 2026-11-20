using System;

namespace NexTs.Protocol;

/// <summary>未登录或凭据无效。框架据此回 401，不把原因细节发给对端。</summary>
public sealed class UnauthenticatedException : Exception
{
    public UnauthenticatedException(string message) : base(message) { }
}

/// <summary>超过速率限制。客户端应退避后重试（错误码 429）。</summary>
public sealed class RateLimitedException : Exception
{
    public RateLimitedException(string message) : base(message) { }
}

/// <summary>
/// 持久化发现版本冲突：别人已经写过这条状态。
/// 绝不能覆盖——覆盖就是「两个进程各自以为自己在写同一个玩家」的静默丢数据。
/// </summary>
public sealed class StateConflictException : Exception
{
    public string StateId { get; }
    public long ExpectedVersion { get; }
    public long ActualVersion { get; }

    public StateConflictException(string stateId, long expectedVersion, long actualVersion)
        : base($"状态 {stateId} 版本冲突：期望 {expectedVersion}，实际 {actualVersion}")
    {
        StateId = stateId;
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }
}
