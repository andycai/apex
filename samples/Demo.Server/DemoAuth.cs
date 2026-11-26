using Apex.Security;

namespace Apex.Demo;

/// <summary>
/// 演示用的签名器与权限名。放在业务层而不是宿主里：宿主和自测必须是同一个实例，
/// 否则自测签出的票在服务端验不过，而失败会表现为「登录偶发失败」——最难查的那种。
/// </summary>
public static class DemoAuth
{
    /// <summary>
    /// 签名令牌。部署时密钥来自环境变量 <c>APEX_TOKEN_KEY</c>（32 字节随机数的 base64），
    /// 没给才退回进程内随机——那种情况下滚动发布会把全部客户端登出，所以启动日志会明确标注。
    /// </summary>
    private static readonly Lazy<SignedToken> LazyTokens = new(CreateTokens);

    public static SignedToken Tokens => LazyTokens.Value;

    /// <summary>当前密钥来源：<c>env</c> 或 <c>random</c>。启动时打一行，排障时不用猜。</summary>
    public static string TokenKeySource { get; private set; } = "random";

    private static SignedToken CreateTokens()
    {
        var injected = SecretSource.Optional("APEX_TOKEN_KEY");
        if (injected is null) return SignedToken.CreateRandom();
        TokenKeySource = "env";
        return SignedToken.FromBase64(injected);
    }

    /// <summary>管理侧权限名。声明在业务层，核心不认任何具体权限名。</summary>
    public const string AdminPermission = "admin";
}
