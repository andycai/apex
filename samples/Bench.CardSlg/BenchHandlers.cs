using NexTs.Actors;
using NexTs.Routing;
using NexTs.Sessions;
using NexTs.Demo;
using NexTs.Demo.Proto;

namespace NexTs.Bench;

/// <summary>
/// 四条基准 handler：拉主城（读）→ 行军下达（写）→ 结算（写+落库）→ 邮件拉取（读）。
///
/// 不加 <c>[MessageHandler]</c>：生成器只在本工程编译期扫特性，
/// 而基准工程刻意不跑生成器（生成物只在 Demo.Server 产一次，避免同名类型二义）。
/// 所以这四条在 <c>Program</c> 里用 <c>Router.Register(...)</c> 显式注册——
/// 顺带证明「不靠生成器也能挂路由」这条路是通的。
/// </summary>
public sealed class CitySnapshotHandler : MessageHandlerBase<CitySnapshotReq, CitySnapshotRes>
{
    private readonly ActorSystem _actors;
    public CitySnapshotHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<CitySnapshotRes> HandleAsync(Session session, CitySnapshotReq req, CancellationToken ct)
    {
        long uid = req.Uid != 0 ? req.Uid : session.UserId;
        if (uid == 0) return new CitySnapshotRes { Code = 401 };
        var city = await _actors
            .AskAsync<BenchCityDto>(ActorId.Player(uid), new BenchCitySnapshot(), ct: ct)
            .ConfigureAwait(false);
        return new CitySnapshotRes
        {
            Code = 0,
            CityLevel = city.CityLevel,
            Power = city.Power,
            ItemCount = city.ItemCount,
            TroopCount = city.TroopCount,
        };
    }
}

public sealed class MarchOrderHandler : MessageHandlerBase<MarchOrderReq, MarchOrderRes>
{
    private readonly ActorSystem _actors;
    public MarchOrderHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<MarchOrderRes> HandleAsync(Session session, MarchOrderReq req, CancellationToken ct)
    {
        long uid = req.Uid != 0 ? req.Uid : session.UserId;
        if (uid == 0) return new MarchOrderRes { Code = 401 };

        // 行军是「重发就多一队兵」的典型操作：幂等键非法直接拒，别让它走进存储层
        if (!IsValidIdemKey(req.IdemKey)) return new MarchOrderRes { Code = 400 };

        var march = await _actors.AskAsync<BenchMarchDto>(
            ActorId.Player(uid),
            new BenchMarchOrder(req.TroopId, req.TargetX, req.TargetY, req.ArriveAt, req.TroopId),
            ct: ct).ConfigureAwait(false);
        return new MarchOrderRes { Code = 0, MarchId = march.MarchId, ArriveAt = march.ArriveAt };
    }

    private static bool IsValidIdemKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return true;
        if (key.Length > 64) return false;
        foreach (var c in key)
        {
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                     || c == '-' || c == '_' || c == ':' || c == '.';
            if (!ok) return false;
        }
        return key != "." && key != "..";
    }
}

public sealed class MarchSettleHandler : MessageHandlerBase<MarchSettleReq, MarchSettleRes>
{
    private readonly ActorSystem _actors;
    public MarchSettleHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<MarchSettleRes> HandleAsync(Session session, MarchSettleReq req, CancellationToken ct)
    {
        long uid = req.Uid != 0 ? req.Uid : session.UserId;
        if (uid == 0) return new MarchSettleRes { Code = 401 };
        var settle = await _actors.AskAsync<BenchSettleDto>(
            ActorId.Player(uid), new BenchMarchSettle(req.MarchId), ct: ct).ConfigureAwait(false);
        return new MarchSettleRes
        {
            Code = 0,
            LootItems = settle.LootItems,
            Coins = settle.Coins,
            MailId = settle.MailId,
        };
    }
}

public sealed class MailPullHandler : MessageHandlerBase<MailPullReq, MailPullRes>
{
    private readonly ActorSystem _actors;
    public MailPullHandler(ActorSystem actors) => _actors = actors;

    public override async ValueTask<MailPullRes> HandleAsync(Session session, MailPullReq req, CancellationToken ct)
    {
        long uid = req.Uid != 0 ? req.Uid : session.UserId;
        if (uid == 0) return new MailPullRes { Code = 401 };
        var mail = await _actors.AskAsync<BenchMailDto>(
            ActorId.Player(uid), new BenchMailPull(req.Page), ct: ct).ConfigureAwait(false);
        return new MailPullRes { Code = 0, MailCount = mail.MailCount, LastMailId = mail.LastMailId };
    }
}
