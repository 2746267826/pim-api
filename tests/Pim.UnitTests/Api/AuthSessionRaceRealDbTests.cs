using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// 会话撤销与「读后写」端点的**并发**交错：真实宿主 + 真实 PostgreSQL。
///
/// 背景（阶段一独立 review 指出的 Important）：<c>/auth/refresh</c> 先读有效令牌、再撤销旧的
/// 并插入新的；若在它的读与写之间，改密 / 管理员重置把该用户全部会话撤销并提交，
/// refresh 仍会插入一条**从未被撤销**的新令牌 —— 被踢的设备保留登录态，REQ-6 落空。
/// 登录同理：用旧口令校验通过后、插入会话之前若发生重置，这条新会话会逃过撤销。
///
/// 本文件用**确定性**手法复现，不靠"多跑几次碰运气"：
/// 另一条连接先取得该用户的事务级 advisory lock（这正是修复所引入的串行化点），
/// 在持锁期间提交撤销/改密，然后才释放锁。
///   - 修复前：两个端点不取锁，会抢在撤销提交之前读旧值 → 返回 200（逃逸）→ 用例红；
///   - 修复后：端点阻塞在锁上，释放后**重读** → 令牌已撤销 / 口令哈希已变 → 401 → 用例绿。
///
/// 引导注册的两条用例额外用 EF <see cref="DbCommandInterceptor"/> 观察端点是否**实际执行**
/// <c>pg_advisory_xact_lock(引导键)</c>：这一步先于数据库锁等待，避免在 CI 满载时把
/// “请求尚未调度到锁命令”误判成“实现没有加锁”。观察窗口只做死锁保护，不作为阻塞证据。
/// 无库环境（PIM_TEST_CONN 未设置或不可达）显式 Skip，不是静默通过。
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class AuthSessionRaceRealDbTests
{
    private const string Password = "password123";

    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        DbCommandInterceptor? interceptor = null)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DisableHangfire", "true").UseSetting("Database:Migrations:FailFast", "false");
            b.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            b.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                if (descriptor is not null) services.Remove(descriptor);
                services.AddDbContext<PimDbContext>(o =>
                {
                    o.UseNpgsql(connectionString);
                    if (interceptor is not null) o.AddInterceptors(interceptor);
                });
            });
        });

    /// <summary>
    /// 观察端点的引导锁命令：只有命令文本命中 <c>pg_advisory_xact_lock</c> 且参数等于期望键时
    /// 才发出信号。测试用它作为「请求已经进入真实锁路径」的可观测屏障，不依赖
    /// <c>pg_locks</c> 轮询窗口，也不依赖固定延迟。
    /// </summary>
    private sealed class AdvisoryLockAttemptObserver : DbCommandInterceptor
    {
        private readonly long _key;
        private TaskCompletionSource<long> _attempted = NewSignal();

        public AdvisoryLockAttemptObserver(long key) => _key = key;

        public Task<long> Attempted => Volatile.Read(ref _attempted).Task;

        /// <summary>丢弃宿主启动期间的命令观察结果，只观察测试真正要断言的请求。</summary>
        public void Arm() => Interlocked.Exchange(ref _attempted, NewSignal());

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Observe(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return new(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Observe(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return new(result);
        }

        private void Observe(DbCommand command)
        {
            if (!command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase))
                return;

            foreach (DbParameter parameter in command.Parameters)
            {
                if (parameter.Value is not null &&
                    parameter.Value != DBNull.Value &&
                    Convert.ToInt64(parameter.Value, System.Globalization.CultureInfo.InvariantCulture) == _key)
                {
                    Volatile.Read(ref _attempted).TrySetResult(_key);
                    return;
                }
            }
        }

        private static TaskCompletionSource<long> NewSignal()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>隔离夹具落用户，再走真实登录拿会话（Q01 后不再有公开注册）。</summary>
    private static async Task<(Guid UserId, string RefreshToken)> CreateUserAndLoginAsync(
        WebApplicationFactory<Program> factory, string username, string role = "user")
    {
        var userId = await AuthRegistrationTestHost.SeedUserAsync(factory, username, role);
        var session = await AuthRegistrationTestHost.LoginOkAsync(factory, username);
        Assert.Equal(userId, session.UserId);
        return (session.UserId, session.RefreshToken);
    }

    private static async Task<string> LoginAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { username, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").GetProperty("refreshToken").GetString()!;
    }

    /// <summary>在给定连接上开事务并取指定 advisory lock（与产品代码同一个键）。</summary>
    private static async Task<NpgsqlTransaction> LockKeyAsync(NpgsqlConnection connection, long key)
    {
        var tx = connection.BeginTransaction();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, tx);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync();
        return tx;
    }

    /// <summary>
    /// 等到「确实有请求阻塞在 advisory lock 上」再继续。
    ///
    /// 固定 <c>Task.Delay</c> 是假绿来源：请求可能还没进临界区，此时即使锁协议被移除、
    /// 端点根本没参与串行化，用例也会因为"撤销提交得晚"而偶然通过。
    /// 这里改用 <c>pg_locks</c> 里「未授予的 advisory 锁」作为**可观察**信号；
    /// 等不到就说明端点没有阻塞 → 由调用方断言失败。
    /// </summary>
    private static async Task<bool> WaitForBlockedOnKeyAsync(
        string connectionString, long key, TimeSpan timeout)
    {
        /*
         * 必须**精确**匹配这把锁，不能只数"实例上有任意 advisory 等待者"：
         * pg_locks 是整个实例级的，而本机同时有其它会话在同一实例上跑测试，
         * 别人的等待者会把我们提前放行（review 指出）。
         * bigint advisory lock 在 pg_locks 里是 classid=高 32 位、objid=低 32 位、objsubid=1，
         * 再加上 database = 当前库，即可唯一锁定"本库、本用户、正在等待"这一个事实。
         */
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = false
                  AND objsubid = 1
                  AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                  AND classid::bigint = @high
                  AND objid::bigint = @low
                """, connection);
            // pg_locks 的 classid/objid 是 oid（**无符号** 32 位）：必须按无符号拆，
            // 否则 key 为负时 classid 会算成负数而永远匹配不上（已实测 pg_locks 的取值）。
            var unsigned = (ulong)key;
            command.Parameters.AddWithValue("high", (long)(unsigned >> 32));
            command.Parameters.AddWithValue("low", (long)(unsigned & 0xFFFFFFFFUL));
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) > 0) return true;
            await Task.Delay(50);
        }
        return false;
    }

    private static async Task<int> CountLiveSessionsAsync(string connectionString, Guid userId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND revoked_at IS NULL", connection);
        command.Parameters.AddWithValue("u", userId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountUsersAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM users", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountAdminsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM users WHERE role = 'admin'", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountConsumedBootstrapTokensAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM first_admin_bootstrap_tokens WHERE consumed_at IS NOT NULL", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    /// <summary>在不阻塞的前提下确认 blocker 仍持有引导锁。</summary>
    private static async Task<bool> TryAcquireBootstrapLockAsync(string connectionString, long key)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(@key)", connection, tx);
        command.Parameters.AddWithValue("key", key);
        var acquired = (bool)(await command.ExecuteScalarAsync())!;
        await tx.RollbackAsync();
        return acquired;
    }

    /// <summary>
    /// 先打一发必然 400 的初始化请求，把路由、JSON 绑定、EF 查询等首次请求开销挡在
    /// 锁观察窗口之外。载荷只在参数校验阶段失败，不写库，也不改变空库引导语义。
    /// </summary>
    private static async Task WarmUpInitializeRouteAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = "warmup",
            username = "warmup",
            password = "short"
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>用原始 SQL 模拟「另一个请求刚刚完成了引导并提交」。</summary>
    private static async Task InsertUserAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, string username, string role)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO users (id, username, email, password_hash, display_name, role, is_active, created_at, updated_at)
            VALUES (@id, @u, @e, @h, @u, @r, true, now(), now())
            """, connection, tx);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("u", username);
        command.Parameters.AddWithValue("e", $"{username}@example.com");
        command.Parameters.AddWithValue("h", PasswordHasher.Hash("first-admin-pass-1"));
        command.Parameters.AddWithValue("r", role);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// 空库初始化的并发交错：另一个请求先完成建号并提交，等锁的初始化必须按
    /// 「库已非空 → 404」关闭，绝不能建第二个号。用引导锁做确定性交错。
    /// </summary>
    [SkippableFact]
    public async Task Bootstrap_SecondConcurrentInitialization_MustBeRefused()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var temp = await TempMigrationDatabase.CreateAsync("auth-race-boot-closed");
        await temp.MigrateAsync();
        var lockObserver = new AdvisoryLockAttemptObserver(AdvisoryLock.BootstrapRegistrationKey);
        using var factory = CreateFactory(temp.ConnectionString, interceptor: lockObserver);
        var anon = factory.CreateClient();
        var token = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);
        await WarmUpInitializeRouteAsync(anon);

        await using var blocker = new NpgsqlConnection(temp.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await LockKeyAsync(blocker, AdvisoryLock.BootstrapRegistrationKey);

        lockObserver.Arm();
        var initializeTask = anon.PostAsJsonAsync("/api/setup/initialize", new
        {
            token,
            username = "latecomer",
            password = Password
        });

        await AwaitBootstrapLockAttemptAsync(temp.ConnectionString, lockObserver, initializeTask);

        // 另一个请求刚刚完成引导并提交
        await InsertUserAsync(blocker, tx, "first-admin", "admin");
        await tx.CommitAsync();

        var response = await initializeTask;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, await CountUsersAsync(temp.ConnectionString));
    }

    /// <summary>
    /// 共享同库的两个进程实例：后启动的实例轮换 token 后，旧 token 必须立即失效；
    /// 新 token 可跨实例完成初始化（token 状态在数据库，不在进程内）。
    /// </summary>
    [SkippableFact]
    public async Task Bootstrap_RestartRotatesToken_AndSharedDatabaseRejectsOldToken()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var temp = await TempMigrationDatabase.CreateAsync("auth-race-boot-restart");
        await temp.MigrateAsync();
        using var factoryA = CreateFactory(temp.ConnectionString);
        var oldToken = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factoryA);

        // 第二个进程启动：空库仍为空 → 启动流程轮换 token；旧 token 不能再被使用。
        using var factoryB = CreateFactory(temp.ConnectionString);
        var newToken = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factoryB);
        Assert.NotEqual(oldToken, newToken);

        var stale = await factoryA.CreateClient().PostAsJsonAsync("/api/setup/initialize", new
        {
            token = oldToken,
            username = "stale-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(0, await CountUsersAsync(temp.ConnectionString));

        var created = await factoryB.CreateClient().PostAsJsonAsync("/api/setup/initialize", new
        {
            token = newToken,
            username = "first-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(1, await CountUsersAsync(temp.ConnectionString));

        // 另一个进程立刻看到关闭状态；复用新 token 也只能得到 404。
        var status = await factoryA.CreateClient().GetStringAsync("/api/setup/status");
        Assert.Contains("\"needsSetup\":false", status, StringComparison.Ordinal);
        var replay = await factoryB.CreateClient().PostAsJsonAsync("/api/setup/initialize", new
        {
            token = newToken,
            username = "second-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
        Assert.Equal(1, await CountUsersAsync(temp.ConnectionString));
    }

    /// <summary>真实 PostgreSQL 上并发初始化：同一 token 只能建出一个管理员。</summary>
    [SkippableFact]
    public async Task Bootstrap_ConcurrentInitialization_CreatesExactlyOneAdmin()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var temp = await TempMigrationDatabase.CreateAsync("auth-race-boot-concurrent");
        await temp.MigrateAsync();
        using var factoryA = CreateFactory(temp.ConnectionString);
        using var factoryB = CreateFactory(temp.ConnectionString);
        // 两个宿主都先完成启动（启动时各会轮换一次 token），再统一取最终 token；
        // 否则 factoryB 在并发请求里首次 CreateClient 时才启动，会把刚取的 token 换掉。
        using var warmA = factoryA.CreateClient();
        using var warmB = factoryB.CreateClient();
        var token = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factoryA);

        var requests = Enumerable.Range(0, 8).Select(async index =>
        {
            var client = (index % 2 == 0 ? factoryA : factoryB).CreateClient();
            var response = await client.PostAsJsonAsync("/api/setup/initialize", new
            {
                token,
                username = $"concurrent-admin-{index}",
                password = Password
            });
            return response.StatusCode;
        });
        var statuses = await Task.WhenAll(requests);

        Assert.Equal(1, statuses.Count(status => status == HttpStatusCode.Created));
        Assert.All(statuses.Where(status => status != HttpStatusCode.Created),
            status => Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest,
                $"unexpected status {status}"));
        Assert.Equal(1, await CountUsersAsync(temp.ConnectionString));
        Assert.Equal(1, await CountAdminsAsync(temp.ConnectionString));
        Assert.Equal(1, await CountConsumedBootstrapTokensAsync(temp.ConnectionString));
    }

    /// <summary>
    /// 等到注册端点**实际执行**引导锁命令；此时 blocker 仍持有同一把锁，因此该命令必然等待。
    /// 超时只作为死锁保护，不作为“已阻塞”的证据。
    /// </summary>
    private static async Task AwaitBootstrapLockAttemptAsync(
        string connectionString,
        AdvisoryLockAttemptObserver observer,
        Task<HttpResponseMessage> registerTask)
    {
        var first = await Task.WhenAny(observer.Attempted, registerTask)
            .WaitAsync(TimeSpan.FromSeconds(15));
        if (first == registerTask)
        {
            var response = await registerTask;
            Assert.Fail(
                $"初始化请求在进入引导锁前已完成：HTTP {(int)response.StatusCode} " +
                await response.Content.ReadAsStringAsync());
        }

        var attemptedKey = await observer.Attempted;
        Assert.Equal(AdvisoryLock.BootstrapRegistrationKey, attemptedKey);
        Assert.False(
            await TryAcquireBootstrapLockAsync(connectionString, AdvisoryLock.BootstrapRegistrationKey),
            "端点已执行引导锁命令，但 blocker 并未持有该锁");
        Assert.False(
            registerTask.IsCompleted,
            "初始化请求在引导锁仍被占用时已经完成：端点没有等待引导锁");
    }

    [SkippableFact]
    public async Task Refresh_RacingWithSessionRevocation_MustNotEscape()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var temp = await TempMigrationDatabase.CreateAsync("auth-race-refresh");
        using var factory = CreateFactory(temp.ConnectionString);
        var anon = factory.CreateClient();

        var user = await CreateUserAndLoginAsync(factory, "race-refresh");
        var deviceB = await LoginAsync(anon, "race-refresh");
        Assert.Equal(2, await CountLiveSessionsAsync(temp.ConnectionString, user.UserId));

        // 另一条连接先取该用户的会话锁，并在**未提交**的状态下撤销全部会话
        await using var blocker = new NpgsqlConnection(temp.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await LockKeyAsync(blocker, UserSessionLock.KeyFor(user.UserId));

        var refreshTask = anon.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = deviceB });
        // 必须等到它**真的**阻塞在锁上，否则这条用例证明不了串行化（见辅助方法注释）
        Assert.True(
            await WaitForBlockedOnKeyAsync(temp.ConnectionString, UserSessionLock.KeyFor(user.UserId), TimeSpan.FromSeconds(15)),
            "refresh 没有阻塞在该用户的 advisory lock 上：端点未参与会话串行化");

        await using (var revoke = new NpgsqlCommand(
            "UPDATE refresh_tokens SET revoked_at = now() WHERE user_id = @u AND revoked_at IS NULL", blocker, tx))
        {
            revoke.Parameters.AddWithValue("u", user.UserId);
            await revoke.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync(); // 释放 advisory lock

        var response = await refreshTask;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, await CountLiveSessionsAsync(temp.ConnectionString, user.UserId));
    }

    [SkippableFact]
    public async Task Login_VerifiedWithOldPasswordWhilePasswordChanges_MustNotIssueSession()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var temp = await TempMigrationDatabase.CreateAsync("auth-race-login");
        using var factory = CreateFactory(temp.ConnectionString);
        var anon = factory.CreateClient();

        var user = await CreateUserAndLoginAsync(factory, "race-login");
        Assert.Equal(1, await CountLiveSessionsAsync(temp.ConnectionString, user.UserId));

        await using var blocker = new NpgsqlConnection(temp.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await LockKeyAsync(blocker, UserSessionLock.KeyFor(user.UserId));

        var loginTask = anon.PostAsJsonAsync("/api/v1/auth/login", new { username = "race-login", password = Password });
        Assert.True(
            await WaitForBlockedOnKeyAsync(temp.ConnectionString, UserSessionLock.KeyFor(user.UserId), TimeSpan.FromSeconds(15)),
            "login 没有阻塞在该用户的 advisory lock 上：端点未参与会话串行化");

        // 模拟"改密/重置"：把口令哈希换掉，然后提交（释放锁）
        await using (var change = new NpgsqlCommand(
            "UPDATE users SET password_hash = @h WHERE id = @u", blocker, tx))
        {
            change.Parameters.AddWithValue("h", PasswordHasher.Hash("another-password-1"));
            change.Parameters.AddWithValue("u", user.UserId);
            await change.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();

        var response = await loginTask;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // 原来那条会话仍在（本用例只改口令哈希，未撤销会话），但**不能**多出一条新会话
        Assert.Equal(1, await CountLiveSessionsAsync(temp.ConnectionString, user.UserId));
    }
}
