using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Api.DTOs;
using Pim.Api.Endpoints;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.UnitTests.Api;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notes;

[Trait("DataSource", "RealDb")]
public sealed class NoteMaterialRecycleRealDbTests
{
    private const string Notes = "/api/v1/native-notes";
    private const string Bin = "/api/v1/recycle-bin";

    [SkippableFact]
    public async Task FirstUploadsCanBeRestoredForManualCompletionOrPurgedThroughTheUnifiedBin()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_note_upload_recycle");
        await database.MigrateAsync();
        var root = Directory.CreateTempSubdirectory("pim-note-upload-recycle-");
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                builder.UseEnvironment("Test")
                    .UseSetting("DisableHangfire", "true")
                    .UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString)
                    .UseSetting("NativeNotes:StorageRoot", Path.Combine(root.FullName, "materials"))
                    .UseSetting("ManagedStorage:Root", Path.Combine(root.FullName, "binary"))
                    .UseSetting("DataProtection:KeysPath", Path.Combine(root.FullName, "keys")));
            var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "note-upload-recycle");
            using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
            var retained = NoteMaterialUploadStoreTests.Fixture.Create();
            var removed = NoteMaterialUploadStoreTests.Fixture.Create();
            foreach (var fixture in new[] { retained, removed })
            {
                var upload = await ReadAsync<NoteMaterialUploadDto>(
                    await client.PostAsJsonAsync($"{Notes}/versions", fixture.Request));
                await UploadFileAsync(client, fixture, upload.Files[0]);
                var deleted = await ReadAsync<NativeNoteDeletedItem>(
                    await client.DeleteAsync($"{Notes}/{upload.NoteId}"));
                Assert.Equal(upload.VersionId, deleted.CurrentVersionId);
                Assert.Equal("研究方法", deleted.Title);
            }

            var page = await ReadAsync<UnifiedRecycleBinPageDto>(await client.GetAsync($"{Bin}?domain=notes"));
            Assert.Equal(2, page.TotalCount);
            var item = Assert.Single(page.Items, row => row.Id == retained.Request.NoteId);
            Assert.Equal("研究方法", item.Title);
            Assert.NotNull(item.Revision);
            var versionUrl = $"{Notes}/versions/{retained.Request.VersionId}";
            var readOnly = await ReadAsync<NoteMaterialVersionDto>(await client.GetAsync(versionUrl));
            Assert.Equal(retained.Request.InputJson, readOnly.InputJson);
            Assert.Equal("Uploading", readOnly.Upload.Phase);
            Assert.Null(readOnly.Upload.CurrentVersionId);
            Assert.Equal(new[] { 0 }, readOnly.Upload.Files[0].UploadedParts);
            Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(versionUrl)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"{versionUrl}/complete", null)).StatusCode);

            var restore = new UnifiedRecycleBinRestoreRequest(
                [new UnifiedRecycleBinRestoreItem(item.Domain, item.Type, item.Id, item.Revision, Guid.NewGuid())]);
            var receipt = await ReadAsync<UnifiedRecycleBinRestoreResponse>(
                await client.PostAsJsonAsync($"{Bin}/restore", restore));
            var result = Assert.Single(receipt.Results);
            Assert.Equal("succeeded", result.Status);
            Assert.Contains("手动继续上传", result.Message);
            var replay = await ReadAsync<UnifiedRecycleBinRestoreResponse>(
                await client.PostAsJsonAsync($"{Bin}/restore", restore));
            Assert.True(Assert.Single(replay.Results).Replayed);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Notes}/{item.Id}/current")).StatusCode);
            var processing = factory.Services.GetRequiredService<NoteProcessingStore>();
            await AssertNoAutomaticProcessingAsync(processing, owner.UserId, item.Id);

            var resumed = await ReadAsync<NoteMaterialUploadDto>(
                await client.PostAsJsonAsync($"{Notes}/versions", retained.Request));
            Assert.Equal("Uploading", resumed.Phase);
            Assert.Null(resumed.CurrentVersionId);
            Assert.Equal(new[] { 0 }, resumed.Files[0].UploadedParts);
            foreach (var file in resumed.Files.Where(file => file.UploadedParts.Count == 0))
                await UploadFileAsync(client, retained, file);
            var completed = await ReadAsync<NoteMaterialUploadDto>(await client.PostAsync($"{versionUrl}/complete", null));
            Assert.Equal("Uploaded", completed.Phase);
            Assert.True(completed.IsCurrent);
            await AssertNoAutomaticProcessingAsync(processing, owner.UserId, item.Id);
            Assert.Equal(retained.Content[0], await client.GetByteArrayAsync($"{versionUrl}/files/0"));

            var target = Assert.Single(page.Items, row => row.Id == removed.Request.NoteId);
            var purge = new RecycleBinPurgeRequest(
                [new RecycleBinItemRef(RecycleBinDomains.Note, target.Id, target.ExpectedDeletedAt!.Value)], Guid.NewGuid());
            var purged = await ReadAsync<RecycleBinBatchReceiptDto>(await client.PostAsJsonAsync($"{Bin}/purge", purge));
            Assert.Equal(1, purged.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound,
                (await client.GetAsync($"{Notes}/versions/{removed.Request.VersionId}")).StatusCode);
            Assert.Empty(await processing.ListForNoteAsync(owner.UserId, target.Id, default));
            Assert.Empty((await ReadAsync<UnifiedRecycleBinPageDto>(await client.GetAsync($"{Bin}?domain=notes"))).Items);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task AssertNoAutomaticProcessingAsync(NoteProcessingStore processing, Guid owner, Guid noteId)
    {
        var records = await processing.ListForNoteAsync(owner, noteId, default);
        Assert.DoesNotContain(records, state => state.AutoStarted || state.AsrTaskId.HasValue || state.DerivedTaskId.HasValue);
    }

    private static async Task UploadFileAsync(HttpClient client, NoteMaterialUploadStoreTests.Fixture fixture,
        NoteMaterialUploadFileDto file)
    {
        Assert.Equal(1, file.PartCount);
        using var content = new ByteArrayContent(fixture.Content[file.Index]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await client.PutAsync(
            $"{Notes}/versions/{fixture.Request.VersionId}/files/{file.Index}/parts/0?sha256={file.Sha256}", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var envelope = await response.Content.ReadFromJsonAsync<ApiResponse<T>>();
            Assert.Equal(0, envelope!.Code);
            return envelope.Data!;
        }
    }
}
