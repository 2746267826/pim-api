using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pim.Core.Operations;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Operations;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Services;
using Pim.UnitTests.Files;
using Xunit;

namespace Pim.UnitTests.Harness.RealDb;

[Trait("DataSource", "RealDb")]
public sealed class FileCloudTrashLockRealDbTests
{
    [SkippableFact]
    public async Task CloudTrash_HoldsProviderRecycleLockUntilRemoteDeleteAndIndexCommitFinish()
    {
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_cloud_trash_lock");
        await temp.MigrateAsync();

        var owner = Guid.NewGuid();
        var provider = new FileProviderEntity
        {
            UserId = owner,
            Provider = "onedrive",
            ClientId = "test-client",
            AccountId = "test-account",
            Status = "connected",
            RefreshTokenEncrypted = "protected:refresh-token"u8.ToArray(),
            TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        var item = new FileItemEntity
        {
            Provider = provider,
            ProviderId = provider.Id,
            ExternalFileId = "cloud-file-1",
            Path = "/资料/附件.pdf",
            Name = "附件.pdf",
            ItemType = "file"
        };
        temp.Db.Users.Add(new UserEntity
        {
            Id = owner,
            Username = "cloud-owner",
            Email = $"{owner:N}@example.com",
            PasswordHash = "hash"
        });
        temp.Db.AddRange(provider, item);
        await temp.Db.SaveChangesAsync();

        var deleteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDeleteToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var graph = new FakeOneDriveGraphClient
        {
            OnDeleteAsync = async ct =>
            {
                deleteEntered.TrySetResult();
                await allowDeleteToFinish.Task.WaitAsync(ct);
            }
        };
        using var harness = new FilesProviderHarness(temp.Db, graph, new HarnessSecretProtector());
        var files = new FileWriteService(temp.Db, harness.Sessions, harness.Providers,
            new CurrentUser(owner), new AuditLogService(temp.Db));
        var deleting = files.DeleteToTrashAsync(item.Id);
        await deleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var key = FileRecycleLock.KeyFor(owner, provider.Id);
        await using var observerDb = new PimDbContext(new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(temp.ConnectionString)
            .Options);
        await using var waiterDb = new PimDbContext(new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(temp.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3))
            .Options);
        var lockAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingForRecycleLock = AdvisoryLock.RunAsync(waiterDb, key, () =>
        {
            lockAcquired.TrySetResult();
            return Task.FromResult(true);
        }, default);

        try
        {
            await WaitForWaitersAsync(temp.ConnectionString, key, 1);
            Assert.False(waitingForRecycleLock.IsCompleted);
            Assert.False(await observerDb.Set<FileItemEntity>().AsNoTracking()
                .AnyAsync(row => row.Id == item.Id && row.IsDeleted));
        }
        finally
        {
            allowDeleteToFinish.TrySetResult();
            await deleting.WaitAsync(TimeSpan.FromSeconds(30));
            await waitingForRecycleLock.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.True(lockAcquired.Task.IsCompletedSuccessfully);
        Assert.Contains(graph.DeleteCalls, call => call.ItemId == item.ExternalFileId);
        var deleted = await temp.Db.Set<FileItemEntity>().AsNoTracking().SingleAsync(row => row.Id == item.Id);
        Assert.True(deleted.IsDeleted);
        Assert.NotNull(deleted.DeleteGroupId);
        Assert.Equal(1, await temp.Db.AuditLogs.CountAsync(row => row.Action == "files.delete_to_trash"));
    }

    private static async Task WaitForWaitersAsync(string connectionString, long key, int expected)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND classid::bigint = @high AND objid::bigint = @low
            """, connection);
        command.Parameters.AddWithValue("high", (long)((ulong)key >> 32));
        command.Parameters.AddWithValue("low", (long)((ulong)key & 0xFFFFFFFFUL));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) >= expected) return;
            await Task.Delay(50);
        }

        throw new TimeoutException("Cloud delete did not hold the provider recycle lock");
    }

    private sealed class CurrentUser(Guid owner) : ICurrentUserService
    {
        public Guid? UserId => owner;
        public string? Role => "user";
    }
}
