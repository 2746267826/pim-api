using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
    /// 确定性编排（真实 PostgreSQL 宿主）：陷阱拦截器在治愈的「无默认」存在性查询返回后
    /// 冻结其 DbContext（HealPaused），主线程在此窗口内以 HTTP 完成显式 POST 云盘默认并提交，
    /// 再放行治愈继续写入：修复前治愈不取锁，窗口内读到无默认、放行后仍把旧内置行写为默认
    /// → 双默认 → RED；修复后治愈的一切查询都在同用户 advisory lock 事务内，此时 HTTP
    /// 显式设默认无法先于治愈在锁外提交（它等同一把锁），放行后治愈在锁内重读：显式默认已提交则跳过，未提交则先行治愈、随后显式
    /// 默认覆盖为云盘，最终恰一默认且为显式云盘。锁键由测试按与产品一致的派生公式本地
    /// 计算，不依赖产品公开成员——修复前代码上不存在该成员，本例要在旧基线上编译成立并
    /// 业务 RED（双默认），而非编译失败冒充 RED。无库环境显式 Skip；串行旧行场景由上一
    /// 例覆盖，此例只测交错窗口。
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
        var healGate = new HealPauseGate();
        using var factory = CreateRealDbFactory(temp.ConnectionString, root, graph, healGate);
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-atomic-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            // 与产品修复后派生一致的同用户 advisory lock 键：UserSessionLock.KeyFor
            //（高低 64 位异或、满 128 位熵、跨进程稳定）。外锁须与产品同键，本例直接
            // 引用该既有原语（基线代码已有此原语，不构成产品新成员依赖），
            // 修复前三条交错据此在旧基线成立并跑出业务 RED。
            var key = Pim.Infrastructure.Auth.UserSessionLock.KeyFor(owner.UserId);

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
            //    注意：冻结门此刻未武装，下方播种的任何「有无默认」EXISTS 查询都不会被冻结。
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

            // 2) 确定性交错：外锁连接先取同用户 advisory lock（与治愈/显式设默认同键，
            //    本地派生），持有期间启动 heal 与 HTTP 显式 POST；冻结门在 heal 的
            //    「无默认」存在性查询返回后、写回前信号并冻结（HealPaused）。
            //    修复前 heal 不取锁：门信号出现即 heal 已读到无默认；等 HTTP POST 先行
            //    提交显式默认后才放行 heal，它把旧内置行也写为默认 → 双默认（RED）。
            //    修复后 heal 的检查与写入都在同键 advisory lock 事务内：它在外锁上
            //    阻塞（pg_locks 未授予条目可观察，与 AuthSessionRaceRealDbTests 同款
            //    信号），外锁释放后在锁内重读——显式默认已提交则跳过，未提交则先行
            //    治愈、随后被显式默认在同键锁内覆盖；两种完成序都恰一默认（云盘）。
            healGate.Arm();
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
            var postTask = Task.Run(() => client.PostAsync($"/api/v1/files/providers/{cloudId}/default", null));
            try
            {
                // 等待交错窗口成立的可观察信号（任一）：冻结门暂停信号（修复前 heal 路径）、
                // pg_locks 里 heal 阻塞在同键 advisory lock 上（修复后 heal 路径）。
                // 不把「POST 已完成」当信号：若 heal 还没读到无默认就放行，窗口不成立。
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                var windowEstablished = false;
                var lastPgLocks = false;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (healGate.Paused.IsCompleted)
                    {
                        windowEstablished = true;
                        break;
                    }
                    lastPgLocks = await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250));
                    if (lastPgLocks)
                    {
                        windowEstablished = true;
                        break;
                    }
                }
                Assert.True(windowEstablished,
                    $"heal 未在预期窗口停在无默认检查之后（门信号={healGate.Paused.IsCompleted}，pg_locks 阻塞信号={lastPgLocks}），交错未建立");

                // heal 已停在「检查后、写回前」或阻塞在同键锁上。给 HTTP 显式默认一个
                // 先行提交的机会：修复前 POST 不取锁会完成提交（随后放行 heal 必然双默认）；
                // 修复后 heal 已阻塞在同键锁上、pg_locks 立刻可见等待者，短路释放外锁，
                // heal 在锁内收口后 POST 再覆盖为云盘。上限 30 秒防失控。
                var postWaitDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                while (!postTask.IsCompleted && DateTimeOffset.UtcNow < postWaitDeadline)
                {
                    if (await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250)))
                        break;
                }
                var postDoneBeforeRelease = postTask.IsCompleted;
                await lockTx.CommitAsync();
                healGate.ReleaseHeal();

                HttpResponseMessage setDefault;
                if (postDoneBeforeRelease)
                {
                    setDefault = await postTask;
                }
                else
                {
                    await healTask;
                    setDefault = await postTask;
                }
                await healTask;
                Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
            }
            finally
            {
                healGate.ReleaseHeal();
                healGate.Disarm();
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

    /// <summary>
    /// WO-K01 #679 合后跟进（评审 6312405692 Important 1，重绑交错）：同账号重绑补位
    /// 在锁外写默认可与锁内显式默认交错成双默认。
    /// 入场：local=false、已连接 cloud=false、无默认。请求 A=同账号再绑定一轮并轮询状态：
    /// MarkConnectedAsync 读到无默认（AnyAsync 带 Id != 排除自身）后被冻结门暂停，
    /// 尚未把复用行写回为默认。请求 B=HTTP POST local/default 先行提交（local=true）。
    /// 放行 A 后：修复前 A 把复用云盘行写为默认 → 双默认（RED）；修复后重绑补位
    /// 在同键锁内重读，B 已提交则跳过提升（恰一默认 local），GET 与落点查 local。
    /// 外锁与窗口信号同断开例：门的或 pg_locks 等待者任一成立即窗口建立。
    /// </summary>
    [SkippableFact]
    public async Task RebindPromotion_InterleavedWithExplicitLocalDefault_KeepsSingleExplicitDefault()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("k01_rebind");
        await temp.MigrateAsync();
        var graph = new SyntheticGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-rebind-http", Guid.NewGuid().ToString("N"));
        var healGate = new HealPauseGate();
        using var factory = CreateRealDbFactory(temp.ConnectionString, root, graph, healGate);
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-rebind-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var key = Pim.Infrastructure.Auth.UserSessionLock.KeyFor(owner.UserId);

            var initial = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            var builtinId = Assert.Single(initial, p => p.Provider == "local").Id;
            var start1 = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            var cloudId = start1.ProviderId;
            Assert.Equal("connected", (await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudId}/binding-status"))).Status);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var c = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == cloudId);
                c.IsDefault = false; c.UpdatedAt = DateTimeOffset.UtcNow;
                var l = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == builtinId);
                l.IsDefault = false; l.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            // 第二轮同账号绑定：新建 pending 行，轮询时走重绑复用分支。
            var start2 = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));

            healGate.Arm(FreezeMode.RebindExistence);
            await using var lockConnection = new NpgsqlConnection(temp.ConnectionString);
            await lockConnection.OpenAsync();
            await using var lockTx = await lockConnection.BeginTransactionAsync();
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", lockConnection, lockTx))
            {
                lockCmd.Parameters.AddWithValue("key", key);
                await lockCmd.ExecuteNonQueryAsync();
            }
            var rebindTask = Task.Run(() => client.GetAsync($"/api/v1/files/providers/{start2.ProviderId}/binding-status"));
            var postTask = Task.Run(() => client.PostAsync($"/api/v1/files/providers/{builtinId}/default", null));
            try
            {
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                var windowEstablished = false;
                var lastPgLocks = false;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (healGate.Paused.IsCompleted) { windowEstablished = true; break; }
                    lastPgLocks = await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250));
                    if (lastPgLocks) { windowEstablished = true; break; }
                }
                Assert.True(windowEstablished,
                    $"重绑交错窗口未建立（门信号={healGate.Paused.IsCompleted}，pg_locks={lastPgLocks}，最近存在性SQL={healGate.LastExistenceSql}）");

                var postWaitDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                while (!postTask.IsCompleted && DateTimeOffset.UtcNow < postWaitDeadline)
                {
                    if (await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250)))
                        break;
                }
                var postDoneBeforeRelease = postTask.IsCompleted;
                await lockTx.CommitAsync();
                healGate.ReleaseHeal();

                HttpResponseMessage setDefault;
                if (postDoneBeforeRelease)
                {
                    setDefault = await postTask;
                }
                else
                {
                    await rebindTask;
                    setDefault = await postTask;
                }
                await rebindTask;
                Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
            }
            finally
            {
                healGate.ReleaseHeal();
                healGate.Disarm();
            }

            // 重绑复用同一云盘行（唯一键），不新增第二行；最终恰一默认且为显式 local。
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var cloudRows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId && r.Provider == "onedrive").ToListAsync();
                var cloud = Assert.Single(cloudRows);
                Assert.Equal(cloudId, cloud.Id);
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                var defaults = rows.Where(r => r.IsDefault).ToList();
                Assert.Single(defaults);
                Assert.Equal(builtinId, defaults[0].Id);
                Assert.False(cloud.IsDefault);
            }
            var listed = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Single(listed.Where(p => p.IsDefault));
            Assert.True(listed.Single(p => p.Id == builtinId).IsDefault);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// WO-K01 #681 返修（评审 6312907471 Important 1）：旧账户只有默认云盘 A 且尚无内置行时，
    /// 断开 A 必须在同一 DefaultLockKey 锁与同一事务内创建内置行（含根目录项）并持久化为唯一默认。
    /// 入场直种：只有已连接云盘 A 且 IsDefault=true，用户无任何 local 行；不预先 GET 创建内置行，
    /// 也不走合成绑定铸造（新绑定分支无默认时经 EnsureAsync 建内置行，会污染入场）。
    /// DELETE 断开 A 成功后先直读数据库，再核列表与附件落点：
    /// 修复前候选（连接云盘/已有 local 行）皆空仍成功并以零默认提交 → RED（新内置行与持久化默认皆缺失）；
    /// 修复后锁内无候选时按 BuiltinLocalAccount 现有规则在同锁同事务内建行并落默认。
    /// </summary>
    [SkippableFact]
    public async Task DisconnectOnlyDefaultCloud_WithoutBuiltinRow_CreatesBuiltinDefaultInLock()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("k01_disc_nolocal");
        await temp.MigrateAsync();
        var graph = new SyntheticGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-disc-nolocal-http", Guid.NewGuid().ToString("N"));
        var healGate = new HealPauseGate();
        using var factory = CreateRealDbFactory(temp.ConnectionString, root, graph, healGate);
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-discnolocal-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var builtinId = Pim.Module.Files.Providers.Local.LocalFileProvider.IdFor(owner.UserId);

            // 入场（直种，不经 GET/绑定）：唯一已连接默认云盘 A，用户无任何 local 行。
            var cloudId = Guid.NewGuid();
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                db.Set<FileProviderEntity>().Add(new FileProviderEntity
                {
                    Id = cloudId, UserId = owner.UserId, Provider = "onedrive",
                    AccountId = "acc-k01", AccountName = "K01 User",
                    Status = "connected", IsDefault = true,
                });
                await db.SaveChangesAsync();
                var seeded = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.Single(seeded);
                Assert.Equal(cloudId, seeded[0].Id);
                Assert.Empty(seeded.Where(r => r.Provider == "local"));
            }

            // 断开唯一默认云盘；返回后立即直读库（不经 GET/附件治愈）。
            var disconnected = await client.DeleteAsync($"/api/v1/files/providers/{cloudId}");
            Assert.Equal(HttpStatusCode.OK, disconnected.StatusCode);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.DoesNotContain(rows, r => r.Id == cloudId);
                var locals = rows.Where(r => r.Provider == "local").ToList();
                var local = Assert.Single(locals);
                Assert.Equal(builtinId, local.Id);
                Assert.Equal("connected", local.Status);
                Assert.Equal("builtin", local.AccountId);
                var defaults = rows.Where(r => r.IsDefault).ToList();
                Assert.Single(defaults);
                Assert.Equal(builtinId, defaults[0].Id);
                var rootItem = await db.Set<FileItemEntity>().AsNoTracking()
                    .SingleAsync(i => i.ProviderId == builtinId);
                Assert.Equal(Pim.Module.Files.Providers.Local.LocalFileStore.RootId, rootItem.ExternalFileId);
                Assert.Equal("/", rootItem.Path);
                Assert.Equal("folder", rootItem.ItemType);
            }

            // 正式列表：新建内置为唯一默认；附件落点与持久化默认一致（进内置、Graph 零写入）。
            var listed = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Single(listed.Where(p => p.IsDefault));
            Assert.True(listed.Single(p => p.Id == builtinId).IsDefault);
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var stored = await store.StoreAsync(owner.UserId, "k01/disc-nolocal.txt", new MemoryStream("nolocal!"u8.ToArray()), "text/plain", 8);
                Assert.Equal(builtinId, stored.ProviderId);
                Assert.Equal("local", stored.ProviderKey);
                Assert.Empty(graph.PutNewFileCalls);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// WO-K01 #681 返修（评审 6313153744 Important 1）：断开补位的「无内置行」读数与
    /// 首次创建的 missing-row 入口必须共用同一 DefaultLockKey 用户锁域。确定性编排：
    /// 先暂停断开的 existingBuiltin 空查询返回后窗口，再让 GET 触发的 EnsureAsync
    /// 在锁外抢先提交同主键内置行与根目录；放行断开后，修复前重复插入会唯一键冲突
    /// 并使 DELETE 失败。断开返回后直读库断言 DELETE 成功、内置账户、根目录与唯一
    /// 持久化默认各恰一份；随后列表与附件落点复核为 local。无库环境显式跳过。
    /// </summary>
    [SkippableFact]
    public async Task DisconnectAndEnsure_FirstCreationRace_CommitsSingleBuiltinDefault()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("k01_disc_create_race");
        await temp.MigrateAsync();
        var graph = new SyntheticGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-disc-create-race", Guid.NewGuid().ToString("N"));
        var healGate = new HealPauseGate();
        using var factory = CreateRealDbFactory(temp.ConnectionString, root, graph, healGate);
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-create-race-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var builtinId = Pim.Module.Files.Providers.Local.LocalFileProvider.IdFor(owner.UserId);
            var key = Pim.Infrastructure.Auth.UserSessionLock.KeyFor(owner.UserId);

            var cloudId = Guid.NewGuid();
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                db.Set<FileProviderEntity>().Add(new FileProviderEntity
                {
                    Id = cloudId, UserId = owner.UserId, Provider = "onedrive",
                    AccountId = "acc-k01", AccountName = "K01 User",
                    Status = "connected", IsDefault = true,
                });
                await db.SaveChangesAsync();
                var seeded = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.Single(seeded);
                Assert.Equal(cloudId, seeded[0].Id);
                Assert.Empty(seeded.Where(r => r.Provider == "local"));
            }

            healGate.Arm(FreezeMode.DisconnectExistingBuiltin);
            var disconnectTask = Task.Run(() => client.DeleteAsync($"/api/v1/files/providers/{cloudId}"));
            Task? ensureTask = null;
            try
            {
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                while (!healGate.Paused.IsCompleted && DateTimeOffset.UtcNow < deadline)
                    await Task.Delay(50);
                Assert.True(healGate.Paused.IsCompleted, "断开的无内置行窗口未建立");

                // 断开已停在 existingBuiltin 空读后的写前窗口；先撤下冻结门，避免
                // EnsureAsync 自己的同表 SELECT LIMIT 误触同一暂停。
                healGate.Disarm();
                ensureTask = Task.Run(async () =>
                {
                    using var scope = factory.Services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                    await Pim.Module.Files.Services.BuiltinLocalAccount.EnsureAsync(db, owner.UserId, CancellationToken.None);
                });

                var ensureDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                var ensureEnteredWindow = false;
                var ensureBlockedOnLock = false;
                while (DateTimeOffset.UtcNow < ensureDeadline)
                {
                    if (ensureTask.IsCompleted)
                    {
                        ensureEnteredWindow = true;
                        break;
                    }
                    if (await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250)))
                    {
                        ensureEnteredWindow = true;
                        ensureBlockedOnLock = true;
                        break;
                    }
                }
                Assert.True(ensureEnteredWindow,
                    $"EnsureAsync 未进入断开窗口（完成={ensureTask.IsCompleted}，同键锁等待={ensureBlockedOnLock}）");
                if (ensureTask.IsCompleted) await ensureTask;
            }
            finally
            {
                healGate.ReleaseHeal();
                healGate.Disarm();
            }

            var disconnected = await disconnectTask;
            Assert.Equal(HttpStatusCode.OK, disconnected.StatusCode);
            if (ensureTask is not null) await ensureTask;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.DoesNotContain(rows, r => r.Id == cloudId);
                var locals = Assert.Single(rows, r => r.Provider == "local");
                Assert.Equal(builtinId, locals.Id);
                Assert.Equal("connected", locals.Status);
                Assert.Single(rows.Where(r => r.IsDefault));
                Assert.True(rows.Single(r => r.Id == builtinId).IsDefault);
                var rootItems = await db.Set<FileItemEntity>().AsNoTracking()
                    .Where(i => i.ProviderId == builtinId && i.ExternalFileId == Pim.Module.Files.Providers.Local.LocalFileStore.RootId)
                    .ToListAsync();
                Assert.Single(rootItems);
            }
            var listed = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Single(listed.Where(p => p.IsDefault));
            Assert.True(listed.Single(p => p.Id == builtinId).IsDefault);
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var stored = await store.StoreAsync(owner.UserId, "k01/create-race.txt", new MemoryStream("race!"u8.ToArray()), "text/plain", 5);
                Assert.Equal(builtinId, stored.ProviderId);
                Assert.Equal("local", stored.ProviderKey);
                Assert.Empty(graph.PutNewFileCalls);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// WO-K01 #680 合后跟进（评审 6312714069 Important 1）：断开唯一默认云盘后，
    /// 同锁同事务内须把已连接内置行持久化为默认，不得以零默认提交、靠后续 GET 治愈掩盖。
    /// 入场：local connected IsDefault=false，唯一已连接云盘 A 为默认，无其他已连接云盘。
    /// DELETE 断开 A 成功后**立即直读数据库**断言恰一持久化默认且为 local——
    /// 修复前候选（仅 Provider != local）为空即零默认提交 → RED；
    /// 修复后锁内按既有顺序选取：无其他已连接云盘时持久化 local 行。
    /// 直读断言在任何 GET / 附件写入之前，不触发治愈掩盖空窗。随后走正式列表与
    /// 附件落点复核 effectiveDefault 与持久化默认一致。
    /// </summary>
    [SkippableFact]
    public async Task DisconnectOnlyDefaultCloud_PersistsBuiltinAsDefault_WithoutGetHeal()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("k01_disc_fallback");
        await temp.MigrateAsync();
        var graph = new SyntheticGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-disc-fallback-http", Guid.NewGuid().ToString("N"));
        var healGate = new HealPauseGate();
        using var factory = CreateRealDbFactory(temp.ConnectionString, root, graph, healGate);
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-discfb-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);

            // 入场：内置盘（连接后清为非默认）+ 唯一默认云盘 A。
            var initial = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            var builtinId = Assert.Single(initial, p => p.Provider == "local").Id;
            Assert.True(initial.Single(p => p.Id == builtinId).IsDefault);
            var start = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            var cloudId = start.ProviderId;
            Assert.Equal("connected", (await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudId}/binding-status"))).Status);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var c = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == cloudId);
                c.IsDefault = true; c.UpdatedAt = DateTimeOffset.UtcNow;
                var l = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == builtinId);
                l.IsDefault = false; l.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                // 前置断言：入场形状成立（local 已连接非默认、云盘唯一默认）。
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.Equal("connected", rows.Single(r => r.Id == builtinId).Status);
                Assert.False(rows.Single(r => r.Id == builtinId).IsDefault);
                Assert.True(rows.Single(r => r.Id == cloudId).IsDefault);
                Assert.Single(rows.Where(r => r.IsDefault && r.Provider != "local"));
            }

            // 断开唯一默认云盘。断开返回后立即直读库，不经任何 GET/附件（不触发治愈）。
            var disconnected = await client.DeleteAsync($"/api/v1/files/providers/{cloudId}");
            Assert.Equal(HttpStatusCode.OK, disconnected.StatusCode);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.DoesNotContain(rows, r => r.Id == cloudId);
                var defaults = rows.Where(r => r.IsDefault).ToList();
                Assert.Single(defaults);
                Assert.Equal(builtinId, defaults[0].Id);
            }

            // 正式列表读回：内置为唯一默认（effectiveDefault 与持久化一致）。
            var listed = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Single(listed.Where(p => p.IsDefault));
            Assert.True(listed.Single(p => p.Id == builtinId).IsDefault);

            // 附件落点与持久化默认一致：进内置本地层，合成 Graph 零写入。
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<Pim.Core.Storage.IFileAttachmentStore>();
                var stored = await store.StoreAsync(owner.UserId, "k01/disc-fallback.txt", new MemoryStream("fallback"u8.ToArray()), "text/plain", 8);
                Assert.Equal(builtinId, stored.ProviderId);
                Assert.Equal("local", stored.ProviderKey);
                Assert.Empty(graph.PutNewFileCalls);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// WO-K01 #679 合后跟进（评审 6312405692 Important 1，断开交错）：断开默认云盘的补位
    /// 在锁外写默认可与锁内显式默认交错成双默认。
    /// 入场：cloudA 默认、local=false、cloudB 已连接 false。请求 A=DELETE 断开 cloudA：
    /// 删除已提交、补位选取（LIMIT）返回后被冻结门暂停（已选定 cloudB、尚未写回）。
    /// 请求 B=HTTP POST local/default 先行提交显式默认（local=true）。放行 A 后：
    /// 修复前 A 把 cloudB 写为默认 → 双默认（RED）；修复后断开全程在同键锁内，
    /// B 被串在 A 之后，A 先把 cloudB 补为唯一默认并提交，B 再覆盖为 local（恰一默认）。
    /// 外锁按修复前签名设计：修复前断开不取锁，故窗口内 B 可直接提交；
    /// 修复后断开持同键锁，B 阻塞在锁上，主线程观察到 pg_locks 等待者后短路放行。
    /// </summary>
    [SkippableFact]
    public async Task DisconnectPromotion_InterleavedWithExplicitLocalDefault_KeepsSingleExplicitDefault()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("k01_disconnect");
        await temp.MigrateAsync();
        var graph = new SyntheticGraphClient();
        var root = Path.Combine(Path.GetTempPath(), "pim-k01-disconnect-http", Guid.NewGuid().ToString("N"));
        var healGate = new HealPauseGate();
        using var factory = CreateRealDbFactory(temp.ConnectionString, root, graph, healGate);
        try
        {
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "k01-disconnect-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var key = Pim.Infrastructure.Auth.UserSessionLock.KeyFor(owner.UserId);

            var initial = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            var builtinId = Assert.Single(initial, p => p.Provider == "local").Id;
            var startA = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            var cloudAId = startA.ProviderId;
            Assert.Equal("connected", (await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudAId}/binding-status"))).Status);
            graph.MeAccountId = "acc-k01-b";
            var startB = await Data<ProviderBindingStartDto>(await client.PostAsJsonAsync("/api/v1/files/providers/onedrive", new { clientId = "cid-k01" }));
            var cloudBId = startB.ProviderId;
            Assert.Equal("connected", (await Data<ProviderBindingStatusDto>(await client.GetAsync($"/api/v1/files/providers/{cloudBId}/binding-status"))).Status);
            graph.MeAccountId = "acc-k01";
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var a = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == cloudAId);
                a.IsDefault = true; a.UpdatedAt = DateTimeOffset.UtcNow;
                var b = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == cloudBId);
                b.IsDefault = false; b.UpdatedAt = DateTimeOffset.UtcNow;
                var l = await db.Set<FileProviderEntity>().SingleAsync(r => r.Id == builtinId);
                l.IsDefault = false; l.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            healGate.Arm(FreezeMode.DisconnectPromotion);
            await using var lockConnection = new NpgsqlConnection(temp.ConnectionString);
            await lockConnection.OpenAsync();
            await using var lockTx = await lockConnection.BeginTransactionAsync();
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", lockConnection, lockTx))
            {
                lockCmd.Parameters.AddWithValue("key", key);
                await lockCmd.ExecuteNonQueryAsync();
            }
            var disconnectTask = Task.Run(() => client.DeleteAsync($"/api/v1/files/providers/{cloudAId}"));
            var postTask = Task.Run(() => client.PostAsync($"/api/v1/files/providers/{builtinId}/default", null));
            try
            {
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                var windowEstablished = false;
                var lastPgLocks = false;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (healGate.Paused.IsCompleted) { windowEstablished = true; break; }
                    lastPgLocks = await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250));
                    if (lastPgLocks) { windowEstablished = true; break; }
                }
                Assert.True(windowEstablished,
                    $"断开交错窗口未建立（门信号={healGate.Paused.IsCompleted}，pg_locks={lastPgLocks}，最近存在性SQL={healGate.LastExistenceSql}）");

                var postWaitDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
                while (!postTask.IsCompleted && DateTimeOffset.UtcNow < postWaitDeadline)
                {
                    if (await TryWaitForBlockedOnKeyAsync(temp.ConnectionString, key, TimeSpan.FromMilliseconds(250)))
                        break;
                }
                var postDoneBeforeRelease = postTask.IsCompleted;
                await lockTx.CommitAsync();
                healGate.ReleaseHeal();

                HttpResponseMessage setDefault;
                if (postDoneBeforeRelease)
                {
                    setDefault = await postTask;
                }
                else
                {
                    await disconnectTask;
                    setDefault = await postTask;
                }
                await disconnectTask;
                Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
            }
            finally
            {
                healGate.ReleaseHeal();
                healGate.Disarm();
            }

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                var rows = await db.Set<FileProviderEntity>().AsNoTracking()
                    .Where(r => r.UserId == owner.UserId).ToListAsync();
                Assert.DoesNotContain(rows, r => r.Id == cloudAId);
                var defaults = rows.Where(r => r.IsDefault).ToList();
                Assert.Single(defaults);
                Assert.Equal(builtinId, defaults[0].Id);
            }
            var listed = await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
            Assert.Single(listed.Where(p => p.IsDefault));
            Assert.True(listed.Single(p => p.Id == builtinId).IsDefault);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// 冻结门：命中 file_providers 上目标查询（签名见 <see cref="FreezeMode"/>）时，
    /// 在该查询已执行（ReaderExecuted）之后把当前 DbContext 冻结，直到主线程放行。
    /// 冻结发生在检查结果已返回、写入尚未发送的窗口——正是交错竞态窗口。
    /// 与 AuthSessionRaceRealDbTests 同款拦截器模式；Arm 之后只命中一次，Disarm 后不再触发。
    /// 三种签名分别对应治愈 AnyAsync、重绑 AnyAsync（带 Id != @id）、断开补位 LIMIT 选取；
    /// 武装前播种的查询不会被冻结。
    /// </summary>
    /// <summary>
    /// 真库宿主工厂：连接串切到迁移临时库，在现行已注册 DbContextOptions
    /// （EnableRetryOnFailure + UtcDateTimeOffsetParameterInterceptor）上叠加冻结门，
    /// 并替换为合成 Graph。抽出共用以便治愈/重绑/断开三条交错同口径装配。
    /// </summary>
    private static WebApplicationFactory<Program> CreateRealDbFactory(
        string connectionString, string root, SyntheticGraphClient graph, HealPauseGate healGate)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
            builder.UseSetting("ManagedStorage:Root", Path.Combine(root, "storage"));
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"));
            builder.ConfigureServices(services =>
            {
                var existingOptions = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                var registeredFactory = existingOptions?.ImplementationFactory;
                if (existingOptions is not null) services.Remove(existingOptions);
                services.AddDbContext<PimDbContext>((sp, options) =>
                {
                    IEnumerable<object> registeredInterceptors = [];
                    if (registeredFactory?.Invoke(sp) is DbContextOptions<PimDbContext> registered)
                    {
                        registeredInterceptors = registered.FindExtension<CoreOptionsExtension>()?.Interceptors
                            .Where(i => i.GetType().Assembly.GetName().Name == "Pim.Infrastructure")
                            .Cast<object>() ?? [];
                    }
                    options.UseNpgsql(connectionString, npgsql => npgsql.EnableRetryOnFailure(3))
                        .AddInterceptors(registeredInterceptors.Cast<IInterceptor>())
                        .AddInterceptors(healGate.Interceptor);
                });
                var graphDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(Pim.Module.Files.Providers.IOneDriveGraphClient));
                if (graphDescriptor is not null) services.Remove(graphDescriptor);
                services.AddScoped<Pim.Module.Files.Providers.IOneDriveGraphClient>(_ => graph);
            });
        });

    private enum FreezeMode
    {
        HealExistence,
        RebindExistence,
        DisconnectPromotion,
        DisconnectExistingBuiltin,
    }

    private sealed class HealPauseGate
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed = 0;
        private int _pausedOnce = 0;
        private int _mode = (int)FreezeMode.HealExistence;

        public HealPauseGate() => Interceptor = new HealPauseInterceptor(this);

        public DbCommandInterceptor Interceptor { get; }

        public Task Paused => _paused.Task;

        public void Arm(FreezeMode mode = FreezeMode.HealExistence)
        {
            Volatile.Write(ref _mode, (int)mode);
            Volatile.Write(ref _armed, 1);
        }

        public void Disarm() => Volatile.Write(ref _armed, 0);

        public void ReleaseHeal() => _release.TrySetResult();

        public async Task<bool> WaitForHealPauseAsync(TimeSpan timeout)
        {
            var done = await Task.WhenAny(_paused.Task, Task.Delay(timeout));
            return done == _paused.Task;
        }

        public FreezeMode Mode => (FreezeMode)Volatile.Read(ref _mode);

        private volatile string? _lastExistenceSql;

        public string? LastExistenceSql => _lastExistenceSql;

        public void ObserveExistenceSql(string sql) => _lastExistenceSql = sql;

        public async Task PauseOnceIfArmedAsync()
        {
            if (Volatile.Read(ref _armed) == 0) return;
            if (Interlocked.CompareExchange(ref _pausedOnce, 1, 0) != 0) return;
            _paused.TrySetResult();
            await _release.Task;
        }

        private sealed class HealPauseInterceptor(HealPauseGate owner) : DbCommandInterceptor
        {
            public override async ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
                CancellationToken cancellationToken = default)
            {
                if (IsHealExistenceQuery(command))
                    owner.ObserveExistenceSql(command.CommandText);
                var hit = owner.Mode switch
                {
                    FreezeMode.HealExistence => IsHealExistenceQuery(command) && !IsRebindExistenceQuery(command),
                    FreezeMode.RebindExistence => IsRebindExistenceQuery(command),
                    FreezeMode.DisconnectPromotion => IsDisconnectPromotionQuery(command),
                FreezeMode.DisconnectExistingBuiltin => IsDisconnectExistingBuiltinQuery(command),
                    _ => false,
                };
                if (hit)
                    await owner.PauseOnceIfArmedAsync();
                return result;
            }

            private static bool IsHealExistenceQuery(DbCommand command)
            {
                // 治愈「有无默认」的 AnyAsync 生成 SELECT EXISTS(SELECT 1 FROM file_providers ...)。
                // 必须以 EXISTS + SELECT 1 为签名：按 Id 取行的普通查询 SELECT 清单里也含
                // is_default/user_id，若只看列名会误命中「取既有内置行」那一步，冻结位置就
                // 错位到检查之前，窗口内显式默认会被 heal 的 AnyAsync 读到而假绿。
                var sql = command.CommandText;
                return sql.Contains("EXISTS", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("file_providers", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("is_default", StringComparison.OrdinalIgnoreCase);
            }

            private static bool IsRebindExistenceQuery(DbCommand command)
            {
                // 重绑补位：AnyAsync(UserId && IsDefault && Id != @id) 同样生成 EXISTS，
                // 但比治愈的 AnyAsync 多一个 Id 参数（治愈只有 userId/is_default 两参数）。
                // 不能靠谓词文本猜测：EF 对 != 的 SQL 形态随版本变（<> / NOT(=)），
                // 上一版以 "id <> " 为签名在真实 SQL 上未命中、整段不冻结造成假绿
                // （48964140847 重绑例修复前误绿）。改以参数个数为签名：重绑存在性
                // 查询恒有 3 个参数（userId、排除的 Id、is_default 字面量或参数随翻译，
                // 参数只多不少），治愈恒 2 个。两者同窗口内不会同时出现（治愈不在重绑路径）。
                var sql = command.CommandText;
                return IsHealExistenceQuery(command) && command.Parameters.Count >= 3;
            }

            private static bool IsDisconnectPromotionQuery(DbCommand command)
            {
                // 断开补位：FirstOrDefaultAsync(connected && Provider != local).OrderBy(CreatedAt)
                // 生成 SELECT ... FROM file_providers ... ORDER BY ... LIMIT 1。
                // 同窗口内 SetDefault 也查 file_providers，须排除 EXISTS 形态，只命中 LIMIT 选取。
                var sql = command.CommandText;
                return sql.Contains("file_providers", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)
                    && !sql.Contains("EXISTS", StringComparison.OrdinalIgnoreCase);
            }

            private static bool IsDisconnectExistingBuiltinQuery(DbCommand command)
            {
                // 直接命中断开新建分支的 SingleOrDefault(Id && UserId && Provider=local
                // && Status=connected)：SQL 含 file_providers/id/provider/status，参数数量
                // 为 4。EnsureAsync 缺失行读取只有 Id/UserId 两参数，不会误触。
                var sql = command.CommandText;
                return sql.Contains("file_providers", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("id", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("user_id", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("provider", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("status", StringComparison.OrdinalIgnoreCase)
                    && command.Parameters.Count >= 4;
            }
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

        public string MeAccountId { get; set; } = "acc-k01";

        public Task<Pim.Module.Files.Providers.OneDriveAccountInfo> GetMeAsync(string accessToken, CancellationToken ct = default)
            => Task.FromResult(new Pim.Module.Files.Providers.OneDriveAccountInfo(MeAccountId, "K01 User"));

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

    /// <summary>
    /// 等到「确实有请求阻塞在指定 advisory lock 上」再返回（pg_locks 未授予条目）。
    /// 与 AuthSessionRaceRealDbTests 同款精确匹配：本库 + classid/objid 无符号拆分，
    /// 避免同实例上其它测试的等待者把信号提前放行。不靠固定延迟猜窗口。
    /// </summary>
    private static async Task<bool> TryWaitForBlockedOnKeyAsync(string connectionString, long key, TimeSpan timeout)
    {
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
            var unsigned = (ulong)key;
            command.Parameters.AddWithValue("high", (long)(unsigned >> 32));
            command.Parameters.AddWithValue("low", (long)(unsigned & 0xFFFFFFFFUL));
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) > 0) return true;
            await Task.Delay(50);
        }
        return false;
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }
    public void Dispose() { _factory.Dispose(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
