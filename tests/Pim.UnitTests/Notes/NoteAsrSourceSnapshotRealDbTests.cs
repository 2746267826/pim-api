using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.UnitTests.Api;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notes;

[Trait("DataSource", "RealDb")]
public sealed class NoteAsrSourceSnapshotRealDbTests
{
    [SkippableFact]
    public async Task SourcePagesBindTheOwnerAndEffectiveFilterAndKeepTheDerivedResponseShape()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_asr_sources");
        await database.MigrateAsync();
        var root = Directory.CreateTempSubdirectory("pim-asr-sources-");
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                builder.UseEnvironment("Test")
                    .UseSetting("DisableHangfire", "true")
                    .UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString)
                    .UseSetting("NativeNotes:StorageRoot", Path.Combine(root.FullName, "materials"))
                    .UseSetting("ManagedStorage:Root", Path.Combine(root.FullName, "binary"))
                    .UseSetting("DataProtection:KeysPath", Path.Combine(root.FullName, "keys")));
            var alice = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "snapshot-alice");
            var bob = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "snapshot-bob");
            using var client = AuthRegistrationTestHost.Authed(factory, alice.AccessToken);
            using var other = AuthRegistrationTestHost.Authed(factory, bob.AccessToken);
            const string route = "/api/v1/native-notes/asr-tasks/sources";
            static async Task<NoteAsrSourcesSnapshotDto> Read(HttpClient client, string query = "") =>
                (await client.GetFromJsonAsync<ApiResponse<NoteAsrSourcesSnapshotDto>>(route + query))!.Data!;

            var empty = await Read(client);
            Assert.False(string.IsNullOrWhiteSpace(empty.SnapshotId));
            Assert.Equal(empty.SnapshotId, (await Read(client, "?includeUploading=false")).SnapshotId);
            Assert.NotEqual(empty.SnapshotId, (await Read(client, "?includeUploading=true")).SnapshotId);
            Assert.NotEqual(empty.SnapshotId, (await Read(other)).SnapshotId);

            var versions = new List<Guid>();
            for (var i = 0; i < 2; i++)
            {
                var fixture = NoteMaterialUploadStoreTests.Fixture.Create(Array.Empty<int>());
                using var response = await client.PostAsJsonAsync("/api/v1/native-notes/versions", fixture.Request);
                response.EnsureSuccessStatusCode();
                versions.Add(fixture.Request.VersionId);
            }
            var first = await Read(client, "?offset=0&limit=1&includeUploading=true");
            var last = await Read(client, "?offset=1&limit=50&includeUploading=true");
            Assert.Equal(2, first.Total);
            Assert.Equal(first.SnapshotId, last.SnapshotId);
            var rows = new[] { Assert.Single(first.Items), Assert.Single(last.Items) };
            Assert.Equal(versions.Order(), rows.Select(i => i.VersionId).Order());
            Assert.All(rows, i => Assert.Equal("Uploading", i.Phase));
            Assert.Equal(empty.SnapshotId, (await Read(client)).SnapshotId);

            var legacy = await client.GetFromJsonAsync<ApiResponse<NoteAsrSourcesDto>>(route + "?includeUploading=true");
            Assert.Equal(rows, legacy!.Data!.Items);
            var derived = await client.GetFromJsonAsync<JsonElement>("/api/v1/native-notes/derived-tasks/sources");
            Assert.Equal(new[] { "code", "data", "message", "timestamp" },
                derived.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(new[] { "items", "offset", "total" },
                derived.GetProperty("data").EnumerateObject().Select(p => p.Name).Order());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
