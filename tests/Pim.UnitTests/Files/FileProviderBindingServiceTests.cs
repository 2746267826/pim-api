using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Services;
using Xunit;

namespace Pim.UnitTests.Files;

/// <summary>
/// FileProviderBindingService（文件模块 v2）：只做来源列表读取。
/// Nextcloud 绑定/连接测试随 P4 退役，因此这里锁定的是「只返回当前用户自己的来源」
/// 以及 DTO 字段映射。
/// </summary>
public class FileProviderBindingServiceTests
{
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OtherUserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private sealed class StubCurrentUser(Guid? userId) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Role => "user";
    }

    private static PimDbContext CreateDb()
    {
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"file-binding-{Guid.NewGuid()}")
            .Options;
        return new PimDbContext(options);
    }

    /// <summary>
    /// WO-K01 #679 合后跟进（评审 6312405692 Minor 1）：默认锁键不得只用 Guid 低 32 位。
    /// 构造两用户仅首 4 字节相同、其余字节不同：修复前同键（无关用户被串行化）→ RED；
    /// 修复后用满 128 位熵稳定派生 → 不同键，且与既有用户锁键原语一致（跨进程稳定）。
    /// </summary>
    [Fact]
    public void DefaultLockKey_UsesFullGuidEntropy_NotJustLow32Bits()
    {
        var a = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var b = Guid.Parse("11111111-1111-9999-9999-999999999999");
        Assert.Equal(a.ToByteArray().Take(4), b.ToByteArray().Take(4));
        Assert.NotEqual(a, b);

        var keyA = BuiltinLocalAccount.DefaultLockKey(a);
        var keyB = BuiltinLocalAccount.DefaultLockKey(b);
        Assert.NotEqual(keyA, keyB);
    }

    private static FileProviderBindingService CreateService(PimDbContext db, Guid? userId)
        => new(db, new StubCurrentUser(userId));

    [Fact]
    public async Task ListProvidersAsync_ReturnsOnlyCurrentUsersProviders()
    {
        await using var db = CreateDb();
        db.Set<FileProviderEntity>().AddRange(
            new FileProviderEntity
            {
                UserId = UserId,
                Provider = "onedrive",
                ClientId = "cid-mine",
                DriveId = "drive-1",
                AccountName = "me@example.com",
                Status = "connected",
                SyncStatus = "idle",
                SyncedItemCount = 42,
            },
            new FileProviderEntity
            {
                UserId = OtherUserId,
                Provider = "onedrive",
                ClientId = "cid-other",
                Status = "connected",
            });
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var providers = await service.ListProvidersAsync();

        Assert.Equal(2, providers.Count);
        var builtin = Assert.Single(providers.Where(item => item.Provider == "local"));
        Assert.Equal("connected", builtin.Status);
        Assert.Null(builtin.TokenExpiresAt);
        var provider = Assert.Single(providers.Where(item => item.Provider == "onedrive"));
        // WO-K01：内置在创建时已落库为默认，预置的云盘行（从未被设默认）不再被读回临时晋升。
        Assert.True(builtin.IsDefault);
        Assert.False(provider.IsDefault);
        Assert.DoesNotContain(providers, item => item.ClientId == "cid-other");
        Assert.Equal("onedrive", provider.Provider);
        Assert.Equal("cid-mine", provider.ClientId);
        Assert.Equal("drive-1", provider.DriveId);
        Assert.Equal("me@example.com", provider.AccountName);
        Assert.Equal("idle", provider.SyncStatus);
        Assert.Equal(42, provider.SyncedItemCount);
    }

    [Fact]
    public async Task ListProvidersAsync_WhenNotLoggedIn_Throws1002()
    {
        await using var db = CreateDb();
        var service = CreateService(db, null);

        var error = await Assert.ThrowsAsync<Pim.Core.Exceptions.DomainException>(
            () => service.ListProvidersAsync());

        Assert.Equal(1002, error.ErrorCode);
    }

    /// <summary>
    /// WO-K01-FILES-E2E：新账号首次打开文件列表时，内置存储必须**服务端落库**为默认落点，
    /// 而不是只在本次响应的 effective 计算里临时标成默认（GET 读回必须与库内状态一致）。
    /// </summary>
    [Fact]
    public async Task ListProvidersAsync_NewUserBuiltinIsPersistedDefault()
    {
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"file-binding-{Guid.NewGuid()}")
            .Options;
        await using var db = new PimDbContext(options);
        var service = CreateService(db, UserId);

        var providers = await service.ListProvidersAsync();

        var builtin = Assert.Single(providers);
        Assert.Equal("local", builtin.Provider);
        Assert.Equal("connected", builtin.Status);
        Assert.True(builtin.IsDefault);

        await using var reader = new PimDbContext(options);
        var stored = await reader.Set<FileProviderEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("local", stored.Provider);
        Assert.True(stored.IsDefault);
    }

    /// <summary>
    /// WO-K01-FILES-E2E：内置存储已是默认时，连接合成云盘不得抢占默认落点（原默认不动），
    /// 直到用户显式调用 POST /providers/{id}/default 切换。
    /// </summary>
    [Fact]
    public async Task ListProvidersAsync_ConnectedCloudDoesNotStealBuiltinDefault()
    {
        await using var db = CreateDb();
        var service = CreateService(db, UserId);
        var before = Assert.Single(await service.ListProvidersAsync());
        Assert.True(before.IsDefault);

        db.Set<FileProviderEntity>().Add(new FileProviderEntity
        {
            UserId = UserId,
            Provider = "onedrive",
            AccountId = "acc-k01",
            Status = "connected",
            IsDefault = false,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1),
        });
        await db.SaveChangesAsync();

        var providers = await service.ListProvidersAsync();

        Assert.Equal(2, providers.Count);
        Assert.True(providers.Single(provider => provider.Id == before.Id).IsDefault);
        Assert.False(providers.Single(provider => provider.Provider == "onedrive").IsDefault);
        Assert.Single(providers.Where(provider => provider.IsDefault));
    }
}
