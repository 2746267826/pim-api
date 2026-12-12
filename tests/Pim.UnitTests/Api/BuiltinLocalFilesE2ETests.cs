using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Auth;
using Pim.Module.Files.DTOs;
using Pim.Module.Files.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

public sealed class BuiltinLocalFilesE2ETests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-local-http", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    public BuiltinLocalFilesE2ETests() => _factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("builtin-local"))
        .WithWebHostBuilder(builder => builder.UseEnvironment("Test").UseSetting("ManagedStorage:Root", Path.Combine(_root, "storage"))
            .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys")));

    [Fact]
    public async Task NoCloudBindingCanBrowseUploadDownloadRangeRenameTrashAndRestore()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "local-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var disk = Assert.Single(providers); Assert.Equal("local", disk.Provider); Assert.True(disk.IsDefault); Assert.Null(disk.TokenExpiresAt);
        var item = await SimpleUpload(client, disk.Id, "/note.txt", "class note"u8.ToArray(), "text/plain");
        var link = await Data<FileLinkDto>(await client.GetAsync($"/api/v1/files/items/{item.Id}/download-url"));
        Assert.StartsWith("/api/v1/files/local/content?ticket=", link.Url);
        using var anonymous = _factory.CreateClient();
        var response = await anonymous.GetAsync(link.Url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal("class note", await response.Content.ReadAsStringAsync());
        using var request = new HttpRequestMessage(HttpMethod.Get, link.Url); request.Headers.Range = new RangeHeaderValue(0, 4);
        response = await anonymous.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode); Assert.Equal("class", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/v1/files/items/{item.Id}/rename", new RenameFileRequest("renamed.txt"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync(link.Url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/v1/files/items/{item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/files/items/{item.Id}/restore", null)).StatusCode);
        var restoredLink = await Data<FileLinkDto>(await client.GetAsync($"/api/v1/files/items/{item.Id}/download-url"));
        Assert.Equal("class note", await anonymous.GetStringAsync(restoredLink.Url));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"/api/v1/files/providers/{disk.Id}")).StatusCode);
    }

    [Fact]
    public async Task FirstPreviewOfOriginalUtf8UploadReturnsListedFileBytes()
    {
        const string mime = "text/plain; charset=utf-8";
        const string path = "/参数化.txt";
        var original = "原生窗口 · UTF-8 读回 🍵\r\n第二行\r\n"u8.ToArray();
        var owner = await AuthRegistrationTestHost.InitializeFirstAdminAndLoginAsync(_factory, "preview-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var disk = Assert.Single(providers, provider => provider.Provider == "local");
        var uploaded = await SimpleUpload(client, disk.Id, path, original, mime);

        var listing = await Data<FileListResponse>(await client.GetAsync($"/api/v1/files/items?providerId={disk.Id}&path=%2F"));
        var listed = Assert.Single(listing.Result.Items, item => item.Path == path);
        Assert.Equal((uploaded.Id, disk.Id, mime), (listed.Id, listed.ProviderId, listed.MimeType));
        using var signed = await client.GetAsync($"/api/v1/files/items/{listed.Id}/preview-url");
        var receipt = await signed.Content.ReadFromJsonAsync<ApiResponse<FileLinkDto>>();
        Assert.Equal((HttpStatusCode.OK, 0), (signed.StatusCode, receipt!.Code));
        using var anonymous = _factory.CreateClient();
        using var stream = await anonymous.GetAsync(receipt.Data!.Url);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.Equal(mime, stream.Content.Headers.ContentType?.ToString());
        Assert.Null(stream.Content.Headers.ContentDisposition);
        Assert.Equal("nosniff", Assert.Single(stream.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox", Assert.Single(stream.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("no-referrer", Assert.Single(stream.Headers.GetValues("Referrer-Policy")));
        Assert.True(stream.Headers.CacheControl?.Private);
        Assert.True(stream.Headers.CacheControl?.NoStore);
        var bytes = await stream.Content.ReadAsByteArrayAsync();
        Assert.Equal(original, bytes);
        Assert.Equal(46, bytes.Length);
        Assert.Equal("453C3AC3D598EB3735A820F25527C32900D599971F609D33E09E076B3458C169",
            Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [Theory]
    [InlineData("text/html; charset=utf-8")]
    [InlineData("text/plain; charset=utf-16")]
    [InlineData("text/plain; charset=")]
    public async Task UnsupportedUploadCannotGetAPreviewEvenWithTxtExtension(string mime)
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "preview-control");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var disk = Assert.Single(providers, provider => provider.Provider == "local");
        var file = await SimpleUpload(client, disk.Id, "/control.txt", "control"u8.ToArray(), mime);
        Assert.Equal(mime, file.MimeType);
        using var response = await client.GetAsync($"/api/v1/files/items/{file.Id}/preview-url");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(5333, (await AuthRegistrationTestHost.ReadErrorAsync(response)).Code);
    }

    [Fact]
    public async Task LargeLocalFileUsesExistingSessionTransportAndRejectsOtherOwnersAndFakeTickets()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "local-large");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "local-other");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var stranger = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        using var anonymous = _factory.CreateClient();
        var disk = Assert.Single(await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers")));
        var upload = await Data<UploadSessionDto>(await client.PostAsJsonAsync("/api/v1/files/items/upload-session", new { providerId = disk.Id, path = "/", fileName = "audio.bin" }));
        var data = new byte[6 * 1024 * 1024]; new Random(7).NextBytes(data);
        string? externalId = null;
        for (var start = 0; start < data.Length; start += 3 * 1024 * 1024)
        {
            using var body = new ByteArrayContent(data, start, 3 * 1024 * 1024);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            body.Headers.ContentRange = new ContentRangeHeaderValue(start, start + 3 * 1024 * 1024 - 1, data.Length);
            var response = await anonymous.PutAsync(upload.UploadUrl, body);
            Assert.Equal(start == 0 ? HttpStatusCode.Accepted : HttpStatusCode.OK, response.StatusCode);
            using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (start > 0) externalId = json.RootElement.GetProperty("id").GetString();
        }
        var item = await Data<FileItemDto>(await client.PostAsJsonAsync("/api/v1/files/items/upload-session/complete", new { providerId = disk.Id, path = "/", fileName = "audio.bin", uploadedItemId = externalId }));
        Assert.Equal(data.LongLength, item.Size);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/v1/files/items/{item.Id}/download-url")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync("/api/v1/files/local/content?ticket=invalid")).StatusCode);
        var link = await Data<FileLinkDto>(await client.GetAsync($"/api/v1/files/items/{item.Id}/download-url"));
        Assert.Equal(data, await anonymous.GetByteArrayAsync(link.Url));
    }

    [Fact]
    public async Task QuickNoteAttachmentWorksBeforeOpeningTheFilesPageAndUsesTheSameBuiltinSource()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "local-attachment");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a8X8AAAAASUVORK5CYII=");
        using var form = new MultipartFormDataContent(); var bytes = new ByteArrayContent(png); bytes.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(bytes, "file", "photo.png");
        var response = await client.PostAsync("/api/v1/quick-notes/attachments", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var url = json.RootElement.GetProperty("data").GetProperty("downloadUrl").GetString()!;
        Assert.Equal(png, await client.GetByteArrayAsync(url));
        var disk = Assert.Single(await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers")));
        Assert.Equal("local", disk.Provider);
    }

    [Fact]
    public async Task ExplicitExpiredCloudDefaultCannotSilentlyFallBackToLocalAttachments()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "local-expired");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.Add(new FileProviderEntity { UserId = owner.UserId, Provider = "onedrive", AccountId = "old", Status = "expired", IsDefault = true });
        await db.SaveChangesAsync();
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var disks = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        Assert.True(disks.Single(item => item.Provider == "onedrive").IsDefault);
        Assert.False(disks.Single(item => item.Provider == "local").IsDefault);
        var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
        var error = await Assert.ThrowsAsync<Pim.Core.Exceptions.DomainException>(() => store.StoreAsync(owner.UserId, "a", new MemoryStream([1]), "text/plain", 1));
        Assert.Equal(5322, error.ErrorCode);
    }

    private static async Task<FileItemDto> SimpleUpload(HttpClient client, Guid provider, string path, byte[] data, string mime)
    {
        using var form = new MultipartFormDataContent(); form.Add(new StringContent(provider.ToString()), "providerId"); form.Add(new StringContent(path), "path");
        var content = new ByteArrayContent(data);
        Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", mime));
        form.Add(content, "file", Path.GetFileName(path));
        return await Data<FileItemDto>(await client.PostAsync("/api/v1/files/items/upload", form));
    }

    /// <summary>
    /// WO-K01-FILES-E2E 真实宿主装配：隔离账号/库/存储下，新账号内置存储落库为默认；
    /// 连接合成云盘（真实绑定状态机 + 假 Graph，不访问真实 OneDrive）后原默认不动；
    /// POST /providers/{cloudId}/default 后 GET 读回已切换；附件实际落点随默认切换
    /// （切换前落本地字节层，切换后落合成云盘 PutNewFileByPath）。
    /// </summary>
    [Fact]
    public async Task SyntheticCloudConnectKeepsBuiltinDefault_UntilExplicitDefaultSwitch_ThenAttachmentFollowsDefault()
    {
        var graph = new SyntheticGraphClient();
        var dbName = AuthRegistrationTestHost.NewDbName("k01-files-e2e");
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-http", Guid.NewGuid().ToString("N"));
        using var factory = AuthRegistrationTestHost.Create(dbName)
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("ManagedStorage:Root", Path.Combine(root, "storage"))
                .UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"))
                .ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(Pim.Module.Files.Providers.IOneDriveGraphClient));
                    if (descriptor is not null) services.Remove(descriptor);
                    services.AddScoped<Pim.Module.Files.Providers.IOneDriveGraphClient>(_ => graph);
                }));
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);

            // 1) 新账号首次打开文件列表：内置存储被创建且在 GET 读回中为默认，库内同样落库。
            var initial = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            var disk = Assert.Single(initial);
            Assert.Equal("local", disk.Provider);
            Assert.Equal("connected", disk.Status);
            Assert.True(disk.IsDefault);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var stored = await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync();
                Assert.Equal(disk.Id, stored.Id);
                Assert.True(stored.IsDefault);
            }

            // 2) 连接合成云盘：真实 StartAsync → binding-status 状态机落 connected。
            var start = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            var cloudId = start.ProviderId;
            var status = await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudId}/binding-status"));
            Assert.Equal("connected", status.Status);
            Assert.Equal("acc-k01", status.AccountId);

            // 3) 原默认不动：GET 读回仍只有内置存储为默认，库内云盘行 IsDefault=false。
            var afterConnect = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Equal(2, afterConnect.Count);
            Assert.True(afterConnect.Single(p => p.Id == disk.Id).IsDefault);
            Assert.False(afterConnect.Single(p => p.Id == cloudId).IsDefault);
            Assert.Single(afterConnect.Where(p => p.IsDefault));
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                Assert.False((await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(p => p.Id == cloudId)).IsDefault);
                Assert.True((await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(p => p.Id == disk.Id)).IsDefault);
            }

            // 4) 切换前附件实际落点是内置本地字节层。
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var before = await store.StoreAsync(owner.UserId, "k01/before.txt", new MemoryStream("before"u8.ToArray()), "text/plain", 6);
                Assert.Equal(disk.Id, before.ProviderId);
                Assert.Equal("local", before.ProviderKey);
                Assert.Empty(graph.PutNewFileCalls);
                var localRoot = Path.Combine(root, "storage", owner.UserId.ToString("D"));
                Assert.True(Directory.Exists(localRoot));
                Assert.Contains(Directory.EnumerateFiles(localRoot, "*.blob", SearchOption.AllDirectories), path => new FileInfo(path).Length == 6);
            }

            // 5) POST /providers/{cloudId}/default 服务端持久化，GET 读回已切换且库内一致。
            var setDefault = await client.PostAsync($"/api/v1/files/providers/{cloudId}/default", null);
            Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
            var afterSwitch = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.True(afterSwitch.Single(p => p.Id == cloudId).IsDefault);
            Assert.False(afterSwitch.Single(p => p.Id == disk.Id).IsDefault);
            Assert.Single(afterSwitch.Where(p => p.IsDefault));
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                Assert.True((await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(p => p.Id == cloudId)).IsDefault);
                Assert.False((await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(p => p.Id == disk.Id)).IsDefault);
            }

            // 6) 切换后附件实际落点是合成云盘（真实会话工厂走假 Graph 的 PutNewFileByPath）。
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var after = await store.StoreAsync(owner.UserId, "k01/after.txt", new MemoryStream("after!"u8.ToArray()), "text/plain", 6);
                Assert.Equal(cloudId, after.ProviderId);
                Assert.Equal("onedrive", after.ProviderKey);
                var put = Assert.Single(graph.PutNewFileCalls);
                Assert.Equal("/PIM/k01/after.txt", put.ItemPath);
                Assert.Equal("after!"u8.ToArray(), put.Bytes);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// WO-K01 合后跟进（评审 6311658284 Important 1）：旧版本创建的内置行
    /// （`connected` + `IsDefault=false`）在连接合成云盘后不得静默改变附件落点。
    /// 从旧形状入场（非空库）：预置旧内置行与根目录 → `StoreAsync(before)` 落内置盘 →
    /// 只走绑定+状态查询（不调 POST default，断言 Graph 零写入）→ GET 唯一默认仍为内置 →
    /// `StoreAsync(after)` 仍落内置盘 → 显式 POST default + GET 读回后下一笔才进合成 Graph。
    /// </summary>
    [Fact]
    public async Task LegacyBuiltinRow_CloudConnectKeepsAttachmentOnBuiltin_UntilExplicitDefault()
    {
        var graph = new SyntheticGraphClient();
        var dbName = AuthRegistrationTestHost.NewDbName("k01-legacy-e2e");
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-legacy-http", Guid.NewGuid().ToString("N"));
        using var factory = AuthRegistrationTestHost.Create(dbName)
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("ManagedStorage:Root", Path.Combine(root, "storage"))
                .UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"))
                .ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(Pim.Module.Files.Providers.IOneDriveGraphClient));
                    if (descriptor is not null) services.Remove(descriptor);
                    services.AddScoped<Pim.Module.Files.Providers.IOneDriveGraphClient>(_ => graph);
                }));
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-legacy-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);

            // 1) 预置旧形状内置行：IdFor 确定性 id、connected、IsDefault=false、根目录条目；账号只有内置盘。
            var builtinId = Pim.Module.Files.Providers.Local.LocalFileProvider.IdFor(owner.UserId);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                db.Set<FileProviderEntity>().Add(new FileProviderEntity
                {
                    Id = builtinId,
                    UserId = owner.UserId,
                    Provider = "local",
                    AccountId = "builtin",
                    AccountName = "内置存储（服务器）",
                    Status = "connected",
                    IsDefault = false,
                });
                db.Set<Pim.Module.Files.Entities.FileItemEntity>().Add(new Pim.Module.Files.Entities.FileItemEntity
                {
                    ProviderId = builtinId,
                    ExternalFileId = Pim.Module.Files.Providers.Local.LocalFileStore.RootId,
                    Name = "内置存储",
                    Path = "/",
                    ItemType = "folder",
                });
                await db.SaveChangesAsync();
            }

            // 2) before.txt 落内置盘（单盘回退实际落点即内置，Graph 零写入）。
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var before = await store.StoreAsync(owner.UserId, "k01/before.txt", new MemoryStream("before"u8.ToArray()), "text/plain", 6);
                Assert.Equal(builtinId, before.ProviderId);
                Assert.Equal("local", before.ProviderKey);
                Assert.Empty(graph.PutNewFileCalls);
            }

            // 3) 只走合成绑定 + 状态查询，不调用 POST /providers/{id}/default。
            var start = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            var cloudId = start.ProviderId;
            var status = await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudId}/binding-status"));
            Assert.Equal("connected", status.Status);
            Assert.Equal("acc-k01", status.AccountId);
            Assert.Empty(graph.PutNewFileCalls);

            // 4) GET 只显示内置盘为唯一默认（库内同样仅内置为默认；修复前此处零默认 → RED）。
            var afterConnect = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Equal(2, afterConnect.Count);
            Assert.True(afterConnect.Single(p => p.Id == builtinId).IsDefault);
            Assert.False(afterConnect.Single(p => p.Id == cloudId).IsDefault);
            Assert.Single(afterConnect.Where(p => p.IsDefault));
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                Assert.True((await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(p => p.Id == builtinId)).IsDefault);
                Assert.False((await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(p => p.Id == cloudId)).IsDefault);
            }

            // 5) after.txt 仍落内置盘，Graph 仍零写入。
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var after = await store.StoreAsync(owner.UserId, "k01/after.txt", new MemoryStream("after!"u8.ToArray()), "text/plain", 6);
                Assert.Equal(builtinId, after.ProviderId);
                Assert.Equal("local", after.ProviderKey);
                Assert.Empty(graph.PutNewFileCalls);
            }

            // 6) 显式 POST default + GET 读回后，下一笔附件才进合成 Graph 的 /PIM/k01/after.txt。
            var setDefault = await client.PostAsync($"/api/v1/files/providers/{cloudId}/default", null);
            Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
            var afterSwitch = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.True(afterSwitch.Single(p => p.Id == cloudId).IsDefault);
            Assert.False(afterSwitch.Single(p => p.Id == builtinId).IsDefault);
            Assert.Single(afterSwitch.Where(p => p.IsDefault));
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var switched = await store.StoreAsync(owner.UserId, "k01/after.txt", new MemoryStream("after!"u8.ToArray()), "text/plain", 6);
                Assert.Equal(cloudId, switched.ProviderId);
                Assert.Equal("onedrive", switched.ProviderKey);
                var put = Assert.Single(graph.PutNewFileCalls);
                Assert.Equal("/PIM/k01/after.txt", put.ItemPath);
                Assert.Equal("after!"u8.ToArray(), put.Bytes);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// WO-K01 合后跟进（评审 6311990537 Important 1）：治愈与显式设默认交错不得双默认。
    /// 真实 PostgreSQL 宿主 + 确定性编排（另一连接先持用户 advisory 锁，锁内提交显式默认后放行）：
    /// 修复前 `EnsureAsync` 不取锁，会读到无默认并把旧内置行也写为默认 → 双默认 → RED；
    /// 修复后 heal 阻塞在同一把锁上，放行后重读到显式默认而跳过提升 → 恰一默认且为显式云盘。
    /// 无库环境显式 Skip；串行旧行场景由上一例覆盖，此例只测交错窗口。
    /// </summary>
    [SkippableFact]
    public async Task LegacyHeal_InterleavedWithExplicitCloudDefault_KeepsSingleExplicitDefault()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("k01_atomic");
        await temp.MigrateAsync();
        var graph = new SyntheticGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-atomic-http", Guid.NewGuid().ToString("N"));
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", temp.ConnectionString);
            builder.UseSetting("ManagedStorage:Root", Path.Combine(root, "storage"));
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"));
            builder.ConfigureServices(services =>
            {
                services.AddScoped<Pim.Module.Files.Providers.IOneDriveGraphClient>(_ => graph);
            });
        });
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-atomic-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var key = Pim.Module.Files.Services.BuiltinLocalAccount.DefaultLockKey(owner.UserId);

            // 1) 旧形状入场：local=false + 已连接 onedrive=false，两行皆非默认。
            var builtinId = Pim.Module.Files.Providers.Local.LocalFileProvider.IdFor(owner.UserId);
            Guid cloudId; // 由下方合成绑定铸造（真凭据），再回填为旧形状双 false
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                db.Set<FileProviderEntity>().Add(new FileProviderEntity
                {
                    Id = builtinId, UserId = owner.UserId, Provider = "local",
                    AccountId = "builtin", AccountName = "内置存储（服务器）",
                    Status = "connected", IsDefault = false,
                });
                db.Set<FileItemEntity>().Add(new FileItemEntity
                {
                    ProviderId = builtinId,
                    ExternalFileId = Pim.Module.Files.Providers.Local.LocalFileStore.RootId,
                    Name = "内置存储", Path = "/", ItemType = "folder",
                });
                await db.SaveChangesAsync();
            }

            // 1b) 合成绑定铸造云盘行（真 protector 凭据），再回填旧形状：两行皆非默认。
            var start = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            cloudId = start.ProviderId;
            var bindStatus = await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudId}/binding-status"));
            Assert.Equal("connected", bindStatus.Status);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var cloudRow = await db.Set<FileProviderEntity>().SingleAsync(p => p.Id == cloudId);
                cloudRow.IsDefault = false;
                cloudRow.UpdatedAt = DateTimeOffset.UtcNow;
                var builtinRow = await db.Set<FileProviderEntity>().SingleAsync(p => p.Id == builtinId);
                builtinRow.IsDefault = false;
                builtinRow.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            // 2) 另一连接持用户默认域锁（与治愈/设默认同键）；锁内提交显式 POST 云盘默认。
            await using var lockConnection = new NpgsqlConnection(temp.ConnectionString);
            await lockConnection.OpenAsync();
            await using var lockTx = await lockConnection.BeginTransactionAsync();
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", lockConnection, lockTx))
            {
                lockCmd.Parameters.AddWithValue("key", key);
                await lockCmd.ExecuteNonQueryAsync();
            }

            var healTask = Task.Run(async () =>
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                await Pim.Module.Files.Services.BuiltinLocalAccount.EnsureAsync(db, owner.UserId, CancellationToken.None);
            });

            var setDefault = await client.PostAsync($"/api/v1/files/providers/{cloudId}/default", null);
            if (setDefault.StatusCode != HttpStatusCode.OK)
            {
                // 修复后 SetDefault 与 heal 同锁：POST 会等 heal 先行（heal 尚未完成时 POST 阻塞），
                // 故不能在持锁连接上同步等 POST。改为先放锁再等两者收口，断言仍单默认保显式选择。
                await lockTx.CommitAsync();
                await healTask;
                Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
            }
            else
            {
                // 修复前：POST 不取锁直接完成；heal 仍在无默认窗口内。放行 heal 后断言双默认缺口。
                await lockTx.CommitAsync();
                await healTask;
            }

            // 3) 最终恰一默认且云盘仍为显式选择；库、GET、附件落点三者一致。
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(p => p.UserId == owner.UserId).ToListAsync();
                var defaults = rows.Where(p => p.IsDefault).ToList();
                Assert.Single(defaults);
                Assert.Equal(cloudId, defaults[0].Id);
                Assert.False(rows.Single(p => p.Id == builtinId).IsDefault);
            }
            var listed = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Single(listed.Where(p => p.IsDefault));
            Assert.True(listed.Single(p => p.Id == cloudId).IsDefault);
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var stored = await store.StoreAsync(owner.UserId, "k01/atomic.txt", new MemoryStream("atomic"u8.ToArray()), "text/plain", 6);
                Assert.Equal(cloudId, stored.ProviderId);
                Assert.Equal("onedrive", stored.ProviderKey);
                var put = Assert.Single(graph.PutNewFileCalls);
                Assert.Equal("/PIM/k01/atomic.txt", put.ItemPath);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>最小合成 Graph 客户端：只实现绑定与按路径上传落点，其余沿用与 E2E 同形的安全默认。</summary>
    private sealed class SyntheticGraphClient : Pim.Module.Files.Providers.IOneDriveGraphClient
    {
        public List<(string AccessToken, string ItemPath, byte[] Bytes, string ContentType)> PutNewFileCalls { get; } = [];

        public Task<Pim.Module.Files.Providers.OneDriveDeviceCodeStart> RequestDeviceCodeAsync(string clientId, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveDeviceCodeStart("k01-device", "K01-CODE", "https://www.microsoft.com/link", 900));

        public Task<Pim.Module.Files.Providers.OneDriveTokenResult> PollDeviceCodeAsync(string clientId, string deviceCode, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveTokenResult("k01-access", "k01-refresh", 3600, "Files.ReadWrite.All"));

        public Task<Pim.Module.Files.Providers.OneDriveTokenResult> RefreshAsync(string clientId, string refreshToken, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveTokenResult("k01-access-refreshed", "k01-refresh", 3600, "Files.ReadWrite.All"));

        public Task<Pim.Module.Files.Providers.OneDriveDriveInfo> GetDriveAsync(string accessToken, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveDriveInfo("drive-k01", "personal", 1, 2));

        public Task<Pim.Module.Files.Providers.OneDriveAccountInfo> GetMeAsync(string accessToken, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveAccountInfo("acc-k01", "K01 User"));

        public Task<Pim.Module.Files.Providers.OneDriveDeltaPage> GetDeltaPageAsync(string accessToken, string url, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveDeltaPage([], null, "https://graph.microsoft.com/v1.0/me/drive/root/delta?$deltatoken=k01"));

        public Task<string?> GetDownloadUrlAsync(string accessToken, string itemId, CancellationToken ct = default)
            => Task.FromResult<string?>("https://dl.k01.example.com/x");

        public Task<string?> GetThumbnailUrlAsync(string accessToken, string itemId, string size, CancellationToken ct = default)
            => Task.FromResult<string?>("https://thumb.k01.example.com/medium");

        public Task<string?> GetPreviewUrlAsync(string accessToken, string itemId, CancellationToken ct = default)
            => Task.FromResult<string?>("https://preview.k01.example.com/embed");

        public Task<Pim.Module.Files.Providers.OneDriveSmallContent?> DownloadSmallAsync(string accessToken, string itemId, long maxBytes, CancellationToken ct = default)
            => Task.FromResult<Pim.Module.Files.Providers.OneDriveSmallContent?>(new Pim.Module.Files.Providers.OneDriveSmallContent("synthetic"u8.ToArray(), "text/plain"));

        public Task PutSmallContentAsync(string accessToken, string itemId, byte[] bytes, string contentType, CancellationToken ct = default) => Task.CompletedTask;

        public Task<string> PatchItemAsync(string accessToken, string itemId, string? newName, string? newParentId, CancellationToken ct = default)
            => Task.FromResult(itemId);

        public Task DeleteItemAsync(string accessToken, string itemId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<Pim.Module.Files.Providers.OneDriveShareLink> CreateShareLinkAsync(string accessToken, string itemId, Pim.Module.Files.Providers.OneDriveSharePermission permission, DateTimeOffset? expiration, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveShareLink("https://1drv.ms/view/" + itemId, "view", "perm-k01", expiration));

        public Task RevokeSharePermissionAsync(string accessToken, string itemId, string permissionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<Pim.Module.Files.Providers.OneDriveShareLink>> ListSharePermissionsAsync(string accessToken, string itemId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Pim.Module.Files.Providers.OneDriveShareLink>>([]);

        public Task<string> CreateFolderAsync(string accessToken, string folderPath, string name, CancellationToken ct = default)
            => Task.FromResult("k01-folder");

        public Task<Pim.Module.Files.Providers.OneDrivePathItem?> GetItemByPathAsync(string accessToken, string itemPath, CancellationToken ct = default)
            => Task.FromResult<Pim.Module.Files.Providers.OneDrivePathItem?>(null);

        public Task<Pim.Module.Files.Providers.OneDrivePathItem?> GetItemByIdAsync(string accessToken, string itemId, CancellationToken ct = default)
            => Task.FromResult<Pim.Module.Files.Providers.OneDrivePathItem?>(null);

        public Task<string> PutNewFileByPathAsync(string accessToken, string itemPath, byte[] bytes, string contentType, CancellationToken ct = default)
        {
            PutNewFileCalls.Add((accessToken, itemPath, bytes, contentType));
            return Task.FromResult("k01-cloud-item");
        }

        public Task<Pim.Module.Files.Providers.OneDriveUploadSession> CreateUploadSessionAsync(string accessToken, string itemPath, string fileName, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveUploadSession("https://upload.k01.example.com/session", DateTimeOffset.UtcNow.AddHours(1)));

        public Task<string?> GetItemWebUrlAsync(string accessToken, string itemId, CancellationToken ct = default)
            => Task.FromResult<string?>("https://onedrive.live.com/redir?resid=k01");
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }
    public void Dispose() { _factory.Dispose(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
