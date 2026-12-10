using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
using Xunit.Abstractions;

namespace Pim.UnitTests.Api;

public sealed class FileDirectoryIdentityE2ETests(ITestOutputHelper output)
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
        AssertPage(await ReadPage(client, legacy), selected.Id, 0);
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
        var stale = new FileItemEntity
        {
            ProviderId = disk, Path = "/selected/stale", Name = "stale", ExternalFileId = "stale-child",
            ParentExternalFileId = replacement.ExternalFileId, ItemType = "file"
        };
        db.Add(stale);
        await db.SaveChangesAsync();
        AssertPage(await ReadPage(client, guarded), selected.Id, 1, child.Id);
        await AssertError(await client.GetAsync(ListUrl(cloud.Id, selected.Path, selected.Id)), HttpStatusCode.NotFound, 5304);
        AssertPage(await ReadPage(client, ListUrl(cloud.Id, sibling.Path, sibling.Id)), sibling.Id, 0);

        var second = await CreateFolder(client, disk, "/selected/child-a");
        await AssertFilteredFolderMarkersAsync(client, selected, replacement, child, second, stale);
    }

    private async Task AssertFilteredFolderMarkersAsync(HttpClient client, FileItemDto selected, FileItemDto replacement,
        FileItemDto child, FileItemDto second, FileItemEntity stale)
    {
        var legacy = ListUrl(selected.ProviderId, selected.Path);
        var guarded = ListUrl(selected.ProviderId, selected.Path, selected.Id);
        var firstChild = (child.Id, selected.ExternalFileId, child.Path);
        var secondChild = (second.Id, selected.ExternalFileId, second.Path);
        var wrongParent = (stale.Id, replacement.ExternalFileId, stale.Path);
        var markers = new List<(string Request, Guid? Expected, Guid? Actual)>();

        async Task Check(string route, string query, int number, Guid? marker, int count,
            params (Guid Id, string? Parent, string Path)[] members)
        {
            var request = $"{route}&q={query}&sort=name&order=asc&page={number}&pageSize=1";
            var page = await ReadPage(client, request);
            Assert.Equal((number, 1), (page.Page, page.PageSize));
            Assert.Equal(count, page.TotalCount);
            Assert.Equal(count, page.TotalPages); // One member per page.
            Assert.All(page.Items, item => Assert.Equal(selected.ProviderId, item.ProviderId));
            Assert.Equal(members, page.Items.Select(item => (item.Id, item.ParentExternalFileId, item.Path)));
            var rows = string.Join(", ", page.Items.Select(item => $"{item.Id} (parent {item.ParentExternalFileId})"));
            output.WriteLine($"{request} -> folderId={page.FolderId}, count={page.TotalCount}, rows=[{rows}]");
            markers.Add((request, marker, page.FolderId));
        }

        // The same unchanged index drives every request below.
        await Check(guarded, "stale", 1, selected.Id, 0);
        await Check(legacy, "stale", 1, null, 1, wrongParent);
        // "a" matches child-a and stale. Page 1 alone contains only a genuine child.
        await Check(legacy, "a", 1, null, 2, secondChild);
        await Check(legacy, "a", 2, null, 2, wrongParent);
        await Check(legacy, "a", 3, null, 2);
        await Check(guarded, "a", 1, selected.Id, 1, secondChild);
        await Check(guarded, "a", 2, selected.Id, 1);
        // Excluding the stale file by name or type makes the whole matching set attributable.
        await Check(legacy, "child", 1, selected.Id, 2, firstChild);
        await Check(legacy, "child", 2, selected.Id, 2, secondChild);
        await Check(legacy + "&type=folder", "a", 1, selected.Id, 1, secondChild);
        await Check(legacy, "absent", 1, selected.Id, 0);
        Assert.All(markers, m => Assert.Equal(m.Expected, m.Actual));
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task ReplacingFolderBetweenReadsCannotReturnAnEmptyPageForTheOriginalFolder()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("k03_folder_page");
        var root = Directory.CreateTempSubdirectory("k03-folder-page-");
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
                        services.AddSingleton<DirectoryReads>();
                        services.AddDbContext<PimDbContext>((sp, options) => options
                            .UseNpgsql(database.ConnectionString, pg => pg.EnableRetryOnFailure(3))
                            .AddInterceptors(sp.GetRequiredService<DirectoryReads>()));
                    });
            });
            var owner = await AuthRegistrationTestHost.InitializeFirstAdminAndLoginAsync(factory, "snapshot-owner");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var disk = await LocalSource(client);
            var f = await CreateFolder(client, disk, "/selected");
            var g = await CreateFolder(client, disk, "/standby");
            var child = await CreateFolder(client, disk, "/selected/member");
            var url = ListUrl(disk, "/selected", f.Id);
            var reads = factory.Services.GetRequiredService<DirectoryReads>();
            var boundaries = 0;
            reads.AfterRead = () => { boundaries++; return Task.CompletedTask; };
            var before = await ReadPage(client, url);
            reads.AfterRead = null;
            Assert.Equal(child.Id, Assert.Single(before.Items).Id);
            Assert.Equal(1, before.TotalCount);
            Assert.True(boundaries > 0, "The guarded request must reach the isolated file database.");

            // Swap after each observed file-data statement, including the identity read.
            // A single-statement implementation has one boundary; a separate COUNT is optional.
            for (var boundary = 1; boundary <= boundaries; boundary++)
            {
                var observed = 0;
                var committed = false;
                reads.AfterRead = async () =>
                {
                    if (++observed != boundary) return;
                    await Rename(client, f.Id, "away");
                    await Rename(client, g.Id, "selected");
                    committed = true;
                };
                using var response = await client.GetAsync(url);
                reads.AfterRead = null;
                Assert.True(committed, $"The writer did not replace F at read {boundary} of {boundaries}.");
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    await AssertError(response, HttpStatusCode.Conflict, 40901);
                    output.WriteLine($"read={boundary}/{boundaries} expected={f.Id} conflict=409/40901");
                }
                else
                {
                    var page = (await Data<ObservedListing>(response)).Result;
                    output.WriteLine($"read={boundary}/{boundaries} expected={f.Id} folder={page.FolderId} count={page.TotalCount} rows={page.Items.Count}");
                    AssertPage(page, f.Id, 1, child.Id);
                    var member = Assert.Single(page.Items);
                    Assert.Equal((disk, f.ExternalFileId, "/selected/member"), (member.ProviderId, member.ParentExternalFileId, member.Path));
                }
                await AssertError(await client.GetAsync(url), HttpStatusCode.Conflict, 40901);
                AssertPage(await ReadPage(client, ListUrl(disk, "/selected", g.Id)), g.Id, 0);
                await Rename(client, g.Id, "standby");
                await Rename(client, f.Id, "selected");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class DirectoryReads(IHttpContextAccessor http) : DbCommandInterceptor
    {
        public Func<Task>? AfterRead { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (http.HttpContext?.Request.Path == "/api/v1/files/items"
                && command.CommandText.Contains("file_items", StringComparison.Ordinal)
                && AfterRead is { } observe)
                await observe();
            return result;
        }
    }

    private sealed record ObservedListing(ObservedPage Result);
    private sealed record ObservedPage(Guid? FolderId, int Page, int PageSize, int TotalCount, int TotalPages,
        IReadOnlyList<FileItemDto> Items);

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
