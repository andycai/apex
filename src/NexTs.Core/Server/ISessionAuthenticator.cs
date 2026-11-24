using NexTs.Sessions;

namespace NexTs.Server;

/// <summary>
/// 登录收尾的唯一入口：把连接认证成 uid —— 设置 <see cref="Session.UserId"/>、按配置顶号、登记进注册表。
///
/// 抽成一个接口而不是把 <see cref="ServerHost"/> 递给 handler，是因为 handler 需要的只是
/// 「把这条连接认证成谁」，不是「服务器上的一切」：拿到宿主就等于同时拿到了踢人、停服、
/// 改写注册表的能力，而登录处理器一样也用不到那些。
/// </summary>
public interface ISessionAuthenticator
{
    /// <summary>登录成功后调用。同一个 uid 是否允许两条连接由 <see cref="ServerOptions.KickDuplicateLogins"/> 决定。</summary>
    void CompleteLogin(Session session, long uid);
}
