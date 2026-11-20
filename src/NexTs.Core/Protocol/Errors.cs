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
