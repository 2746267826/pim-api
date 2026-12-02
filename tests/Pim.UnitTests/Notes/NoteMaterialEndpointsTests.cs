using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pim.Core.Common;
using Pim.Core.Modules;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Storage;
using Pim.UnitTests.Api;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteMaterialEndpointsTests : IDisposable
{
    private const string Root = "/api/v1/native-notes";
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "pim-note-http-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public NoteMaterialEndpointsTests() => _factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("note-upload"))
        .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
            .UseSetting("NativeNotes:StorageRoot", Path.Combine(_storage, "materials"))
            .UseSetting("ManagedStorage:Root", Path.Combine(_storage, "binary"))
            .UseSetting("DataProtection:KeysPath", Path.Combine(_storage, "keys")));

    [Fact]
    public async Task RealAuthenticatedHttpResumesAllMixedMaterialsAndPublishesOneFixedVersion()
    {
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-download-other");
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        using var anonymous = _factory.CreateClient();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 16_000 * 180);
        var response = await client.PostAsJsonAsync(Root + "/versions", fixture.Request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var begun = (await response.Content.ReadFromJsonAsync<ApiResponse<NoteMaterialUploadDto>>())!.Data!;
        Assert.Equal("Uploading", begun.Phase);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            for (var part = 0; part < begun.Files[file].PartCount; part++)
            {
                var offset = part * begun.Limits.PartSizeBytes;
                var chunk = bytes.AsSpan(offset, Math.Min(begun.Limits.PartSizeBytes, bytes.Length - offset)).ToArray();
                using var body = new ByteArrayContent(chunk);
                body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunk)).ToLowerInvariant();
                var uploaded = await client.PutAsync($"{Root}/versions/{fixture.Request.VersionId}/files/{file}/parts/{part}?sha256={hash}", body);
                Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
            }
        }
        response = await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}");
        var resumed = (await response.Content.ReadFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>())!.Data!;
        Assert.All(resumed.Upload.Files, file => Assert.Equal(file.PartCount, file.UploadedParts.Count));
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/files/0")).StatusCode);
        response = await client.PostAsync($"{Root}/versions/{fixture.Request.VersionId}/complete", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var complete = (await response.Content.ReadFromJsonAsync<ApiResponse<NoteMaterialUploadDto>>())!.Data!;
        Assert.True(complete.IsCurrent);
        Assert.Equal("Uploaded", complete.Phase);
        var audioIndex = fixture.Content.Count - 1;
        response = await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/files/{audioIndex}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/wav", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(complete.Files[audioIndex].Sha256, response.Headers.GetValues("X-Content-SHA256").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-store, private", response.Headers.GetValues("Cache-Control").Single());
        Assert.Contains(Path.GetFileName(complete.Files[audioIndex].Path),
            response.Content.Headers.ContentDisposition!.ToString(), StringComparison.Ordinal);
        Assert.Equal(fixture.Content[audioIndex], await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/files/{fixture.Content.Count}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/files/0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/files/0")).StatusCode);
    }

    [Fact]
    public async Task AnonymousAndOtherAccountsCannotAccessOrMutateMaterials()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-alice");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-bob");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Root + "/versions", fixture.Request)).StatusCode);
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Root + "/versions", fixture.Request)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Root}/versions/{fixture.Request.VersionId}")).StatusCode);
        using var bob = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var denied = await bob.GetAsync($"{Root}/versions/{fixture.Request.VersionId}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.DoesNotContain(fixture.Request.NoteId.ToString(), await denied.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"{Root}/versions/{fixture.Request.VersionId}/complete", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}")).StatusCode);
    }

    [Fact]
    public async Task AuthenticatedOwnerCanDiscoverAndReadCurrentNoteButOtherOwnerCannot()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-discovery-owner");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-discovery-other");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        using var anonymous = _factory.CreateClient();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Root)).StatusCode);
        var pendingPage = await client.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(Root);
        Assert.Empty(pendingPage!.Data!.Items);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Root}/{fixture.Request.NoteId}/current")).StatusCode);

        await store.BeginAsync(owner.UserId, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
            for (var part = 0; part < (fixture.Content[file].Length + NoteMaterialUploadOptions.PartSizeBytes - 1) /
                 NoteMaterialUploadOptions.PartSizeBytes; part++)
            {
                var start = part * NoteMaterialUploadOptions.PartSizeBytes;
                var bytes = fixture.Content[file].AsSpan(start,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, fixture.Content[file].Length - start)).ToArray();
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
                await store.UploadPartAsync(owner.UserId, fixture.Request.VersionId, file, part, hash, new MemoryStream(bytes));
            }
        await store.CompleteAsync(owner.UserId, fixture.Request.VersionId);

        var page = await client.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(Root + "?offset=0&limit=20");
        var item = Assert.Single(page!.Data!.Items);
        Assert.Equal(fixture.Request.NoteId, item.NoteId);
        Assert.Equal(fixture.Request.VersionId, item.CurrentVersionId);
        Assert.Equal("研究方法", item.Title);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1), item.CreatedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1), item.LastModifiedAt);
        Assert.Equal(1, item.Audio.RecordingCount);
        Assert.Equal(160, item.Audio.TotalSamples);
        Assert.Equal(16_000, item.Audio.SampleRate);
        Assert.Equal(10, item.Audio.TotalDurationMilliseconds);
        Assert.Equal("Uploaded", item.Processing.UploadPhase);
        var current = await client.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/{fixture.Request.NoteId}/current");
        Assert.Equal(current!.Data!.Upload.CreatedAt, item.Processing.UploadCreatedAt);
        Assert.Equal(NoteProcessingState.PendingProcessing, item.Processing.State);
        Assert.Equal(NoteProcessingChainState.PendingStart, item.Processing.TranscriptionState);
        Assert.Equal(NoteProcessingChainState.PendingStart, item.Processing.OrganizationState);
        var otherPage = await otherClient.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(
            Root + "?offset=0&limit=20");
        Assert.Empty(otherPage!.Data!.Items);
        Assert.Equal(fixture.Request.InputJson, current!.Data!.InputJson);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Root}/{fixture.Request.NoteId}/current")).StatusCode);
    }

    [Fact]
    public async Task ListOrdersNotesByCurrentMaterialLastModifiedTime()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-list-order");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var older = NoteMaterialUploadStoreTests.Fixture.Create(
            noteCreatedAtMillis: 100, inputCreatedAtMillis: 300);
        var newer = NoteMaterialUploadStoreTests.Fixture.Create(
            noteCreatedAtMillis: 200, inputCreatedAtMillis: 400);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        foreach (var fixture in new[] { older, newer })
        {
            await store.BeginAsync(owner.UserId, fixture.Request);
            for (var file = 0; file < fixture.Content.Count; file++)
            {
                var bytes = fixture.Content[file];
                for (var part = 0; part < (bytes.Length + NoteMaterialUploadOptions.PartSizeBytes - 1) /
                     NoteMaterialUploadOptions.PartSizeBytes; part++)
                {
                    var start = part * NoteMaterialUploadOptions.PartSizeBytes;
                    var chunk = bytes.AsSpan(start,
                        Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - start)).ToArray();
                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunk)).ToLowerInvariant();
                    await store.UploadPartAsync(owner.UserId, fixture.Request.VersionId, file, part, hash,
                        new MemoryStream(chunk));
                }
            }
            await store.CompleteAsync(owner.UserId, fixture.Request.VersionId);
        }

        var page = await client.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(Root + "?offset=0&limit=20");
        Assert.Equal(new[] { newer.Request.NoteId, older.Request.NoteId },
            page!.Data!.Items.Select(item => item.NoteId));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(400), page.Data.Items[0].LastModifiedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(300), page.Data.Items[1].LastModifiedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(200), page.Data.Items[0].CreatedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(100), page.Data.Items[1].CreatedAt);
    }

    [Fact]
    public async Task OrdinaryOwnerMaterialReadsKeepUploadProtocolAndExposeNoDerivedDiagnostics()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-material-privacy-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner.UserId, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            for (var offset = 0; offset < bytes.Length; offset += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var chunk = bytes.AsSpan(offset,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset)).ToArray();
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(owner.UserId, fixture.Request.VersionId, file,
                    offset / NoteMaterialUploadOptions.PartSizeBytes, hash, new MemoryStream(chunk));
            }
        }
        await store.CompleteAsync(owner.UserId, fixture.Request.VersionId);

        var resolved = new[]
        {
            ($"{Root}/{fixture.Request.NoteId}/current", true),
            ($"{Root}/versions/{fixture.Request.VersionId}", true),
            ($"{Root}/{fixture.Request.NoteId}/versions", false)
        };
        var derivedDiagnostics = new[]
        {
            "planVersion", "promptVersion", "aiCallLogId", "modelProfileId", "modelRevision",
            "modelEndpoint", "providerHandle", "coverageJson", "errorCode", "errorMessage",
            "sourcePath", "auditVersion", "requestId", "logId", "evidenceId", "attempts"
        };

        foreach (var (path, includesMaterialJson) in resolved)
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadAsStringAsync();
            Assert.Contains("uploadedParts", json, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sha256", json, StringComparison.OrdinalIgnoreCase);
            if (includesMaterialJson)
            {
                Assert.Contains("inputJson", json, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("manifestJson", json, StringComparison.OrdinalIgnoreCase);
            }
            foreach (var marker in derivedDiagnostics)
                Assert.DoesNotContain(marker, json, StringComparison.OrdinalIgnoreCase);
        }

        using var bundle = await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        Assert.Equal("application/zip", bundle.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task CompleteReceiptKeepsConflictVersionsReadableAndOnlyAllowsCleanupAfterResolution()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-receipt-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-receipt-other-" + Guid.NewGuid().ToString("N"));
        using var firstSession = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var secondSession = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherSession = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();

        var baseVersion = NoteMaterialUploadStoreTests.Fixture.Create();
        await UploadAndCompleteAsync(store, owner.UserId, baseVersion);
        var earlier = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        await UploadAndCompleteAsync(store, owner.UserId, earlier);
        var candidate = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        await UploadAndCompleteAsync(store, owner.UserId, candidate);

        var candidateVersion = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}");
        Assert.Equal("Conflict", candidateVersion!.Data!.Upload.Phase);
        Assert.Equal(earlier.Request.VersionId, candidateVersion.Data.Upload.CurrentVersionId);
        var earlierVersion = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/versions/{earlier.Request.VersionId}");
        Assert.Equal(earlier.Request.InputJson, earlierVersion!.Data!.InputJson);
        Assert.Equal(candidate.Request.ManifestJson, candidateVersion.Data.ManifestJson);

        var earlierReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{earlier.Request.VersionId}/receipt");
        Assert.True(earlierReceipt!.Data!.Complete);
        Assert.Equal("Uploaded", earlierReceipt.Data.Phase);
        Assert.Equal(earlier.Request.VersionId, earlierReceipt.Data.CurrentVersionId);
        Assert.True(earlierReceipt.Data.Cleanup.Eligible);
        Assert.Equal("cleanable", earlierReceipt.Data.Cleanup.State);
        Assert.Empty(earlierReceipt.Data.Cleanup.RetainReasons);
        var conflict = Assert.Single(earlierReceipt.Data.Conflicts);
        Assert.Equal(candidate.Request.VersionId, conflict.VersionId);
        Assert.True(conflict.Readable);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(candidate.Request.InputJson))).ToLowerInvariant(),
            conflict.InputSha256);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(candidate.Request.ManifestJson))).ToLowerInvariant(),
            conflict.ManifestSha256);
        using (var earlierBundle = await firstSession.GetAsync(
                   $"{Root}/versions/{earlier.Request.VersionId}/bundle"))
        {
            Assert.Equal(HttpStatusCode.OK, earlierBundle.StatusCode);
            await AssertBundleMatchesAsync(earlierBundle, earlierVersion.Data);
        }

        var conflictReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}/receipt");
        Assert.True(conflictReceipt!.Data!.Complete);
        Assert.Equal("Conflict", conflictReceipt.Data.Phase);
        Assert.False(conflictReceipt.Data.IsCurrent);
        Assert.False(conflictReceipt.Data.Cleanup.Eligible);
        Assert.Equal("conflict-unresolved", conflictReceipt.Data.Cleanup.State);
        Assert.Contains("conflict-unresolved", conflictReceipt.Data.Cleanup.RetainReasons);
        Assert.Equal(baseVersion.Request.VersionId, conflictReceipt.Data.BaseVersionId);
        Assert.Equal(earlier.Request.VersionId, conflictReceipt.Data.CurrentVersionId);
        Assert.Empty(conflictReceipt.Data.Conflicts);
        Assert.All(conflictReceipt.Data.Files, file => Assert.True(file.Complete));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(candidate.Request.InputJson))).ToLowerInvariant(),
            conflictReceipt.Data.InputSha256);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(candidate.Request.ManifestJson))).ToLowerInvariant(),
            conflictReceipt.Data.ManifestSha256);
        Assert.Equal(candidate.Content.Sum(bytes => (long)bytes.Length), conflictReceipt.Data.TotalBytes);
        var repeated = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}/receipt");
        Assert.Equal(conflictReceipt.Data.InputSha256, repeated!.Data!.InputSha256);
        Assert.Equal(conflictReceipt.Data.ManifestSha256, repeated.Data.ManifestSha256);
        Assert.Equal(conflictReceipt.Data.Cleanup.Eligible, repeated.Data.Cleanup.Eligible);
        Assert.Equal(conflictReceipt.Data.Cleanup.State, repeated.Data.Cleanup.State);
        Assert.Equal(conflictReceipt.Data.Cleanup.RetainReasons, repeated.Data.Cleanup.RetainReasons);

        Assert.Equal(HttpStatusCode.NotFound,
            (await otherSession.GetAsync($"{Root}/versions/{candidate.Request.VersionId}/receipt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherSession.GetAsync($"{Root}/versions/{candidate.Request.VersionId}")).StatusCode);
        using var bundle = await firstSession.GetAsync(
            $"{Root}/versions/{candidate.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        Assert.Equal("application/zip", bundle.Content.Headers.ContentType!.MediaType);
        await AssertBundleMatchesAsync(bundle, candidateVersion.Data);

        var promoted = await secondSession.PostAsJsonAsync(
            $"{Root}/versions/{candidate.Request.VersionId}/promote",
            new PromoteNoteMaterialVersionRequest(earlier.Request.VersionId));
        Assert.Equal(HttpStatusCode.OK, promoted.StatusCode);
        Assert.Equal("Uploaded",
            (await promoted.Content.ReadFromJsonAsync<ApiResponse<NoteMaterialUploadDto>>())!.Data!.Phase);

        var resolved = await secondSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}/receipt");
        Assert.True(resolved!.Data!.Complete);
        Assert.Equal("Uploaded", resolved.Data.Phase);
        Assert.True(resolved.Data.IsCurrent);
        Assert.True(resolved.Data.Cleanup.Eligible);
        Assert.Empty(resolved.Data.Conflicts);
        var earlierAfterResolution = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{earlier.Request.VersionId}/receipt");
        Assert.True(earlierAfterResolution!.Data!.Complete);
        Assert.Equal("Uploaded", earlierAfterResolution.Data.Phase);
        Assert.False(earlierAfterResolution.Data.IsCurrent);
        Assert.True(earlierAfterResolution.Data.Cleanup.Eligible);

        // A later legal save based on the promoted candidate must leave that candidate recoverable
        // as a historical Uploaded version, still addressable by the exact versionId.
        var followUp = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: candidate.Request.NoteId, baseId: candidate.Request.VersionId);
        await UploadAndCompleteAsync(store, owner.UserId, followUp);
        var historical = await secondSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}/receipt");
        Assert.True(historical!.Data!.Complete);
        Assert.Equal("Uploaded", historical.Data.Phase);
        Assert.False(historical.Data.IsCurrent);
        Assert.Equal(followUp.Request.VersionId, historical.Data.CurrentVersionId);
        Assert.True(historical.Data.Cleanup.Eligible);
        Assert.Empty(historical.Data.Conflicts);
        using var historicalBundle = await firstSession.GetAsync(
            $"{Root}/versions/{candidate.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.OK, historicalBundle.StatusCode);
        var historicalVersion = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}");
        await AssertBundleMatchesAsync(historicalBundle, historicalVersion!.Data!);
    }

    [Fact]
    public async Task ResolvingOneCandidateKeepsOtherCandidatesAndTheirBundlesRecoverable()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-receipt-multi-" + Guid.NewGuid().ToString("N"));
        using var firstSession = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var secondSession = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();

        var baseVersion = NoteMaterialUploadStoreTests.Fixture.Create();
        var newer = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        var firstCandidate = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        var secondCandidate = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        foreach (var fixture in new[] { baseVersion, newer, firstCandidate, secondCandidate })
            await UploadAndCompleteAsync(store, owner.UserId, fixture);

        var firstReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{firstCandidate.Request.VersionId}/receipt");
        var secondReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{secondCandidate.Request.VersionId}/receipt");
        Assert.Equal("Conflict", firstReceipt!.Data!.Phase);
        Assert.Equal(secondCandidate.Request.VersionId,
            Assert.Single(firstReceipt.Data.Conflicts).VersionId);
        Assert.Equal("Conflict", secondReceipt!.Data!.Phase);
        Assert.Equal(firstCandidate.Request.VersionId,
            Assert.Single(secondReceipt.Data.Conflicts).VersionId);
        Assert.Equal(newer.Request.VersionId, firstReceipt.Data.CurrentVersionId);

        var promoted = await secondSession.PostAsJsonAsync(
            $"{Root}/versions/{firstCandidate.Request.VersionId}/promote",
            new PromoteNoteMaterialVersionRequest(newer.Request.VersionId));
        Assert.Equal(HttpStatusCode.OK, promoted.StatusCode);

        var firstAfter = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{firstCandidate.Request.VersionId}/receipt");
        Assert.Equal("Uploaded", firstAfter!.Data!.Phase);
        Assert.True(firstAfter.Data.IsCurrent);
        Assert.True(firstAfter.Data.Cleanup.Eligible);
        var remainingConflict = Assert.Single(firstAfter.Data.Conflicts);
        Assert.Equal(secondCandidate.Request.VersionId, remainingConflict.VersionId);
        Assert.True(remainingConflict.Readable);

        var secondAfter = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{secondCandidate.Request.VersionId}/receipt");
        Assert.Equal("Conflict", secondAfter!.Data!.Phase);
        Assert.False(secondAfter.Data.IsCurrent);
        Assert.False(secondAfter.Data.Cleanup.Eligible);
        Assert.Equal("conflict-unresolved", secondAfter.Data.Cleanup.State);
        Assert.Equal(firstCandidate.Request.VersionId, secondAfter.Data.CurrentVersionId);
        Assert.Empty(secondAfter.Data.Conflicts);
        using var secondBundle = await firstSession.GetAsync(
            $"{Root}/versions/{secondCandidate.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.OK, secondBundle.StatusCode);
        var secondVersion = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/versions/{secondCandidate.Request.VersionId}");
        await AssertBundleMatchesAsync(secondBundle, secondVersion!.Data!);
    }

    [Fact]
    public async Task ConflictReceiptsTrackEachVersionBundleAndKeepCleanupBlocked()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-receipt-damaged-" + Guid.NewGuid().ToString("N"));
        using var firstSession = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var binaries = _factory.Services.GetRequiredService<ManagedBinaryStore>();

        var baseVersion = NoteMaterialUploadStoreTests.Fixture.Create();
        await UploadAndCompleteAsync(store, owner.UserId, baseVersion);
        var current = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        var missingCandidate = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        var corruptCandidate = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        await UploadAndCompleteAsync(store, owner.UserId, current);
        await UploadAndCompleteAsync(store, owner.UserId, missingCandidate);
        await UploadAndCompleteAsync(store, owner.UserId, corruptCandidate);

        var currentReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{current.Request.VersionId}/receipt");
        Assert.True(currentReceipt!.Data!.Complete);
        Assert.Equal(current.Request.VersionId, currentReceipt.Data.VersionId);
        Assert.Equal(baseVersion.Request.VersionId, currentReceipt.Data.BaseVersionId);
        Assert.Equal(current.Request.VersionId, currentReceipt.Data.CurrentVersionId);
        Assert.True(currentReceipt.Data.Cleanup.Eligible);
        Assert.Equal(2, currentReceipt.Data.Conflicts.Count);
        Assert.All(currentReceipt.Data.Conflicts, conflict =>
        {
            Assert.Equal(baseVersion.Request.VersionId, conflict.BaseVersionId);
            Assert.True(conflict.Readable);
            Assert.NotEmpty(conflict.Files);
            Assert.All(conflict.Files, file => Assert.True(file.Complete));
        });

        var missingReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{missingCandidate.Request.VersionId}/receipt");
        Assert.True(missingReceipt!.Data!.Complete);
        Assert.Equal("Conflict", missingReceipt.Data.Phase);
        Assert.False(missingReceipt.Data.Cleanup.Eligible);
        Assert.Equal("conflict-unresolved", missingReceipt.Data.Cleanup.State);
        Assert.Equal(baseVersion.Request.VersionId, missingReceipt.Data.BaseVersionId);
        Assert.Equal(current.Request.VersionId, missingReceipt.Data.CurrentVersionId);
        Assert.All(missingReceipt.Data.Files, file => Assert.True(file.Complete));
        var corruptAsSibling = Assert.Single(missingReceipt.Data.Conflicts);
        Assert.Equal(corruptCandidate.Request.VersionId, corruptAsSibling.VersionId);
        Assert.Equal(baseVersion.Request.VersionId, corruptAsSibling.BaseVersionId);
        Assert.True(corruptAsSibling.Readable);
        Assert.All(corruptAsSibling.Files, file => Assert.True(file.Complete));

        var corruptReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{corruptCandidate.Request.VersionId}/receipt");
        Assert.True(corruptReceipt!.Data!.Complete);
        Assert.Equal("Conflict", corruptReceipt.Data.Phase);
        Assert.False(corruptReceipt.Data.Cleanup.Eligible);
        Assert.Equal(baseVersion.Request.VersionId, corruptReceipt.Data.BaseVersionId);
        Assert.Equal(current.Request.VersionId, corruptReceipt.Data.CurrentVersionId);
        var missingAsSibling = Assert.Single(corruptReceipt.Data.Conflicts);
        Assert.Equal(missingCandidate.Request.VersionId, missingAsSibling.VersionId);
        Assert.True(missingAsSibling.Readable);

        foreach (var fixture in new[] { baseVersion, current, missingCandidate, corruptCandidate })
        {
            var version = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
                $"{Root}/versions/{fixture.Request.VersionId}");
            using var bundle = await firstSession.GetAsync(
                $"{Root}/versions/{fixture.Request.VersionId}/bundle");
            Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
            await AssertBundleMatchesAsync(bundle, version!.Data!);
        }

        var partKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("0/0"))).ToLowerInvariant();
        var missingPart = binaries.ObjectPath(owner.UserId, ManagedBinaryStore.NoteParts,
            missingCandidate.Request.VersionId, partKey);
        var corruptPart = binaries.ObjectPath(owner.UserId, ManagedBinaryStore.NoteParts,
            corruptCandidate.Request.VersionId, partKey);
        Assert.True(File.Exists(missingPart));
        Assert.True(File.Exists(corruptPart));
        File.Delete(missingPart);
        var corrupted = await File.ReadAllBytesAsync(corruptPart);
        var originalLength = corrupted.Length;
        corrupted[0] ^= 1;
        await File.WriteAllBytesAsync(corruptPart, corrupted);
        Assert.Equal(originalLength, new FileInfo(corruptPart).Length);

        var missingDamaged = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{missingCandidate.Request.VersionId}/receipt");
        Assert.False(missingDamaged!.Data!.Complete);
        Assert.Equal("Conflict", missingDamaged.Data.Phase);
        Assert.False(missingDamaged.Data.Cleanup.Eligible);
        Assert.Equal(baseVersion.Request.VersionId, missingDamaged.Data.BaseVersionId);
        Assert.Equal(current.Request.VersionId, missingDamaged.Data.CurrentVersionId);
        Assert.Contains(missingDamaged.Data.Files, file => !file.Complete && file.CompleteParts < file.PartCount);
        var corruptDamagedSibling = Assert.Single(missingDamaged.Data.Conflicts);
        Assert.Equal(corruptCandidate.Request.VersionId, corruptDamagedSibling.VersionId);
        Assert.False(corruptDamagedSibling.Readable);
        Assert.Contains(corruptDamagedSibling.Files, file => !file.Complete);

        var corruptDamaged = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{corruptCandidate.Request.VersionId}/receipt");
        Assert.False(corruptDamaged!.Data!.Complete);
        Assert.False(corruptDamaged.Data.Cleanup.Eligible);
        Assert.Equal(baseVersion.Request.VersionId, corruptDamaged.Data.BaseVersionId);
        Assert.Equal(current.Request.VersionId, corruptDamaged.Data.CurrentVersionId);
        Assert.Contains(corruptDamaged.Data.Files, file =>
            !file.Complete && file.CompleteParts == file.PartCount);
        var missingDamagedSibling = Assert.Single(corruptDamaged.Data.Conflicts);
        Assert.Equal(missingCandidate.Request.VersionId, missingDamagedSibling.VersionId);
        Assert.False(missingDamagedSibling.Readable);
        Assert.Contains(missingDamagedSibling.Files, file => !file.Complete);

        var currentAfter = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{current.Request.VersionId}/receipt");
        Assert.True(currentAfter!.Data!.Complete);
        Assert.Equal("Uploaded", currentAfter.Data.Phase);
        Assert.All(currentAfter.Data.Conflicts, conflict => Assert.False(conflict.Readable));

        using var missingBundle = await firstSession.GetAsync(
            $"{Root}/versions/{missingCandidate.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.Conflict, missingBundle.StatusCode);
        Assert.Equal(40901, (await missingBundle.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        using var corruptBundle = await firstSession.GetAsync(
            $"{Root}/versions/{corruptCandidate.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.BadRequest, corruptBundle.StatusCode);
        Assert.Equal(40001, (await corruptBundle.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        var currentVersion = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/versions/{current.Request.VersionId}");
        using var stillCurrent = await firstSession.GetAsync(
            $"{Root}/versions/{current.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.OK, stillCurrent.StatusCode);
        await AssertBundleMatchesAsync(stillCurrent, currentVersion!.Data!);
        AssertNoTemporaryBundleArtifacts();
    }

    [Fact]
    public async Task CompleteConflictCandidateReceiptDoesNotHideDamagedUploadedCurrent()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-receipt-damaged-current-" + Guid.NewGuid().ToString("N"));
        using var firstSession = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var binaries = _factory.Services.GetRequiredService<ManagedBinaryStore>();

        var baseVersion = NoteMaterialUploadStoreTests.Fixture.Create();
        var current = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        var candidate = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: baseVersion.Request.NoteId, baseId: baseVersion.Request.VersionId);
        foreach (var fixture in new[] { baseVersion, current, candidate })
            await UploadAndCompleteAsync(store, owner.UserId, fixture);

        var partKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("0/0"))).ToLowerInvariant();
        var currentPart = binaries.ObjectPath(owner.UserId, ManagedBinaryStore.NoteParts,
            current.Request.VersionId, partKey);
        Assert.True(File.Exists(currentPart));
        var corrupted = await File.ReadAllBytesAsync(currentPart);
        var originalLength = corrupted.Length;
        corrupted[0] ^= 1;
        await File.WriteAllBytesAsync(currentPart, corrupted);
        Assert.Equal(originalLength, new FileInfo(currentPart).Length);

        var candidateReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}/receipt");
        Assert.True(candidateReceipt!.Data!.Complete);
        Assert.Equal("Conflict", candidateReceipt.Data.Phase);
        Assert.Equal(current.Request.VersionId, candidateReceipt.Data.CurrentVersionId);
        Assert.All(candidateReceipt.Data.Files, file => Assert.True(file.Complete));
        Assert.False(candidateReceipt.Data.Cleanup.Eligible);
        Assert.Equal("conflict-unresolved", candidateReceipt.Data.Cleanup.State);

        var currentReceipt = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{current.Request.VersionId}/receipt");
        Assert.False(currentReceipt!.Data!.Complete);
        Assert.Equal("Uploaded", currentReceipt.Data.Phase);
        Assert.True(currentReceipt.Data.IsCurrent);
        Assert.Equal(current.Request.VersionId, currentReceipt.Data.CurrentVersionId);
        Assert.False(currentReceipt.Data.Cleanup.Eligible);
        Assert.NotEqual("cleanable", currentReceipt.Data.Cleanup.State);
        Assert.Contains(currentReceipt.Data.Files, file =>
            !file.Complete && file.CompleteParts == file.PartCount);
        var readableCandidate = Assert.Single(currentReceipt.Data.Conflicts);
        Assert.Equal(candidate.Request.VersionId, readableCandidate.VersionId);
        Assert.True(readableCandidate.Readable);
        Assert.All(readableCandidate.Files, file => Assert.True(file.Complete));

        using var damagedCurrentBundle = await firstSession.GetAsync(
            $"{Root}/versions/{current.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.BadRequest, damagedCurrentBundle.StatusCode);
        Assert.Equal(40001,
            (await damagedCurrentBundle.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        var candidateVersion = await firstSession.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/versions/{candidate.Request.VersionId}");
        using var candidateBundle = await firstSession.GetAsync(
            $"{Root}/versions/{candidate.Request.VersionId}/bundle");
        Assert.Equal(HttpStatusCode.OK, candidateBundle.StatusCode);
        await AssertBundleMatchesAsync(candidateBundle, candidateVersion!.Data!);
        AssertNoTemporaryBundleArtifacts();
    }

    [Fact]
    public async Task ReceiptDoesNotClaimCompletenessWhilePartsAreStillMissing()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-receipt-incomplete-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner.UserId, fixture.Request);

        var receipt = await client.GetFromJsonAsync<ApiResponse<NoteMaterialReceiptDto>>(
            $"{Root}/versions/{fixture.Request.VersionId}/receipt");
        Assert.False(receipt!.Data!.Complete);
        Assert.Equal("Uploading", receipt.Data.Phase);
        Assert.False(receipt.Data.Cleanup.Eligible);
        Assert.Equal("upload-incomplete", receipt.Data.Cleanup.State);
        Assert.Contains("upload-incomplete", receipt.Data.Cleanup.RetainReasons);
        Assert.All(receipt.Data.Files, file => Assert.False(file.Complete));
    }

    [Fact]
    public async Task ActualMiddlewareReportsConsentIntegrityAndIncompleteUploadErrors()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "notes-errors");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var response = await client.PostAsJsonAsync(Root + "/versions", fixture.Request with { StorageConsent = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(40001, (await response.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Root + "/versions", fixture.Request)).StatusCode);
        response = await client.PostAsync($"{Root}/versions/{fixture.Request.VersionId}/complete", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(40901, (await response.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        response = await client.GetAsync($"{Root}/versions/{fixture.Request.VersionId}/files/0");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var huge = new ByteArrayContent(new byte[NoteMaterialUploadOptions.PartSizeBytes + 1]);
        huge.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        response = await client.PutAsync($"{Root}/versions/{fixture.Request.VersionId}/files/0/parts/0?sha256={new string('0', 64)}", huge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task OwnerCanExportCompletedMaterialInNativeAndroidBundleLayout()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-bundle-owner-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-bundle-other-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        using var anonymous = _factory.CreateClient();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner.UserId, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            for (var offset = 0; offset < bytes.Length; offset += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var chunk = bytes.AsSpan(offset,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset)).ToArray();
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(owner.UserId, fixture.Request.VersionId, file,
                    offset / NoteMaterialUploadOptions.PartSizeBytes, hash, new MemoryStream(chunk));
            }
        }
        await store.CompleteAsync(owner.UserId, fixture.Request.VersionId);

        var path = $"{Root}/versions/{fixture.Request.VersionId}/bundle";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync(path)).StatusCode);

        var incomplete = NoteMaterialUploadStoreTests.Fixture.Create();
        await store.BeginAsync(owner.UserId, incomplete.Request);
        using (var incompleteResponse = await client.GetAsync(
                   $"{Root}/versions/{incomplete.Request.VersionId}/bundle"))
        {
            Assert.Equal(HttpStatusCode.Conflict, incompleteResponse.StatusCode);
            Assert.Equal(40901, (await incompleteResponse.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        }

        using var response = await client.GetAsync(path);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"Bundle endpoint returned {(int)response.StatusCode}: {responseBody}");
        Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(fixture.Content.Count + 2, archive.Entries.Count);
        Assert.Equal("material-version.json", archive.Entries[0].FullName);
        Assert.Equal("materials.json", archive.Entries[1].FullName);
        Assert.Equal(fixture.Request.InputJson, await ReadEntryAsync(archive.Entries[0]));
        Assert.Equal(fixture.Request.ManifestJson, await ReadEntryAsync(archive.Entries[1]));
        using var manifest = JsonDocument.Parse(fixture.Request.ManifestJson);
        var files = manifest.RootElement.GetProperty("files").EnumerateArray().ToArray();
        for (var index = 0; index < fixture.Content.Count; index++)
        {
            var expectedPath = files[index].GetProperty("path").GetString();
            var entry = Assert.Single(archive.Entries.Skip(2).Where(item => item.FullName == expectedPath));
            Assert.Equal(fixture.Content[index], await ReadEntryBytesAsync(entry));
        }
    }

    [Fact]
    public async Task OpusDownloadKeepsTheOggContainerMediaTypeAndOriginalBytes()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-opus-download");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.TinyOpus(), audioFormat: "opus");
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner.UserId, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            for (var offset = 0; offset < bytes.Length;
                 offset += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var chunk = bytes.AsSpan(offset,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset)).ToArray();
                var hash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(owner.UserId, fixture.Request.VersionId, file,
                    offset / NoteMaterialUploadOptions.PartSizeBytes, hash, new MemoryStream(chunk));
            }
        }
        await store.CompleteAsync(owner.UserId, fixture.Request.VersionId);

        using var response = await client.GetAsync(
            $"{Root}/versions/{fixture.Request.VersionId}/files/5");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/ogg", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(fixture.Content[5], await response.Content.ReadAsByteArrayAsync());
        Assert.Contains(".opus", response.Content.Headers.ContentDisposition!.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunningTestApiPublishesTheActualAuthenticatedBinaryUploadContract()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        var upload = paths.GetProperty(Root + "/versions/{versionId}/files/{fileIndex}/parts/{partIndex}").GetProperty("put");
        Assert.True(upload.TryGetProperty("security", out var security) && security.GetArrayLength() > 0);
        Assert.True(upload.GetProperty("requestBody").GetProperty("content").TryGetProperty("application/octet-stream", out var binary));
        Assert.Equal("string", binary.GetProperty("schema").GetProperty("type").GetString());
        Assert.Equal("binary", binary.GetProperty("schema").GetProperty("format").GetString());
        var download = paths.GetProperty(Root + "/versions/{versionId}/files/{fileIndex}").GetProperty("get");
        Assert.True(download.TryGetProperty("security", out var downloadSecurity) && downloadSecurity.GetArrayLength() > 0);
        var downloadResponse = download.GetProperty("responses").GetProperty("200");
        var downloadContent = downloadResponse.GetProperty("content");
        foreach (var contentType in new[]
                 {
                     "audio/wav", "audio/ogg", "image/png", "image/jpeg", "image/webp",
                     "application/json",
                     "text/markdown; charset=utf-8", "application/octet-stream"
                 })
        {
            Assert.True(downloadContent.TryGetProperty(contentType, out var fileContent),
                downloadContent.GetRawText());
            Assert.Equal("string", fileContent.GetProperty("schema").GetProperty("type").GetString());
            Assert.Equal("binary", fileContent.GetProperty("schema").GetProperty("format").GetString());
        }
        var headers = downloadResponse.GetProperty("headers");
        Assert.Equal("string", headers.GetProperty("X-Content-SHA256").GetProperty("schema").GetProperty("type").GetString());
        Assert.Equal("^[0-9a-f]{64}$",
            headers.GetProperty("X-Content-SHA256").GetProperty("schema").GetProperty("pattern").GetString());
        Assert.True(headers.TryGetProperty("X-Content-Type-Options", out _));
        Assert.True(paths.TryGetProperty(Root + "/versions/{versionId}/complete", out _));
        Assert.True(paths.TryGetProperty(Root + "/versions/{versionId}/promote", out _));
        Assert.True(paths.TryGetProperty(Root + "/versions/{versionId}/receipt", out var receipt));
        Assert.True(receipt.TryGetProperty("get", out _));
        Assert.True(paths.TryGetProperty(Root, out var discovery));
        Assert.True(discovery.TryGetProperty("get", out _));
        Assert.True(paths.TryGetProperty(Root + "/{noteId}/current", out _));
        Assert.True(paths.TryGetProperty(Root + "/versions/{sourceVersionId}/clone", out _));
        Assert.True(paths.TryGetProperty(Root + "/versions/{versionId}/bundle", out var bundle));
        Assert.True(bundle.TryGetProperty("get", out var bundleGet));
        var bundleResponse = bundleGet.GetProperty("responses").GetProperty("200");
        Assert.True(bundleResponse.TryGetProperty("content", out var bundleContent), bundleResponse.GetRawText());
        Assert.True(bundleContent.TryGetProperty("application/zip", out var zipContent), bundleResponse.GetRawText());
        Assert.Equal("string", zipContent.GetProperty("schema").GetProperty("type").GetString());
        Assert.Equal("binary", zipContent.GetProperty("schema").GetProperty("format").GetString());
        var bundleResponses = bundleGet.GetProperty("responses");
        var corruptBundle = bundleResponses.GetProperty("400");
        Assert.True(corruptBundle.GetProperty("content").TryGetProperty("application/json", out var corruptBundleJson),
            corruptBundle.GetRawText());
        Assert.Equal("#/components/schemas/StringApiResponse",
            corruptBundleJson.GetProperty("schema").GetProperty("$ref").GetString());
        var incompleteBundle = bundleResponses.GetProperty("409");
        Assert.True(incompleteBundle.GetProperty("content").TryGetProperty("application/json", out var incompleteBundleJson),
            incompleteBundle.GetRawText());
        Assert.Equal("#/components/schemas/StringApiResponse",
            incompleteBundleJson.GetProperty("schema").GetProperty("$ref").GetString());
        Assert.False(paths.TryGetProperty(Root + "/{noteId}", out _));
        Assert.True(document.RootElement.GetProperty("components").GetProperty("schemas").TryGetProperty("BeginNoteMaterialUploadRequest", out _));
        Assert.True(document.RootElement.GetProperty("components").GetProperty("schemas").TryGetProperty("NoteMaterialReceiptDto", out _));
        _ = _factory.Services.GetRequiredService<ISwaggerProvider>();
    }

    [Fact]
    public async Task RecycledNoteIsReadOnlyAcrossRestSearchAndProcessingSources()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "notes-recycle-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 16_000);
        await UploadAllAsync(store, owner.UserId, fixture);
        var noteId = fixture.Request.NoteId;
        var versionId = fixture.Request.VersionId;

        var beforeSearch = await SearchNotesAsync(client);
        Assert.Equal(1, beforeSearch.TotalCount);
        Assert.Equal(noteId.ToString("D"), Assert.Single(beforeSearch.Items).Id);
        Assert.Equal(1, await SourceCountAsync(client,
            "/api/v1/native-notes/asr-tasks/sources"));
        Assert.Equal(1, await SourceCountAsync(client,
            "/api/v1/native-notes/derived-tasks/sources"));

        var snapshot = await store.GetMcpSnapshotAsync(owner.UserId, noteId, 1);
        await store.RecycleAsync(owner.UserId, noteId, snapshot.Revision);

        var page = await client.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(Root);
        Assert.Equal(0, page!.Data!.Total);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync($"{Root}/{noteId}/current")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync($"{Root}/versions/{versionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync($"{Root}/versions/{versionId}/bundle")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync($"{Root}/{noteId}/versions")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync($"{Root}/versions/{versionId}/files/0")).StatusCode);

        var firstFile = fixture.Content[0];
        var firstPart = firstFile.AsSpan(0,
            Math.Min(NoteMaterialUploadOptions.PartSizeBytes, firstFile.Length)).ToArray();
        using (var body = new ByteArrayContent(firstPart))
        {
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(firstPart)).ToLowerInvariant();
            Assert.Equal(HttpStatusCode.Conflict,
                (await client.PutAsync(
                    $"{Root}/versions/{versionId}/files/0/parts/0?sha256={hash}", body)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsync($"{Root}/versions/{versionId}/complete", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{Root}/versions/{versionId}/promote",
                new PromoteNoteMaterialVersionRequest(null))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{Root}/versions",
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId).Request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{Root}/versions/{versionId}/clone",
                new CloneNoteMaterialVersionRequest(null,
                    NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId).Request))).StatusCode);

        var whileRecycled = await SearchNotesAsync(client);
        Assert.Equal(0, whileRecycled.TotalCount);
        Assert.Empty(whileRecycled.Items);
        Assert.Equal(0, await SourceCountAsync(client,
            "/api/v1/native-notes/asr-tasks/sources"));
        Assert.Equal(0, await SourceCountAsync(client,
            "/api/v1/native-notes/derived-tasks/sources"));

        await store.RestoreAsync(owner.UserId, noteId, null);
        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync($"{Root}/{noteId}/current")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync($"{Root}/versions/{versionId}/files/0")).StatusCode);
        Assert.Equal(1, (await client.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(Root))!
            .Data!.Total);
        Assert.Equal(1, (await SearchNotesAsync(client)).TotalCount);
        Assert.Equal(1, await SourceCountAsync(client,
            "/api/v1/native-notes/asr-tasks/sources"));
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_storage)) Directory.Delete(_storage, recursive: true);
    }

    private static async Task UploadAndCompleteAsync(NoteMaterialUploadStore store, Guid userId,
        NoteMaterialUploadStoreTests.Fixture fixture)
    {
        await store.BeginAsync(userId, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            for (var offset = 0; offset < bytes.Length; offset += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var chunk = bytes.AsSpan(offset,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset)).ToArray();
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunk))
                    .ToLowerInvariant();
                await store.UploadPartAsync(userId, fixture.Request.VersionId, file,
                    offset / NoteMaterialUploadOptions.PartSizeBytes, hash, new MemoryStream(chunk));
            }
        }
        await store.CompleteAsync(userId, fixture.Request.VersionId);
    }

    private void AssertNoTemporaryBundleArtifacts()
    {
        var root = _factory.Services.GetRequiredService<IOptions<NoteMaterialUploadOptions>>()
            .Value.StorageRoot;
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
    }

    private static async Task<string> ReadEntryAsync(ZipArchiveEntry entry)
    {
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static async Task AssertBundleMatchesAsync(HttpResponseMessage response,
        NoteMaterialVersionDto version)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.Equal(version.InputJson,
            await ReadEntryAsync(archive.GetEntry("material-version.json")!));
        Assert.Equal(version.ManifestJson,
            await ReadEntryAsync(archive.GetEntry("materials.json")!));
        foreach (var file in version.Upload.Files)
        {
            var entry = archive.GetEntry(file.Path);
            Assert.NotNull(entry);
            var bytes = await ReadEntryBytesAsync(entry!);
            Assert.Equal(file.SizeBytes, bytes.Length);
            Assert.Equal(file.Sha256,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                    .ToLowerInvariant());
        }
    }

    private static async Task<byte[]> ReadEntryBytesAsync(ZipArchiveEntry entry)
    {
        await using var stream = entry.Open();
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        return output.ToArray();
    }

    private static async Task UploadAllAsync(NoteMaterialUploadStore store, Guid owner,
        NoteMaterialUploadStoreTests.Fixture fixture)
    {
        await store.BeginAsync(owner, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            for (var offset = 0; offset < bytes.Length;
                 offset += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var chunk = bytes.AsSpan(offset,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset))
                    .ToArray();
                var hash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(owner, fixture.Request.VersionId, file,
                    offset / NoteMaterialUploadOptions.PartSizeBytes, hash,
                    new MemoryStream(chunk, writable: false));
            }
        }
        await store.CompleteAsync(owner, fixture.Request.VersionId);
    }

    private static async Task<GlobalSearchResult> SearchNotesAsync(HttpClient client)
    {
        var response = await client.GetFromJsonAsync<ApiResponse<GlobalSearchResult>>(
            "/api/v1/search/?q=%E7%A0%94%E7%A9%B6%E6%96%B9%E6%B3%95&scope=note");
        Assert.Equal(0, response!.Code);
        return response.Data!;
    }

    private static async Task<int> SourceCountAsync(HttpClient client, string path)
    {
        var response = await client.GetFromJsonAsync<ApiResponse<JsonElement>>(path);
        Assert.Equal(0, response!.Code);
        return response.Data.GetProperty("total").GetInt32();
    }
}
