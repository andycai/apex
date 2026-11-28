using System.Globalization;
using MySqlConnector;

namespace Apex.Persistence.MySql;

/// <summary>
/// MySQL 的 <c>GET_LOCK</c> 包一层。
///
/// <para>
/// 为什么用它而不是"读一行再写一行"的自旋：前者在连接断开时自动释放，后者会在
/// <c>kill -9</c> 之后留下一个永久锁。<c>GET_LOCK</c> 的锁是**连接级**的，所以加锁与解锁
/// 必须走同一条连接——这是本类持有专用连接的全部原因。
/// </para>
/// <para>
/// 锁名取「账本表名」：两个实现（独立账本表 / 状态表上的账本行）在同一个库上互斥，
/// 而不同库之间天然不打架（<c>GET_LOCK</c> 的作用域是实例级，所以名字必须**在库内唯一**，
/// 带上表名就够了——同一个实例上两个库各有一张 <c>apex_state_playerstate</c> 时表名相同，
/// 那时它们会互斥，代价只是迁移偶尔多等一会儿，不是正确性问题）。
/// </para>
/// </summary>
internal sealed class MySqlAdvisoryLock(string connectionString, string name) : IAsyncDisposable
{
    private readonly string _lockName = name.Length <= 64 ? name : name[..64];
    private MySqlConnection? _lockConnection;
    private bool _lockHeld;

    public async Task<bool> TryAcquireAsync(TimeSpan ttl, CancellationToken ct)
    {
        var conn = new MySqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            // GET_LOCK 的第二个参数是"等多少秒"，ttl 在这里就是最长等待时间。
            await using var cmd = new MySqlCommand("SELECT GET_LOCK(@name, @wait)", conn);
            cmd.Parameters.AddWithValue("@name", _lockName);
            cmd.Parameters.AddWithValue("@wait", Math.Max(1, (int)ttl.TotalSeconds));
            object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            bool got = result is not null && Convert.ToInt32(result, CultureInfo.InvariantCulture) == 1;
            if (!got)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                return false;
            }

            _lockConnection = conn;
            _lockHeld = true;
            return true;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>无论如何都执行：锁要么释放，要么随连接的销毁一并释放。</summary>
    public async Task ReleaseAsync(CancellationToken ct)
    {
        if (!_lockHeld || _lockConnection is null)
            return;
        try
        {
            await using var cmd = new MySqlCommand("SELECT RELEASE_LOCK(@name)", _lockConnection);
            cmd.Parameters.AddWithValue("@name", _lockName);
            await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 释放失败不该盖住迁移本身的失败：连接的销毁会一并释放连接级锁。
        }
        finally
        {
            _lockHeld = false;
            var conn = _lockConnection;
            _lockConnection = null;
            if (conn is not null) await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
}
