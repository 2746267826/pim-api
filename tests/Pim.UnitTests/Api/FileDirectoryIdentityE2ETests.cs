using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Pim.Module.Files.DTOs;
using Pim.Module.Files.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

public sealed class FileDirectoryIdentityE2ETests
{
    [Fact]
    public async Task EmptyReplacementConflictsUntilTheSelectedFolderReturns()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("folder-identity"),
            configure: builder => builder.UseEnvironment("Test"));
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "folder-owner");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "folder-other");
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        using var stranger = AuthRegistrationTestHost.Authed(factory, other.AccessToken);
        var disk = await LocalSource(client);
        var selected = await CreateFolder(client, disk, "/selected");
        var guarded = ListUrl(disk, selected.Path, selected.Id);
        var legacy = ListUrl(disk, selected.Path);
        var empty = await ReadPage(client, guarded);

        await Rename(client, selected.Id, "away");
        using var missing = await client.GetAsync(guarded);
        var replacement = await CreateFolder(client, disk, selected.Path);
        await AssertError(await client.GetAsync(guarded), HttpStatusCode.Conflict, 40901);
        await AssertError(missing, HttpStatusCode.NotFound, 5304);
        AssertPage(empty, selected.Id, 0);
        AssertPage(await ReadPage(client, ListUrl(disk, selected.Path, replacement.Id)), replacement.Id, 0);
        AssertPage(await ReadPage(client, legacy), replacement.Id, 0);

        await Rename(client, replacement.Id, "replacement");
        await Rename(client, selected.Id, "selected");
        AssertPage(await ReadPage(client, guarded), selected.Id, 0);
        var child = await CreateFolder(client, disk, "/selected/child");
        var first = await ReadPage(client, guarded);
        AssertPage(first, selected.Id, 1, child.Id);
        Assert.Equal(selected.ExternalFileId, first.Items[0].ParentExternalFileId);
        AssertPage(await ReadPage(client, guarded + "&page=2&pageSize=1"), selected.Id, 1);
        AssertPage(await ReadPage(client, legacy), selected.Id, 1, child.Id);
        AssertPage(await ReadPage(client, ListUrl(disk, "/absent")), null, 0);

        await AssertError(await stranger.GetAsync(guarded), HttpStatusCode.BadRequest, 5320);
        var foreign = await CreateFolder(stranger, await LocalSource(stranger), selected.Path);
        await AssertError(await client.GetAsync(ListUrl(disk, selected.Path, foreign.Id)), HttpStatusCode.NotFound, 5304);
        await AssertError(await client.GetAsync(ListUrl(disk, selected.Path, Guid.NewGuid())), HttpStatusCode.NotFound, 5304);

        // A second connected source with the same user, path and provider-side ID.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var cloud = new FileProviderEntity { UserId = owner.UserId, Provider = "onedrive", AccountId = "synthetic", Status = "connected" };
        var sibling = new FileItemEntity
        {
            ProviderId = cloud.Id, ExternalFileId = selected.ExternalFileId, Name = selected.Name,
            Path = selected.Path, ItemType = "folder"
        };
        db.AddRange(cloud, sibling);
        await db.SaveChangesAsync();
        await AssertError(await client.GetAsync(ListUrl(cloud.Id, selected.Path, selected.Id)), HttpStatusCode.NotFound, 5304);
        AssertPage(await ReadPage(client, ListUrl(cloud.Id, sibling.Path, sibling.Id)), sibling.Id, 0);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task CountAndPageKeepTheSameFolderWhenAnotherRequestReplacesItAfterCounting()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("k03_folder_page");
        var root = Directory.CreateTempSubdirectory("k03-folder-page-");
        var afterCount = new AfterFileCount();
        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test")
                    .UseSetting("DisableHangfire", "true")
                    .UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString)
                    .UseSetting("Jwt:PrivateKeyPath", Path.Combine(root.FullName, "ephemeral.pem"))
                    .UseSetting("DataProtection:KeysPath", Path.Combine(root.FullName, "keys"))
                    .UseSetting("ManagedStorage:Root", Path.Combine(root.FullName, "files"))
                    .UseSetting("NativeNotes:StorageRoot", Path.Combine(root.FullName, "notes"))
                    .UseSetting("Auth:Setup:LogBootstrapToken", "false")
                    .ConfigureServices(services =>
                    {
                        services.RemoveAll<DbContextOptions<PimDbContext>>();
                        services.AddDbContext<PimDbContext>(options => options
                            .UseNpgsql(database.ConnectionString, pg => pg.EnableRetryOnFailure(3))
                            .AddInterceptors(afterCount));
                    });
            });
            var owner = await AuthRegistrationTestHost.InitializeFirstAdminAndLoginAsync(factory, "snapshot-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var disk = await LocalSource(client);
            var f = await CreateFolder(client, disk, "/selected");
            var g = await CreateFolder(client, disk, "/standby");
            var child = await CreateFolder(client, disk, "/selected/member");
            // A stale indexed path cannot make another folder's child a member of F.
            database.Db.Add(new FileItemEntity
            {
                ProviderId = disk, Path = "/selected/stale", Name = "stale", ExternalFileId = "stale-child",
                ParentExternalFileId = g.ExternalFileId, ItemType = "file"
            });
            await database.Db.SaveChangesAsync();

            afterCount.OnCount = async () =>
            {
                await Rename(client, f.Id, "away");
                await Rename(client, g.Id, "selected");
            };
            var url = ListUrl(disk, "/selected", f.Id);
            var page = await ReadPage(client, url);
            Assert.True(afterCount.Committed);
            AssertPage(page, f.Id, 1, child.Id);
            Assert.Equal(f.ExternalFileId, page.Items[0].ParentExternalFileId);
            await AssertError(await client.GetAsync(url), HttpStatusCode.Conflict, 40901);
            AssertPage(await ReadPage(client, ListUrl(disk, "/selected", g.Id)), g.Id, 0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class AfterFileCount : DbCommandInterceptor
    {
        public Func<Task>? OnCount;
        public bool Committed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("count(*)", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("file_items", StringComparison.Ordinal)
                && Interlocked.Exchange(ref OnCount, null) is { } change)
            {
                await change();
                Committed = true;
            }
            return result;
        }
    }

    private sealed record ObservedListing(ObservedPage Result);
    private sealed record ObservedPage(Guid? FolderId, int TotalCount, IReadOnlyList<FileItemDto> Items);

    private static async Task<Guid> LocalSource(HttpClient client) =>
        Assert.Single(await Data<List<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers")),
            p => p.Provider == "local").Id;

    private static async Task<FileItemDto> CreateFolder(HttpClient client, Guid source, string path) =>
        await Data<FileItemDto>(await client.PostAsJsonAsync("/api/v1/files/folders", new CreateFolderRequest(path, source)));

    private static async Task Rename(HttpClient client, Guid id, string name)
    {
        using var response = await client.PostAsJsonAsync($"/api/v1/files/items/{id}/rename", new RenameFileRequest(name));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string ListUrl(Guid source, string path, Guid? expected = null) =>
        $"/api/v1/files/items?providerId={source}&path={Uri.EscapeDataString(path)}"
        + (expected is null ? "" : $"&expectedFolderId={expected}");

    private static async Task<ObservedPage> ReadPage(HttpClient client, string url) =>
        (await Data<ObservedListing>(await client.GetAsync(url))).Result;

    private static void AssertPage(ObservedPage page, Guid? id, int count, params Guid[] members)
    {
        Assert.Equal(id, page.FolderId);
        Assert.Equal(count, page.TotalCount);
        Assert.Equal(members, page.Items.Select(item => item.Id));
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
        }
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, int code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, (await AuthRegistrationTestHost.ReadErrorAsync(response)).Code);
        }
    }
}
