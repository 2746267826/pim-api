using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Google;
using Pim.Module.Files.Services;
using Pim.UnitTests.Ai;
using Xunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.Providers.Local;

namespace Pim.UnitTests.Files;

/// <summary>
/// FileAttachmentStore 测试（工单 05 / F1、F2）：附件按 /PIM/{objectKey} 存入用户自己的
/// 网盘、≤4MB 上限、读瞬态、删除进回收站、未绑定账号时给出明确错误；
/// 多账号下必须落到**默认账号**并把账号记进句柄。
///
/// 同时锁定交接文档资产的已知缺陷：objectKey 是存储实现返回的**裸远端条目 id**，
/// 不能再被当作「含 userId 的路径」反解用户——身份必须由调用方显式传入。
/// </summary>
public class FileAttachmentStoreTests
{
    private static readonly Guid UserId = Guid.Parse("dddddddd-1111-2222-3333-444444444471");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T00:00:00Z");

    private sealed class TestSecretProtector : ISecretProtector
    {
        public string Protect(string plaintext) => $"protected::{plaintext}";
        public string Unprotect(string protectedText) => protectedText.Replace("protected::", "");
    }

    private static PimDbContext CreateDb()
    {
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"files-attachment-{Guid.NewGuid()}")
            .Options;
        return new PimDbContext(options);
    }

    private static FileProviderEntity SeedProvider(
        PimDbContext db,
        string status = "connected",
        bool withToken = true,
        bool isDefault = false,
        string accountId = "acc-1")
    {
        var provider = new FileProviderEntity
        {
            UserId = UserId,
            Provider = "onedrive",
            ClientId = "cid",
            AccountId = accountId,
            Status = status,
            IsDefault = isDefault,
            RefreshTokenEncrypted = withToken ? Encoding.UTF8.GetBytes("protected::refresh") : null,
            TokenExpiresAt = Now.AddHours(1),
        };
        db.Set<FileProviderEntity>().Add(provider);
        db.SaveChanges();
        return provider;
    }

    private static FileAttachmentStore CreateStore(PimDbContext db, FakeOneDriveGraphClient graph)
    {
        var harness = new FilesProviderHarness(db, graph, new TestSecretProtector(), new HarnessClock(Now));
        return new FileAttachmentStore(db, harness.Sessions, null);
    }

    [Fact]
    public async Task StoreAsync_UploadsUnderPimPrefix_AndReturnsRemoteItemId()
    {
        await using var db = CreateDb();
        SeedProvider(db);
        var graph = new FakeOneDriveGraphClient { NewItemId = "drive-item-42" };
        var store = CreateStore(db, graph);
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("attachment-bytes"));

        var stored = await store.StoreAsync(
            UserId, "quick-notes/u/1/capture.png", content, "image/png", content.Length);

        Assert.Equal("drive-item-42", stored.ObjectKey);
        var call = Assert.Single(graph.PutNewFileCalls);
        Assert.Equal("/PIM/quick-notes/u/1/capture.png", call.ItemPath);
        Assert.Equal("image/png", call.ContentType);
        Assert.Equal("attachment-bytes", Encoding.UTF8.GetString(call.Bytes));
    }

    /// <summary>
    /// 交接文档资产的核心缺陷：StoreAsync 返回裸远端条目 id，若后续读/删再从
    /// objectKey 反解 userId 就会失败。这里断言返回的句柄能原样用于 OpenReadAsync/DeleteAsync，
    /// 且身份来自显式参数（Graph 调用记录里能对上）。
    /// </summary>
    [Fact]
    public async Task ReturnedHandle_IsUsableForReadAndDelete_WithoutParsingUserIdFromIt()
    {
        await using var db = CreateDb();
        SeedProvider(db);
        var graph = new FakeOneDriveGraphClient { NewItemId = "bare-drive-id" };
        var store = CreateStore(db, graph);
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("payload"));

        var stored = await store.StoreAsync(UserId, "quick-notes/u/1/a.txt", content, "text/plain", content.Length);
        Assert.Equal("bare-drive-id", stored.ObjectKey);
        // 关键：ObjectKey 不含 '/'，任何「从路径第 2 段解析 userId」的实现都会在这里失败
        Assert.DoesNotContain('/', stored.ObjectKey);

        graph.SmallContent = new("payload"u8.ToArray(), "text/plain");
        await using var read = await store.OpenReadAsync(UserId, stored);
        using var reader = new StreamReader(read);
        Assert.Equal("payload", await reader.ReadToEndAsync());
        // 断言用的是传入的 ObjectKey 原值（而非任何解析结果）
        Assert.Contains("bare-drive-id", graph.DownloadSmallCalls.Select(c => c.ItemId));

        await store.DeleteAsync(UserId, stored);
        Assert.Contains("bare-drive-id", graph.DeleteCalls.Select(c => c.ItemId));
    }

    /// <summary>
    /// F2：附件写入必须定位到**默认账号**，且句柄里记下它 ——
    /// 否则第二个账号接入后，读回时无从判断文件在哪个盘。
    /// </summary>
    [Fact]
    public async Task StoreAsync_TargetsDefaultAccount_AndRecordsAccountInHandle()
    {
        await using var db = CreateDb();
        var primary = SeedProvider(db, isDefault: true, accountId: "acc-primary");
        await using var content = new MemoryStream("bytes"u8.ToArray());
        var graph = new FakeOneDriveGraphClient { NewItemId = "item-on-default" };
        var store = CreateStore(db, graph);

        var stored = await store.StoreAsync(UserId, "quick-notes/u/1/a.txt", content, "text/plain", 5);

        Assert.Equal(primary.Id, stored.ProviderId);
        Assert.Equal("onedrive", stored.ProviderKey);

        // 没有默认账号时退回最早连接的那个（确定性），仍然带账号句柄
        primary.IsDefault = false;
        await db.SaveChangesAsync();
        await using var second = new MemoryStream("bytes"u8.ToArray());
        var stored2 = await store.StoreAsync(UserId, "quick-notes/u/1/b.txt", second, "text/plain", 5);
        Assert.Equal(primary.Id, stored2.ProviderId);
    }

    /// <summary>
    /// 老数据（句柄里没有账号）必须回退查找，而不是直接报「附件不存在」。
    /// 回退是确定的：远端条目 id 只在各自账号内唯一，找不到就换下一个账号。
    /// </summary>
    [Fact]
    public async Task OpenReadAsync_WithoutAccountInHandle_FallsBackAcrossConnectedAccounts()
    {
        await using var db = CreateDb();
        SeedProvider(db, isDefault: true, accountId: "acc-a");
        var legacyRef = new FileAttachmentRef("id-only-on-second-account", "onedrive", null);
        var graph = new FakeOneDriveGraphClient { SmallContent = null };
        var store = CreateStore(db, graph);

        // 唯一账号里没有该 id → 明确报 4006（不静默返回空内容）
        var error = await Assert.ThrowsAsync<DomainException>(() => store.OpenReadAsync(UserId, legacyRef));
        Assert.Equal(4006, error.ErrorCode);

        // 两个账号时两个都试过
        SeedProvider(db, isDefault: false, accountId: "acc-b");
        graph.SmallContent = null;
        var callsBefore = graph.DownloadSmallCalls.Count;
        await Assert.ThrowsAsync<DomainException>(() => store.OpenReadAsync(UserId, legacyRef));
        Assert.True(
            graph.DownloadSmallCalls.Count - callsBefore >= 2,
            "句柄没有账号时必须在该用户的每个已连接账号上各试一次");
    }

    [Fact]
    public async Task StoreAsync_OverFourMegabytes_IsRejectedWith5331()
    {
        await using var db = CreateDb();
        SeedProvider(db);
        var graph = new FakeOneDriveGraphClient();
        var store = CreateStore(db, graph);
        await using var content = new MemoryStream(new byte[5 * 1024 * 1024]);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => store.StoreAsync(UserId, "quick-notes/u/1/big.bin", content, "application/octet-stream", content.Length));

        Assert.Equal(5331, error.ErrorCode);
        Assert.Empty(graph.PutNewFileCalls);
    }

    [Fact]
    public async Task ReadAsync_WhenRemoteMissing_Throws4006()
    {
        await using var db = CreateDb();
        SeedProvider(db);
        var graph = new FakeOneDriveGraphClient { SmallContent = null };
        var store = CreateStore(db, graph);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => store.OpenReadAsync(UserId, new FileAttachmentRef("gone", "onedrive", null)));

        Assert.Equal(4006, error.ErrorCode);
    }

    [Fact]
    public async Task GetDirectLinkAsync_ReturnsPreauthorizedUrl()
    {
        await using var db = CreateDb();
        SeedProvider(db);
        var graph = new FakeOneDriveGraphClient { DownloadUrl = "https://my.microsoftpersonalcontent.com/dl?tempauth=x" };
        var store = CreateStore(db, graph);

        var link = await store.GetDirectLinkAsync(UserId, new FileAttachmentRef("item-1", "onedrive", null));

        Assert.Equal("https://my.microsoftpersonalcontent.com/dl?tempauth=x", link);
    }

    [Fact]
    public async Task DeleteAsync_ThrowsWhenTheOriginalProviderIsUnavailable()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db);
        var graph = new FakeOneDriveGraphClient();
        var store = CreateStore(db, graph);
        var reference = new FileAttachmentRef("remote-item", "onedrive", provider.Id);
        provider.Status = "disconnected";
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainException>(() => store.DeleteAsync(UserId, reference));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Empty(graph.DeleteCalls);
    }

    [Fact]
    public async Task ExactAccount_RechecksAtReadAndDelete_WhenBindingExpiresAfterValidation()
    {
        await using var db = CreateDb();
        var original = SeedProvider(db, accountId: "acc-original");
        SeedProvider(db, isDefault: true, accountId: "acc-replacement");
        var graph = new FakeOneDriveGraphClient();
        var store = CreateStore(db, graph);
        var reference = new FileAttachmentRef("remote-item", "ONEDRIVE", original.Id) { RequireExactAccount = true };
        await store.ValidateReferenceAsync(UserId, reference);
        original.Status = "expired";
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainException>(() => store.OpenReadAsync(UserId, reference));
        await Assert.ThrowsAsync<DomainException>(() => store.DeleteAsync(UserId, reference));
        var ordinary = reference with { RequireExactAccount = false };
        await Assert.ThrowsAsync<DomainException>(() => store.DeleteAsync(UserId, ordinary));
        Assert.Empty(graph.DownloadSmallCalls);
        Assert.Empty(graph.DeleteCalls);

        await using var legacy = await store.OpenReadAsync(UserId, ordinary);
        Assert.Equal('h', legacy.ReadByte());
        Assert.Single(graph.DownloadSmallCalls);
    }

    [Fact]
    public async Task ExactAccount_RejectsForeignOrIncompleteBindingsBeforeProviderAccess()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db);
        var graph = new FakeOneDriveGraphClient();
        var store = CreateStore(db, graph);
        var reference = new FileAttachmentRef("remote-item", "onedrive", provider.Id) { RequireExactAccount = true };

        await Assert.ThrowsAsync<DomainException>(() => store.DeleteAsync(Guid.NewGuid(), reference));
        foreach (var invalid in new[]
        {
            reference with { ProviderKey = "google" }, reference with { ProviderId = null },
            reference with { ProviderId = Guid.Empty }, reference with { ObjectKey = " " }
        })
        {
            await Assert.ThrowsAsync<DomainException>(() => store.OpenReadAsync(UserId, invalid));
            await Assert.ThrowsAsync<DomainException>(() => store.DeleteAsync(UserId, invalid));
        }
        Assert.Empty(graph.DownloadSmallCalls);
        Assert.Empty(graph.DeleteCalls);
    }

    [Theory]
    [InlineData("silent")]
    [InlineData("disconnected")]
    [InlineData("error")]
    public async Task VisionCleanup_PreservesTheFullReferenceUntilDeletionIsConfirmed(string failure)
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db);
        var replacement = SeedProvider(db, isDefault: true, accountId: "acc-replacement");
        var cache = new FileProviderTokenCache();
        cache.Set(provider.Id, "original-access", Now.AddHours(1));
        cache.Set(replacement.Id, "replacement-access", Now.AddHours(1));
        var graph = new FakeOneDriveGraphClient();
        using var harness = new FilesProviderHarness(db, graph, clock: new HarnessClock(Now), cache: cache);
        var store = new FileAttachmentStore(db, harness.Sessions);
        var materials = new AiVisionMaterialService(db, store, new CurrentUserService(new HttpContextAccessor()));
        var log = new AiRequestLogEntity { UserId = UserId };
        db.AddRange(log, new AiCallImageEntity
        {
            LogId = log.Id, ProviderId = provider.Id, ProviderKey = provider.Provider, ObjectKey = "remote-item"
        });
        await db.SaveChangesAsync();
        graph.OnDeleteAsync = async ct =>
        {
            if (failure == "error") throw new IOException("Temporary provider failure");
            if (failure == "silent")
                graph.ItemsById["remote-item"] = new("remote-item", "attachment.png", 1, "image/png");
            else
            {
                provider.Status = "disconnected";
                await db.SaveChangesAsync(ct);
            }
        };

        await materials.CleanupUnsentForOwnerAsync(UserId, log.Id, default);

        Assert.Equal(("original-access", "remote-item"), Assert.Single(graph.DeleteCalls));
        var retained = await db.AiCallImages.AsNoTracking().SingleAsync();
        Assert.Equal(provider.Id, retained.ProviderId);
        Assert.Equal(provider.Provider, retained.ProviderKey);
        Assert.Equal("remote-item", retained.ObjectKey);

        provider.Status = "connected";
        await db.SaveChangesAsync();
        graph.OnDeleteAsync = null;
        graph.ItemsById.Clear();
        db.ChangeTracker.Clear();
        await materials.CleanupUnsentForOwnerAsync(UserId, log.Id, default);
        await materials.CleanupUnsentForOwnerAsync(UserId, log.Id, default);
        var cleared = await db.AiCallImages.AsNoTracking().SingleAsync();
        Assert.Null(cleared.ProviderId);
        Assert.Null(cleared.ProviderKey);
        Assert.Null(cleared.ObjectKey);
        Assert.Equal(2, graph.DeleteCalls.Count);
        Assert.Equal(("original-access", "remote-item"), graph.DeleteCalls[1]);
    }

    [Fact]
    public async Task VisionRollback_KeepsUnconfirmedUploadAndRecoveryRejectsTheFallbackAccount()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db, isDefault: true);
        SeedProvider(db, accountId: "acc-replacement");
        var graph = new FakeOneDriveGraphClient { NewItemId = "first-image" };
        var png = AiVisionCallTests.FirstPng;
        graph.ItemsById[graph.NewItemId] = new(graph.NewItemId, "first.png", png.Length, "image/png");
        graph.SmallContent = new(png, "image/png");
        var materials = new AiVisionMaterialService(db, CreateStore(db, graph), new CurrentUserService(new HttpContextAccessor()));
        var log = new AiRequestLogEntity { UserId = UserId };
        var input = new AiVisionInput("first.png", "image/png", png, Convert.ToHexString(SHA256.HashData(png)));
        var rows = AiVisionMaterialService.Describe(log.Id, [input, input]);
        rows[1].ObjectKey = "incomplete-binding";
        db.Add(log);
        db.AiCallImages.AddRange(rows);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainException>(() => materials.StoreForOwnerAsync(UserId, rows, [input, input], default));

        Assert.Equal(graph.NewItemId, Assert.Single(graph.DeleteCalls).ItemId);
        var retained = await db.AiCallImages.AsNoTracking().SingleAsync(x => x.Index == 0);
        Assert.Equal(graph.NewItemId, retained.ObjectKey);
        Assert.Equal(provider.Id, retained.ProviderId);
        await materials.ValidateForRecoveryAsync(UserId, log.Id, [retained], default);
        provider.Status = "expired";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainException>(() => materials.ValidateForRecoveryAsync(UserId, log.Id, [retained], default));
        await Assert.ThrowsAsync<DomainException>(() => materials.ReadForOwnerAsync(UserId, log.Id, retained.Id, default));
        await materials.CleanupUnsentForOwnerAsync(UserId, log.Id, default);
        Assert.Empty(graph.DownloadSmallCalls);
        Assert.Single(graph.DeleteCalls);

        provider.Status = "connected";
        await db.SaveChangesAsync();
        Assert.Equal(png, (await materials.ReadForOwnerAsync(UserId, log.Id, retained.Id, default)).Bytes);
    }

    [Fact]
    public async Task ExactAccount_GoogleConfirmsTrashEvenWhenTheItemIsStillReturnedById()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db);
        provider.Provider = GoogleFileProvider.Key;
        await db.SaveChangesAsync();
        var cache = new FileProviderTokenCache();
        cache.Set(provider.Id, "synthetic-access", Now.AddHours(1));
        var trashed = false;
        var handler = new StubHttpHandler
        {
            Responder = request => request.Method == HttpMethod.Patch
                ? StubHttpHandler.Json(200, new { id = "image" })
                : StubHttpHandler.Json(200, new { id = "image", trashed })
        };
        var google = new GoogleDriveClient(new StubHttpClientFactory(handler));
        using var harness = new FilesProviderHarness(db, clock: new HarnessClock(Now), cache: cache, google: google);
        harness.Get<GoogleRootIdCache>().Set(provider.Id, "root-id");
        var store = new FileAttachmentStore(db, harness.Sessions, google: google, tokens: harness.Tokens);
        var reference = new FileAttachmentRef("image", provider.Provider, provider.Id) { RequireExactAccount = true };

        await Assert.ThrowsAsync<DomainException>(() => store.DeleteAsync(UserId, reference));
        trashed = true;
        await store.DeleteAsync(UserId, reference);

        Assert.Equal(new[] { "PATCH", "GET", "PATCH", "GET" }, handler.Requests.Select(call => call.Method));
    }

    [Fact]
    public async Task GetDirectLinkAsync_RejectsInsecureHttpUrl()
    {
        await using var db = CreateDb();
        SeedProvider(db);
        var graph = new FakeOneDriveGraphClient
        {
            DownloadUrl = "http://download.example.com/dl?tempauth=SECRET",
        };
        var store = CreateStore(db, graph);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => store.GetDirectLinkAsync(UserId, new FileAttachmentRef("item-1", "onedrive", null)));

        Assert.Equal(FileLinkSecurity.InsecureLinkCode, error.ErrorCode);
        Assert.Contains("HTTPS", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
    }

    [Fact]
    public async Task WithoutAnyBinding_UsesBuiltinLocalStorageWithoutOAuth()
    {
        await using var db = CreateDb();
        var graph = new FakeOneDriveGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-attachment-local", Guid.NewGuid().ToString("N"));
        try
        {
            var bytes = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions { Root = root }));
            var files = new LocalFileStore(bytes);
            var local = new LocalFileProvider(files, new LocalFileGrants(new EphemeralDataProtectionProvider(), files, new HttpContextAccessor()));
            using var harness = new FilesProviderHarness(db, graph, new TestSecretProtector(), extraProvider: local);
            var store = new FileAttachmentStore(db, harness.Sessions);
            await using var content = new MemoryStream("x"u8.ToArray());
            var stored = await store.StoreAsync(UserId, "quick-notes/k/a.txt", content, "text/plain", 1);
            Assert.Equal("local", stored.ProviderKey); Assert.Equal(LocalFileProvider.IdFor(UserId), stored.ProviderId);
            await using var read = await store.OpenReadAsync(UserId, stored);
            Assert.Equal('x', read.ReadByte()); Assert.Empty(graph.PutNewFileCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>账号行存在但拿不到令牌：必须是「绑定不完整」的明确错误，而不是静默失败。</summary>
    [Fact]
    public async Task ProviderWithoutRefreshToken_Throws5321()
    {
        await using var db = CreateDb();
        SeedProvider(db, withToken: false);
        var graph = new FakeOneDriveGraphClient();
        var store = CreateStore(db, graph);
        await using var content = new MemoryStream("x"u8.ToArray());

        var error = await Assert.ThrowsAsync<DomainException>(
            () => store.StoreAsync(UserId, "k", content, "text/plain", 1));

        Assert.Equal(5321, error.ErrorCode);
    }

    /// <summary>附件路径永远落在 /PIM 下，不会与用户文件树混淆。</summary>
    [Fact]
    public void AttachmentPath_IsAlwaysUnderPimRoot()
    {
        Assert.Equal("/PIM/a/b.txt", FileAttachmentStore.AttachmentPath("a/b.txt"));
        Assert.Equal("/PIM/a/b.txt", FileAttachmentStore.AttachmentPath("/a/b.txt"));
    }
}
