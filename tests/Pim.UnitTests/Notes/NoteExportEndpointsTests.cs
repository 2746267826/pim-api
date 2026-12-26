using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Storage;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteExportEndpointsTests : IDisposable
{
    private const string Root = "/api/v1/native-notes";
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "pim-note-export-http",
        Guid.NewGuid().ToString("N"));
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory;

    public NoteExportEndpointsTests() => _factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("note-export"))
        .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
            .UseSetting("NativeNotes:StorageRoot", Path.Combine(_storage, "materials"))
            .UseSetting("ManagedStorage:Root", Path.Combine(_storage, "managed-storage"))
            .UseSetting("DataProtection:KeysPath", Path.Combine(_storage, "keys")));

    [Fact]
    public async Task OptionsAndDirectMarkdownZipArePrivateAndUnavailableSectionsStayUnavailable()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        await UploadAllAsync(fixture, owner.UserId);

        using var optionsResponse = await client.GetAsync(
            $"{Root}/{fixture.Request.NoteId}/exports/options");
        Assert.Equal(HttpStatusCode.OK, optionsResponse.StatusCode);
        Assert.Equal("private, no-store", optionsResponse.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", optionsResponse.Headers.GetValues("X-Content-Type-Options").Single());
        var options = (await optionsResponse.Content.ReadFromJsonAsync<ApiResponse<NoteExportOptionsDto>>())!.Data!;
        Assert.True(options.Sections.Single(section => section.Section == "original").Available);
        Assert.False(options.Sections.Single(section => section.Section == "summary").Available);
        Assert.Contains("尚未生成",
            options.Sections.Single(section => section.Section == "summary").UnavailableReason ?? string.Empty);

        using var exportResponse = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["original"], "markdown"));
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/zip", exportResponse.Content.Headers.ContentType!.MediaType);
        Assert.Equal("private, no-store", exportResponse.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", exportResponse.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains(fixture.Request.NoteId.ToString("N"),
            exportResponse.Content.Headers.ContentDisposition!.ToString(), StringComparison.Ordinal);
        var bytes = await exportResponse.Content.ReadAsByteArrayAsync();
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.Contains("document.md", archive.Entries.Select(entry => entry.FullName));
        Assert.Contains(archive.Entries, entry => entry.FullName.StartsWith("assets/", StringComparison.Ordinal));
        using var markdownStream = archive.GetEntry("document.md")!.Open();
        using var reader = new StreamReader(markdownStream, Encoding.UTF8);
        var markdown = await reader.ReadToEndAsync();
        Assert.Contains("保留全部课堂材料", markdown);
        Assert.Contains("![照片](assets/", markdown);

        using var unavailableResponse = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["summary"], "pdf"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unavailableResponse.StatusCode);
        Assert.Equal("private, no-store", unavailableResponse.Headers.CacheControl!.ToString());

        var binaries = _factory.Services.GetRequiredService<ManagedBinaryStore>();
        var photoPart = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("2/0")))
            .ToLowerInvariant();
        File.Delete(binaries.ObjectPath(owner.UserId, ManagedBinaryStore.NoteParts,
            fixture.Request.VersionId, photoPart));
        using var missingImageResponse = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["original"], "pdf"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingImageResponse.StatusCode);
        Assert.Equal("private, no-store", missingImageResponse.Headers.CacheControl!.ToString());
        var missingImage = await missingImageResponse.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.Contains("图片资源", missingImage?.Message ?? string.Empty);
    }

    [Fact]
    public async Task ExportEndpointsRequireAuthenticationAndKeepMissingNotesOwnerScoped()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-auth-owner-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-auth-other-" + Guid.NewGuid().ToString("N"));
        using var ownerClient = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        using var anonymous = _factory.CreateClient();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: Guid.NewGuid());
        await UploadAllAsync(fixture, owner.UserId);
        var noteId = fixture.Request.NoteId;

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"{Root}/{noteId}/exports/options")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync($"{Root}/{noteId}/exports",
                new NoteExportRequest(new string('a', 64), ["original"], "pdf"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await ownerClient.GetAsync($"{Root}/{noteId}/exports/options")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await ownerClient.GetAsync($"{Root}/{Guid.NewGuid()}/exports/options")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Root}/{noteId}/exports/options")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.PostAsJsonAsync($"{Root}/{noteId}/exports",
                new NoteExportRequest(new string('a', 64), ["original"], "pdf"))).StatusCode);

        using var invalidRequest = await ownerClient.PostAsJsonAsync(
            $"{Root}/{noteId}/exports",
            new NoteExportRequest(new string('a', 64), ["original", "original"], "pdf"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidRequest.StatusCode);
    }

    [Fact]
    public async Task InvalidImageBytesReturnUnprocessableEntityInsteadOfServerError()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-invalid-image-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(
            photoBytes: Encoding.UTF8.GetBytes("not a valid PNG"));
        await UploadAllAsync(fixture, owner.UserId);

        using var optionsResponse = await client.GetAsync(
            $"{Root}/{fixture.Request.NoteId}/exports/options");
        Assert.Equal(HttpStatusCode.OK, optionsResponse.StatusCode);
        var options = (await optionsResponse.Content
            .ReadFromJsonAsync<ApiResponse<NoteExportOptionsDto>>())!.Data!;

        using var exportResponse = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["original"], "pdf"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, exportResponse.StatusCode);
        Assert.Equal("private, no-store", exportResponse.Headers.CacheControl!.ToString());
        var error = await exportResponse.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.Equal(42202, error?.Code);
        Assert.Contains("图片资源无效", error?.Message ?? string.Empty);
    }

    [Fact]
    public async Task ExportUsesSelectedDerivedHeadsInsteadOfNewerCandidatesAndPreservesSectionOrder()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-head-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: Guid.NewGuid());
        await UploadAllAsync(fixture, owner.UserId);

        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var summary = await AddHeadAndCandidateAsync(store, owner.UserId, fixture.Request.NoteId,
            fixture.Request.VersionId, NoteDerivedArtifactKind.CompleteRecord,
            "已采用的总结", "待比较的新总结");
        var overview = await AddHeadAndCandidateAsync(store, owner.UserId, fixture.Request.NoteId,
            fixture.Request.VersionId, NoteDerivedArtifactKind.IndependentAnalysis,
            "已采用的概览", "待比较的新概览");

        using var optionsResponse = await client.GetAsync(
            $"{Root}/{fixture.Request.NoteId}/exports/options");
        var options = (await optionsResponse.Content.ReadFromJsonAsync<ApiResponse<NoteExportOptionsDto>>())!.Data!;
        Assert.Equal(summary.HeadVersionId,
            options.Sections.Single(section => section.Section == "summary").VersionId);
        Assert.Equal(overview.HeadVersionId,
            options.Sections.Single(section => section.Section == "overview").VersionId);

        using var response = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["overview", "summary"], "markdown"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var markdown = await response.Content.ReadAsStringAsync();
        Assert.Contains("已采用的总结", markdown);
        Assert.Contains("已采用的概览", markdown);
        Assert.DoesNotContain("待比较的新总结", markdown);
        Assert.DoesNotContain("待比较的新概览", markdown);
        Assert.True(markdown.IndexOf("## 总结", StringComparison.Ordinal) <
            markdown.IndexOf("## 概览", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OldMaterialDerivedHeadIsUnavailableForTheCurrentExportSnapshot()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-stale-head-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: Guid.NewGuid());
        await UploadAllAsync(fixture, owner.UserId);

        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        await AddHeadAndCandidateAsync(store, owner.UserId, fixture.Request.NoteId,
            Guid.NewGuid(), NoteDerivedArtifactKind.CompleteRecord,
            "基于旧材料的总结", "待比较的旧材料总结");

        using var optionsResponse = await client.GetAsync(
            $"{Root}/{fixture.Request.NoteId}/exports/options");
        Assert.Equal(HttpStatusCode.OK, optionsResponse.StatusCode);
        var options = (await optionsResponse.Content
            .ReadFromJsonAsync<ApiResponse<NoteExportOptionsDto>>())!.Data!;
        var summary = options.Sections.Single(section => section.Section == "summary");
        Assert.False(summary.Available);
        Assert.Contains("旧材料版本", summary.UnavailableReason ?? string.Empty);

        using var exportResponse = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["summary"], "markdown"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, exportResponse.StatusCode);
        var error = await exportResponse.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.Contains("旧材料版本", error?.Message ?? string.Empty);
        Assert.Equal("private, no-store", exportResponse.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task ExportReturnsConflictWhenTheOptionsSnapshotChangesBeforePost()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "export-snapshot-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: Guid.NewGuid());
        await UploadAllAsync(fixture, owner.UserId);

        using var optionsResponse = await client.GetAsync(
            $"{Root}/{fixture.Request.NoteId}/exports/options");
        var options = (await optionsResponse.Content
            .ReadFromJsonAsync<ApiResponse<NoteExportOptionsDto>>())!.Data!;

        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var summary = await store.EnsureArtifactAsync(owner.UserId, fixture.Request.NoteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var newVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(owner.UserId, summary.ArtifactId,
            DerivedDraft(newVersionId, NoteDerivedArtifactKind.CompleteRecord,
                fixture.Request.VersionId, "选项读取之后新增的总结版本"), default);
        var currentSummary = await store.GetArtifactAsync(owner.UserId, summary.ArtifactId, default);
        await store.SelectHeadAsync(owner.UserId, summary.ArtifactId,
            new(currentSummary.HeadRevision, newVersionId), default);

        using var exportResponse = await client.PostAsJsonAsync(
            $"{Root}/{fixture.Request.NoteId}/exports",
            new NoteExportRequest(options.SnapshotId, ["original"], "markdown"));
        Assert.Equal(HttpStatusCode.Conflict, exportResponse.StatusCode);
        Assert.Equal("private, no-store", exportResponse.Headers.CacheControl!.ToString());
        var error = await exportResponse.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.Contains("内容发生变化", error?.Message ?? string.Empty);
    }

    private static async Task<NoteDerivedArtifactState> AddHeadAndCandidateAsync(
        NoteDerivedStore store, Guid owner, Guid noteId, Guid sourceVersionId,
        NoteDerivedArtifactKind kind, string selectedContent, string candidateContent)
    {
        var artifact = await store.EnsureArtifactAsync(owner, noteId, kind, default);
        var selectedVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(owner, artifact.ArtifactId,
            DerivedDraft(selectedVersionId, kind, sourceVersionId, selectedContent + " 模型基线"), default);
        var selectedArtifact = await store.GetArtifactAsync(owner, artifact.ArtifactId, default);
        var selectedHead = await store.SelectHeadAsync(owner, artifact.ArtifactId,
            new(selectedArtifact.HeadRevision, selectedVersionId), default);
        await store.AppendManualAsync(owner, artifact.ArtifactId,
            new(Guid.NewGuid(), selectedHead.Revision, selectedHead.HeadVersionId, selectedContent), default);

        await store.AppendGeneratedAsync(owner, artifact.ArtifactId,
            DerivedDraft(Guid.NewGuid(), kind, sourceVersionId, candidateContent), default);
        return await store.GetArtifactAsync(owner, artifact.ArtifactId, default);
    }

    private static NoteDerivedVersionDraft DerivedDraft(Guid versionId, NoteDerivedArtifactKind kind,
        Guid sourceVersionId, string content) => new(
        versionId, kind, null, null, sourceVersionId, null, content, "input-sha", "manifest-sha",
        NoteDerivedLimits.PlanVersion, "prompt-v1", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "https://synthetic.invalid/v1/", new NoteDerivedCoverageDto(1, 0, 0, 1, 1, 1, 1, 1, 1, true, []));

    private async Task UploadAllAsync(NoteMaterialUploadStoreTests.Fixture fixture, Guid owner)
    {
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner, fixture.Request);
        for (var fileIndex = 0; fileIndex < fixture.Content.Count; fileIndex++)
        {
            var bytes = fixture.Content[fileIndex];
            for (var offset = 0; offset < bytes.Length; offset += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var chunk = bytes.AsSpan(offset,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset)).ToArray();
                var hash = Convert.ToHexString(SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(owner, fixture.Request.VersionId, fileIndex,
                    offset / NoteMaterialUploadOptions.PartSizeBytes, hash,
                    new MemoryStream(chunk, writable: false));
            }
        }
        await store.CompleteAsync(owner, fixture.Request.VersionId);
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_storage)) Directory.Delete(_storage, recursive: true);
    }
}
