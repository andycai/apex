namespace Apex.Protocol;

/// <summary>
/// 错误码是契约的一部分：客户端按码分支，不去解析文本。
/// 文本只给人看，允许随时改写；码改了才是破坏兼容。
/// </summary>
public static class ErrorCodes
{
    public const int Ok = 0;

    /// <summary>帧或消息体无法解析、契约不匹配。</summary>
    public const int BadRequest = 400;

    /// <summary>未登录，或凭据无效。</summary>
    public const int Unauthorized = 401;

    /// <summary>已登录，但没有该资源的权限。</summary>
    public const int Forbidden = 403;

    /// <summary>消息号没有注册处理器。</summary>
    public const int NotFound = 404;

    /// <summary>
    /// 这个玩家不归本节点。客户端应断开并重连到响应里给出的 owner 节点。
    /// 与 <see cref="Unavailable"/> 分开：503 是「整个节点在停机」，客户端可以直接换一台；
    /// 而这个玩家的归属是确定的，换到非 owner 节点仍然会被拒。
    /// </summary>
    public const int WrongNode = 421;

    /// <summary>超过速率限制，客户端应该退避后重试。</summary>
    public const int RateLimited = 429;

    /// <summary>
    /// 客户端协议版本不受支持，或这条消息在它的版本里还不存在。
    /// 与 <see cref="BadRequest"/> 分开：400 是「这次请求本身不合法」，
    /// 426 是「你的客户端太旧/太新，重试永远没用」——客户端按码决定是弹更新还是重试。
    /// </summary>
    public const int UpgradeRequired = 426;

    /// <summary>服务端内部错误。细节只在服务端日志，响应里不带。</summary>
    public const int Internal = 500;

    /// <summary>服务正在停机，拒绝新请求（客户端应重连到其他节点）。</summary>
    public const int Unavailable = 503;
}
