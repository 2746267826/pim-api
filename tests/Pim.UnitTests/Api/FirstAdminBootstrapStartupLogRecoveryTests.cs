using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// Q01 / WO-Q01-AUTH-SCOPE：空库首次管理员 bootstrap token 写入私有启动日志时，
/// 一次可恢复 I/O 失败不能把同一进程的初始化路径永久留在「没有可用 token」状态。
///
/// <para>
/// 本文件只覆盖「启动日志瞬时写失败后的同进程恢复」；永久磁盘满、权限故障、
/// 非 Linux 文件语义与正式部署仍为 NOT-VERIFIED。
/// </para>
/// </summary>
public sealed class FirstAdminBootstrapStartupLogRecoveryTests
{
    [Fact]
    public async Task TokenStore_TransientStartupLogFailure_RetriesSamePersistedToken()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("bootstrap-startup-recovery-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new PimDbContext(options);
        var startupLog = new FlakyStartupLog(failuresBeforeSuccess: 1);
        var store = new FirstAdminBootstrapTokenStore(db, startupLog);

        var token = await store.RotateIfDatabaseEmptyAsync(CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(2, startupLog.AttemptedTokens.Count);
        AssertTokensMatch(token!, startupLog.AttemptedTokens);
        Assert.NotNull(startupLog.WrittenToken);
        AssertTokensMatch(token!, [startupLog.WrittenToken!]);
        var row = await db.FirstAdminBootstrapTokens.SingleAsync();
        Assert.True(FirstAdminBootstrapTokens.Matches(row.TokenHash, token!));
    }

    [Fact]
    public async Task TokenStore_PersistentStartupLogFailure_StopsAtRetryLimitAndThrows()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("bootstrap-startup-exhausted-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new PimDbContext(options);
        var startupLog = new FlakyStartupLog(failuresBeforeSuccess: int.MaxValue);
        var store = new FirstAdminBootstrapTokenStore(db, startupLog);

        var error = await Assert.ThrowsAsync<IOException>(
            () => store.RotateIfDatabaseEmptyAsync(CancellationToken.None));

        Assert.Equal("fault injection: transient startup log write failure", error.Message);
        Assert.Equal(
            FirstAdminBootstrapTokenStore.StartupLogWriteMaxAttempts,
            startupLog.AttemptedTokens.Count);
        AssertTokensMatch(startupLog.AttemptedTokens[0], startupLog.AttemptedTokens);
        Assert.Null(startupLog.WrittenToken);
    }

    [Fact]
    public async Task TokenStore_StartupLogFailure_ObservesCancellationBeforeRetry()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("bootstrap-startup-cancel-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new PimDbContext(options);
        using var cts = new CancellationTokenSource();
        var startupLog = new CancellingStartupLog(cts);
        var store = new FirstAdminBootstrapTokenStore(db, startupLog);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.RotateIfDatabaseEmptyAsync(cts.Token));

        Assert.True(
            startupLog.AttemptedTokens.Count == 1,
            "cancellation did not stop before a retry");
        Assert.Null(startupLog.WrittenToken);
    }

    /// <summary>
    /// 真实 PostgreSQL：同一次瞬时失败后重试必须提交同一个 token 的 hash；
    /// 耗尽重试时既有 advisory-lock 事务必须回滚，数据库不能留下「日志没写成但 hash 已提交」的行。
    /// 无 PIM_TEST_CONN 或服务器不可达时由 SkippableFact 显式跳过。
    /// </summary>
    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task TokenStore_StartupLogRetry_RealPostgres_CommitsMatchingHashAndRollsBackOnExhaustion()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_q01_bootstrap_log");
        await database.MigrateAsync();

