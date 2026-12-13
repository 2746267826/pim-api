using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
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
        Assert.All(startupLog.AttemptedTokens, attempted => Assert.Equal(token, attempted));
        Assert.Equal(token, startupLog.WrittenToken);
        var row = await db.FirstAdminBootstrapTokens.SingleAsync();
        Assert.True(FirstAdminBootstrapTokens.Matches(row.TokenHash, token!));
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
}
