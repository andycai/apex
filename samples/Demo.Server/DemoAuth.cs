using NexTs.Security;

namespace NexTs.Demo;

/// <summary>
/// 演示用的签名器与权限名。放在业务层而不是宿主里：宿主和自测必须是同一个实例，
/// 否则自测签出的票在服务端验不过，而失败会表现为「登录偶发失败」——最难查的那种。
/// </summary>
public static class DemoAuth
{
    /// <summary>演示用的签名令牌。真实部署里密钥来自 KMS/环境变量，重启即换。</summary>
    public static readonly SignedToken Tokens = SignedToken.CreateRandom();

    /// <summary>管理侧权限名。声明在业务层，核心不认任何具体权限名。</summary>
    public const string AdminPermission = "admin";
}