        var flaky = new FlakyStartupLog(failuresBeforeSuccess: 1);
        string? token;
        await using (var db = OpenPostgres(database.ConnectionString))
        {
            token = await new FirstAdminBootstrapTokenStore(db, flaky)
                .RotateIfDatabaseEmptyAsync(CancellationToken.None);
        }

        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(2, flaky.AttemptedTokens.Count);
        AssertTokensMatch(token!, flaky.AttemptedTokens);
        Assert.NotNull(flaky.WrittenToken);
        AssertTokensMatch(token!, [flaky.WrittenToken!]);

        await using (var verify = OpenPostgres(database.ConnectionString))
        {
            var row = await verify.FirstAdminBootstrapTokens.AsNoTracking().SingleAsync();
            Assert.True(FirstAdminBootstrapTokens.Matches(row.TokenHash, token!));
        }

        // 清空 token 行（users 仍为空），让耗尽场景从「没有已持久化行」开始，
        // 从而能用独立连接断言回滚后确实没有任何 token 行。
        await using (var reset = OpenPostgres(database.ConnectionString))
        {
            await reset.FirstAdminBootstrapTokens.ExecuteDeleteAsync();
        }

        var exhausted = new FlakyStartupLog(failuresBeforeSuccess: int.MaxValue);
        await using (var db = OpenPostgres(database.ConnectionString))
        {
            await Assert.ThrowsAsync<IOException>(
                () => new FirstAdminBootstrapTokenStore(db, exhausted)
                    .RotateIfDatabaseEmptyAsync(CancellationToken.None));
        }

        Assert.Equal(
            FirstAdminBootstrapTokenStore.StartupLogWriteMaxAttempts,
            exhausted.AttemptedTokens.Count);
        AssertTokensMatch(exhausted.AttemptedTokens[0], exhausted.AttemptedTokens);
        Assert.Null(exhausted.WrittenToken);

        await using (var verify = OpenPostgres(database.ConnectionString))
        {
            Assert.Null(await verify.FirstAdminBootstrapTokens.AsNoTracking().SingleOrDefaultAsync());
        }
    }

    private static PimDbContext OpenPostgres(string connectionString)
        => new(new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    /// <summary>
    /// 用固定时间哈希比较替代直接比较明文，确保任何失败消息都不会把 token 写进 CI 日志。
    /// </summary>
    private static void AssertTokensMatch(string expected, IEnumerable<string> actuals)
    {
        var expectedHash = FirstAdminBootstrapTokens.Hash(expected);
        foreach (var actual in actuals)
        {
            Assert.True(
                CryptographicOperations.FixedTimeEquals(
                    expectedHash,
                    FirstAdminBootstrapTokens.Hash(actual)),
                "token mismatch");
        }
    }

    /// <summary>
    /// 第一次写入抛 <see cref="IOException"/>、之后记录成功。只用于证明控制流，
    /// 不冒充真实磁盘、绑定挂载或永久权限故障。
    /// </summary>
    private sealed class FlakyStartupLog(int failuresBeforeSuccess) : IFirstAdminBootstrapStartupLog
    {
        public List<string> AttemptedTokens { get; } = [];

        public string? WrittenToken { get; private set; }

        public Task WriteAsync(string token, DateTimeOffset createdAt, CancellationToken ct)
        {
            AttemptedTokens.Add(token);
            if (AttemptedTokens.Count <= failuresBeforeSuccess)
                throw new IOException("fault injection: transient startup log write failure");

            WrittenToken = token;
            return Task.CompletedTask;
        }
    }

    /// <summary>第一次写入即请求取消并抛 I/O 异常，用于证明重试循环会先观察取消。</summary>
    private sealed class CancellingStartupLog(CancellationTokenSource cts)
        : IFirstAdminBootstrapStartupLog
    {
        public List<string> AttemptedTokens { get; } = [];

        public string? WrittenToken { get; private set; }

        public Task WriteAsync(string token, DateTimeOffset createdAt, CancellationToken ct)
        {
            AttemptedTokens.Add(token);
            cts.Cancel();
            throw new IOException("fault injection: startup log write failed before cancellation");
        }
    }
}
