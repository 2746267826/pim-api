using System.IO.Compression;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Module.Calendar.Entities;
using Pim.Module.Mcp.Services;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Jobs;
using Pim.Module.NoteTaskSuggestions.Services;
using Pim.UnitTests.Api;
using Pim.UnitTests.Harness.RealDb;
using Pim.UnitTests.Notes;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>
/// R05 acceptance over a real PostgreSQL database and the real HTTP pipeline:
/// owner isolation, read-token write denial, package upload/download round-trip,
/// requestId replay, CAS rejection, conflict candidates, recycle-bin recovery,
/// processing/result receipts and suggestion error visibility.
/// </summary>
[Collection("NativeNoteMcpRealDbIsolated")]
[Trait("DataSource", "RealDb")]
public sealed class NativeNoteMcpRealDbTests
{
    [SkippableFact]
    public async Task OwnerIsolationAndReadOnlyToken_AreEnforced()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);

        var aList = await host.CallAsync(host.McpARead, "get_native_notes", new { });
        Assert.Equal(0, aList.Payload.GetProperty("code").GetInt32());
        Assert.Equal(1, aList.Payload.GetProperty("data").GetProperty("total").GetInt32());
        Assert.Equal(fixture.Request.NoteId.ToString("D"),
            (await host.ReadNoteAsync(host.McpARead, fixture.Request.NoteId))
                .GetProperty("data").GetProperty("noteId").GetString());

        var bList = await host.CallAsync(host.McpBRead, "get_native_notes", new { });
        Assert.Equal(0, bList.Payload.GetProperty("data").GetProperty("total").GetInt32());

        foreach (var tool in new[]
                 {
                     "get_note", "get_native_note_versions", "get_note_result",
                     "get_note_processing", "get_native_note_package",
                     "list_note_suggestions",
                 })
        {
            var denied = await host.CallAsync(host.McpBRead, tool,
                new { noteId = fixture.Request.NoteId });
            Assert.True(denied.IsError, $"{tool} must not expose another owner's note");
            Assert.Equal(404, denied.Payload.GetProperty("code").GetInt32());
        }

        var package = Package(fixture);
        var crossOwnerUpload = await host.CallAsync(host.McpBWrite, "upload_note_bundle", new
        {
            noteId = fixture.Request.NoteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(package),
        });
        // Note ids are owner-scoped. B may create its own note with the same client-supplied id,
        // but it must never see or replace A's material/head.
        Assert.False(crossOwnerUpload.IsError, crossOwnerUpload.Payload.GetRawText());
        var ownerAVersions = (await host.CallAsync(host.McpARead, "get_native_note_versions",
                new { noteId = fixture.Request.NoteId })).Payload.GetProperty("data");
        var ownerBVersions = (await host.CallAsync(host.McpBRead, "get_native_note_versions",
                new { noteId = fixture.Request.NoteId })).Payload.GetProperty("data");
        Assert.Equal(1, ownerAVersions.GetProperty("total").GetInt32());
        Assert.Equal(1, ownerBVersions.GetProperty("total").GetInt32());
        Assert.Equal(fixture.Request.VersionId,
            ownerAVersions.GetProperty("currentVersionId").GetGuid());
        Assert.NotEqual(ownerAVersions.GetProperty("currentVersionId").GetGuid(),
            ownerBVersions.GetProperty("currentVersionId").GetGuid());

        var download = await host.CallAsync(host.McpARead, "get_native_note_package",
            new { noteId = fixture.Request.NoteId });
        Assert.False(download.IsError, download.Payload.GetRawText());
        var downloaded = download.Payload.GetProperty("data");
        var downloadedBytes = Convert.FromBase64String(
            downloaded.GetProperty("contentBase64").GetString()!);
        Assert.Equal(downloadedBytes.LongLength, downloaded.GetProperty("byteLength").GetInt64());
        Assert.Equal(Sha256(downloadedBytes), downloaded.GetProperty("contentSha256").GetString());
        var downloadedEntries = ReadZip(downloadedBytes);
        using (var manifest = JsonDocument.Parse(fixture.Request.ManifestJson))
        {
            var index = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                var path = file.GetProperty("path").GetString()!;
                Assert.Equal(fixture.Content[index++], downloadedEntries[path]);
            }
        }

        var writeWithReadToken = await host.CallAsync(host.McpARead, "delete_note", new
        {
            noteId = fixture.Request.NoteId,
            requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = ownerAVersions.GetProperty("revision").GetGuid().ToString("D"),
        });
        Assert.True(writeWithReadToken.IsError);
        Assert.Equal(403, writeWithReadToken.Payload.GetProperty("code").GetInt32());
        var note = await host.ReadNoteAsync(host.McpARead, fixture.Request.NoteId);
        Assert.Equal("Active", note.GetProperty("data").GetProperty("status").GetString());

        var otherNote = await host.SeedNoteAsync(host.UserA);
        var versions = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId = fixture.Request.NoteId });
        var versionsData = versions.Payload.GetProperty("data");
        var crossNotePromote = await host.CallAsync(host.McpAWrite,
            "promote_note_version", new
            {
                noteId = fixture.Request.NoteId,
                requestId = Guid.NewGuid().ToString("D"),
                versionId = otherNote.Request.VersionId.ToString("D"),
                expectedCurrentVersionId = versionsData.GetProperty("currentVersionId").GetGuid()
                    .ToString("D"),
                expectedRevision = versionsData.GetProperty("revision").GetGuid().ToString("D"),
            });
        Assert.True(crossNotePromote.IsError);
        Assert.Equal(404, crossNotePromote.Payload.GetProperty("code").GetInt32());
        Assert.Equal(versionsData.GetProperty("currentVersionId").GetGuid(),
            (await host.CallAsync(host.McpARead, "get_native_note_versions",
                    new { noteId = fixture.Request.NoteId })).Payload.GetProperty("data")
                .GetProperty("currentVersionId").GetGuid());
    }

    [SkippableFact]
    public async Task VerifiedReadTokens_AreBoundToExactNativeNoteGetRoutes()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        var noteId = fixture.Request.NoteId;
        const string listPath = "/api/v1/native-notes/mcp/notes";
        var detailPath = $"/api/v1/native-notes/mcp/tool/notes/{noteId:D}";
        var versionsPath = $"{listPath}/{noteId:D}/versions";
        var packagePath = $"{listPath}/{noteId:D}/package";

        // A real /mcp/verify JWT for an ordinary read tool must not inherit any native-note
        // route merely because the method is GET.
        foreach (var tool in new[] { "get_tasks", "get_events", "get_quick_notes" })
        {
            using var client = await host.VerifyReadTokenAsync(tool);
            foreach (var path in new[]
                     {
                         listPath,
                         detailPath,
                         versionsPath,
                         packagePath,
                         "/api/v1/native-notes/upload-limits",
                     })
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<ApiResponse<string>>();
                Assert.Equal(40302, body!.Code);
            }
        }

        using var listClient = await host.VerifyReadTokenAsync("get_native_notes");
        Assert.Equal(HttpStatusCode.OK, (await listClient.GetAsync(listPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await listClient.GetAsync(detailPath)).StatusCode);

        using var detailClient = await host.VerifyReadTokenAsync("get_note");
        Assert.Equal(HttpStatusCode.OK, (await detailClient.GetAsync(detailPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await detailClient.GetAsync(listPath)).StatusCode);

        using var versionsClient = await host.VerifyReadTokenAsync("get_native_note_versions");
        Assert.Equal(HttpStatusCode.OK,
            (await versionsClient.GetAsync(versionsPath)).StatusCode);
        // Unmapped native-note GETs stay denied even for a native-note read tool.
        using var unmapped = await versionsClient.GetAsync("/api/v1/native-notes/upload-limits");
        Assert.Equal(HttpStatusCode.Forbidden, unmapped.StatusCode);
        Assert.Equal(40302,
            (await unmapped.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        using var operationClient = await host.VerifyReadTokenAsync("get_native_note_operation");
        using var missingOperation = await operationClient.GetAsync(
            $"{listPath}/{noteId:D}/operations/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, missingOperation.StatusCode);
        Assert.Equal(40401,
            (await missingOperation.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await operationClient.GetAsync(versionsPath)).StatusCode);
    }

    [SkippableFact]
    public async Task PackageUpload_RoundTripsAndReplaysIdempotently_WhileCasAndBadPackagesFailClosed()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
        var package = Package(fixture);
        var requestId = Guid.NewGuid();
        var uploadArgs = new
        {
            noteId,
            requestId = requestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(package),
            promote = true,
        };

        var emptyHeadCas = await host.CallAsync(host.McpAWrite, "upload_note_bundle",
            new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                packageBase64 = Convert.ToBase64String(package),
                expectedCurrentVersionId = Guid.NewGuid().ToString("D"),
            });
        Assert.True(emptyHeadCas.IsError, emptyHeadCas.Payload.GetRawText());
        Assert.Equal(409, emptyHeadCas.Payload.GetProperty("code").GetInt32());
        var emptyRevisionCas = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                packageBase64 = Convert.ToBase64String(package),
                expectedRevision = Guid.NewGuid().ToString("D"),
            });
        Assert.True(emptyRevisionCas.IsError, emptyRevisionCas.Payload.GetRawText());
        Assert.Equal(409, emptyRevisionCas.Payload.GetProperty("code").GetInt32());
        Assert.Equal(0, (await host.CallAsync(host.McpARead, "get_native_notes", new { }))
            .Payload.GetProperty("data").GetProperty("total").GetInt32());

        var uploaded = await host.CallAsync(host.McpAWrite, "upload_note_bundle", uploadArgs);
        Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());
        Assert.Equal(0, uploaded.Payload.GetProperty("code").GetInt32());
        var uploadReceipt = uploaded.Payload.GetProperty("data").GetProperty("receipt");
        Assert.Equal("applied", uploadReceipt.GetProperty("status").GetString());
        Assert.False(uploadReceipt.GetProperty("replayed").GetBoolean());
        var uploadResult = uploaded.Payload.GetProperty("data").GetProperty("result");
        var versionId = uploadResult.GetProperty("upload").GetProperty("versionId").GetGuid();
        Assert.Equal(versionId, uploadResult.GetProperty("currentVersionId").GetGuid());

        var replay = await host.CallAsync(host.McpAWrite, "upload_note_bundle", uploadArgs);
        Assert.False(replay.IsError);
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(versionId, replay.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("upload").GetProperty("versionId").GetGuid());
        Assert.Equal(1, (await host.CallAsync(host.McpARead, "get_native_note_versions",
                new { noteId })).Payload.GetProperty("data").GetProperty("total").GetInt32());

        var activity = await host.RestA.GetFromJsonAsync<JsonElement>("/api/v1/mcp/activity");
        Assert.Equal(0, activity.GetProperty("code").GetInt32());
        var uploadActivity = activity.GetProperty("data").EnumerateArray()
            .Last(item => item.GetProperty("toolName").GetString() == "upload_note_bundle");
        Assert.Contains("[redacted base64", uploadActivity.GetProperty("argumentsSummary").GetString());
        Assert.DoesNotContain(Convert.ToBase64String(package)[..32],
            uploadActivity.GetProperty("argumentsSummary").GetString());

        var mismatchedReplay = await host.CallAsync(host.McpAWrite, "upload_note_bundle",
            new
            {
                noteId,
                requestId = requestId.ToString("D"),
                packageBase64 = Convert.ToBase64String(package),
                expectedCurrentVersionId = Guid.NewGuid().ToString("D"),
            });
        Assert.True(mismatchedReplay.IsError);
        Assert.Equal(409, mismatchedReplay.Payload.GetProperty("code").GetInt32());
        var mismatchedRevisionReplay = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", new
            {
                noteId,
                requestId = requestId.ToString("D"),
                packageBase64 = Convert.ToBase64String(package),
                expectedCurrentVersionId = versionId.ToString("D"),
                expectedRevision = Guid.NewGuid().ToString("D"),
            });
        Assert.True(mismatchedRevisionReplay.IsError);
        Assert.Equal(409, mismatchedRevisionReplay.Payload.GetProperty("code").GetInt32());

        var currentVersions = await host.CallAsync(host.McpARead,
            "get_native_note_versions", new { noteId });
        Assert.False(currentVersions.IsError, currentVersions.Payload.GetRawText());
        var currentVersionData = currentVersions.Payload.GetProperty("data");
        var currentRevision = currentVersionData.GetProperty("revision").GetGuid();
        var currentVersionId = currentVersionData.GetProperty("currentVersionId").GetGuid();

        var staleCurrent = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(package),
            expectedCurrentVersionId = Guid.NewGuid().ToString("D"),
            expectedRevision = currentRevision.ToString("D"),
        });
        Assert.True(staleCurrent.IsError);
        Assert.Equal(409, staleCurrent.Payload.GetProperty("code").GetInt32());
        var staleRevision = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(package),
            expectedCurrentVersionId = currentVersionId.ToString("D"),
            expectedRevision = Guid.NewGuid().ToString("D"),
        });
        Assert.True(staleRevision.IsError);
        Assert.Equal(409, staleRevision.Payload.GetProperty("code").GetInt32());
        Assert.Equal(1, (await host.CallAsync(host.McpARead, "get_native_note_versions",
                new { noteId })).Payload.GetProperty("data").GetProperty("total").GetInt32());

        var download = await host.CallAsync(host.McpARead, "get_native_note_package", new { noteId });
        Assert.False(download.IsError, download.Payload.GetRawText());
        var zipBytes = Convert.FromBase64String(
            download.Payload.GetProperty("data").GetProperty("contentBase64").GetString()!);
        var entries = ReadZip(zipBytes);
        var metadata = JsonNode.Parse(Encoding.UTF8.GetString(entries["material-version.json"]))!.AsObject();
        var manifest = JsonNode.Parse(Encoding.UTF8.GetString(entries["materials.json"]))!.AsObject();
        Assert.Equal(versionId.ToString("D"), metadata["id"]!.GetValue<string>());
        Assert.Equal(versionId.ToString("D"), manifest["versionId"]!.GetValue<string>());
        Assert.Equal(Sha256(entries["material-version.json"]),
            manifest["inputSha256"]!.GetValue<string>());
        using (var materialVersion = JsonDocument.Parse(entries["material-version.json"]))
        {
            Assert.Equal(entries["note.json"], Encoding.UTF8.GetBytes(
                materialVersion.RootElement.GetProperty("note").GetRawText()));
        }

        var reassembled = new List<byte>();
        var chunkOffset = 0;
        for (var iteration = 0; iteration < 10_000; iteration++)
        {
            var chunkCall = await host.CallAsync(host.McpARead, "get_native_note_package", new
            {
                noteId, offset = chunkOffset, maxBytes = 97,
            });
            Assert.False(chunkCall.IsError, chunkCall.Payload.GetRawText());
            var chunkData = chunkCall.Payload.GetProperty("data");
            var chunk = Convert.FromBase64String(
                chunkData.GetProperty("contentBase64").GetString()!);
            Assert.Equal(chunkOffset, chunkData.GetProperty("offset").GetInt32());
            Assert.Equal(chunk.Length, chunkData.GetProperty("chunkByteLength").GetInt64());
            Assert.Equal(Sha256(chunk), chunkData.GetProperty("chunkSha256").GetString());
            Assert.Equal(zipBytes.LongLength, chunkData.GetProperty("byteLength").GetInt64());
            Assert.Equal(zipBytes.LongLength,
                chunkData.GetProperty("totalByteLength").GetInt64());
            Assert.Equal(Sha256(zipBytes), chunkData.GetProperty("contentSha256").GetString());
            Assert.Equal(Sha256(zipBytes), chunkData.GetProperty("packageSha256").GetString());
            reassembled.AddRange(chunk);
            if (!chunkData.GetProperty("hasMore").GetBoolean())
                break;
            chunkOffset = chunkData.GetProperty("nextOffset").GetInt32();
            Assert.Equal(reassembled.Count, chunkOffset);
        }
        Assert.Equal(zipBytes, reassembled);

        var negativeOffset = await host.CallAsync(host.McpARead, "get_native_note_package",
            new { noteId, offset = -1 });
        Assert.True(negativeOffset.IsError);
        Assert.Equal(400, negativeOffset.Payload.GetProperty("code").GetInt32());
        var pastEnd = await host.CallAsync(host.McpARead, "get_native_note_package",
            new { noteId, offset = zipBytes.Length });
        Assert.True(pastEnd.IsError);
        Assert.Equal(400, pastEnd.Payload.GetProperty("code").GetInt32());
        var emptyChunk = await host.CallAsync(host.McpARead, "get_native_note_package",
            new { noteId, maxBytes = 0 });
        Assert.True(emptyChunk.IsError);
        Assert.Equal(400, emptyChunk.Payload.GetProperty("code").GetInt32());
        var oversizedChunk = await host.CallAsync(host.McpARead, "get_native_note_package",
            new { noteId, maxBytes = 16 * 1024 * 1024 + 1 });
        Assert.True(oversizedChunk.IsError);
        Assert.Equal(400, oversizedChunk.Payload.GetProperty("code").GetInt32());

        using (var originalManifest = JsonDocument.Parse(fixture.Request.ManifestJson))
        {
            var index = 0;
            foreach (var file in originalManifest.RootElement.GetProperty("files").EnumerateArray())
            {
                var path = file.GetProperty("path").GetString()!;
                Assert.True(entries.ContainsKey(path), $"downloaded package is missing {path}");
                Assert.Equal(fixture.Content[index++], entries[path]);
            }
        }

        var empty = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId, requestId = Guid.NewGuid().ToString("D"), packageBase64 = string.Empty,
        });
        Assert.True(empty.IsError);
        Assert.Equal(400, empty.Payload.GetProperty("code").GetInt32());
        var notZip = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("not a zip")),
        });
        Assert.True(notZip.IsError);
        Assert.Equal(400, notZip.Payload.GetProperty("code").GetInt32());
        var traversal = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(fixture, "../escape.txt")),
        });
        Assert.True(traversal.IsError);
        Assert.Equal(400, traversal.Payload.GetProperty("code").GetInt32());
        var missingMetadata = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(fixture, null, includeMaterialVersionJson: false)),
        });
        Assert.True(missingMetadata.IsError);
        Assert.Equal(400, missingMetadata.Payload.GetProperty("code").GetInt32());
        var missingManifest = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                packageBase64 = Convert.ToBase64String(Package(fixture,
                    includeMaterialsJson: false)),
            });
        Assert.True(missingManifest.IsError);
        Assert.Equal(400, missingManifest.Payload.GetProperty("code").GetInt32());
        var duplicateEntry = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                packageBase64 = Convert.ToBase64String(Package(fixture, extraEntry: "note.json")),
            });
        Assert.True(duplicateEntry.IsError);
        Assert.Equal(400, duplicateEntry.Payload.GetProperty("code").GetInt32());
        var wrongNote = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: Guid.NewGuid()))),
        });
        Assert.True(wrongNote.IsError);
        Assert.Equal(400, wrongNote.Payload.GetProperty("code").GetInt32());
        Assert.Equal(1, (await host.CallAsync(host.McpARead, "get_native_notes", new { }))
            .Payload.GetProperty("data").GetProperty("total").GetInt32());
    }

    [SkippableFact]
    public async Task NativeNotePackageHttpRouteSupportsRangesAndBindingHeaders()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        var route = $"/api/v1/native-notes/mcp/notes/{fixture.Request.NoteId:D}/package";

        using var fullResponse = await host.RestA.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, fullResponse.StatusCode);
        var package = await fullResponse.Content.ReadAsByteArrayAsync();
        Assert.Equal(package.LongLength, fullResponse.Content.Headers.ContentLength);
        Assert.Equal(fixture.Request.NoteId.ToString("D"),
            fullResponse.Headers.GetValues("X-PIM-Note-Id").Single());
        Assert.Equal(fixture.Request.VersionId.ToString("D"),
            fullResponse.Headers.GetValues("X-PIM-Version-Id").Single());
        Assert.Equal(Sha256(package),
            fullResponse.Headers.GetValues("X-PIM-Package-Sha256").Single());
        Assert.Equal(package.LongLength.ToString(CultureInfo.InvariantCulture),
            fullResponse.Headers.GetValues("X-PIM-Package-Byte-Length").Single());
        AssertPackageHeaders(fullResponse);

        using var partialRequest = new HttpRequestMessage(HttpMethod.Get, route);
        partialRequest.Headers.Range = new RangeHeaderValue(0, 9);
        using var partialResponse = await host.RestA.SendAsync(partialRequest);
        Assert.Equal(HttpStatusCode.PartialContent, partialResponse.StatusCode);
        var partialBytes = await partialResponse.Content.ReadAsByteArrayAsync();
        Assert.Equal(package[..10], partialBytes);
        var partialRange = partialResponse.Content.Headers.ContentRange;
        Assert.NotNull(partialRange);
        Assert.Equal(0, partialRange.From);
        Assert.Equal(9, partialRange.To);
        Assert.Equal(package.LongLength, partialRange.Length);
        AssertPackageHeaders(partialResponse);

        using var unsatisfiableRequest = new HttpRequestMessage(HttpMethod.Get, route);
        unsatisfiableRequest.Headers.Range = new RangeHeaderValue(package.LongLength, null);
        using var unsatisfiableResponse = await host.RestA.SendAsync(unsatisfiableRequest);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, unsatisfiableResponse.StatusCode);
        var unsatisfiableRange = unsatisfiableResponse.Content.Headers.ContentRange;
        Assert.NotNull(unsatisfiableRange);
        Assert.Equal(package.LongLength, unsatisfiableRange.Length);
        AssertPackageHeaders(unsatisfiableResponse);

        void AssertPackageHeaders(HttpResponseMessage response)
        {
            Assert.Equal("bytes", response.Headers.GetValues("Accept-Ranges").Single());
            Assert.NotNull(response.Headers.CacheControl);
            Assert.True(response.Headers.CacheControl!.Private);
            Assert.True(response.Headers.CacheControl.NoStore);
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal(fixture.Request.NoteId.ToString("D"),
                response.Headers.GetValues("X-PIM-Note-Id").Single());
            Assert.Equal(fixture.Request.VersionId.ToString("D"),
                response.Headers.GetValues("X-PIM-Version-Id").Single());
            Assert.Equal(Sha256(package),
                response.Headers.GetValues("X-PIM-Package-Sha256").Single());
            Assert.Equal(package.LongLength.ToString(CultureInfo.InvariantCulture),
                response.Headers.GetValues("X-PIM-Package-Byte-Length").Single());
        }
    }

    [SkippableFact]
    public async Task FailedOperationIsRecordedAndQueryableByRequestId()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid().ToString("D");
        var uploadArgs = new
        {
            noteId,
            requestId,
            packageBase64 = "not-base64",
        };

        var failed = await host.CallAsync(host.McpAWrite, "upload_note_bundle",
            uploadArgs);
        Assert.True(failed.IsError);
        var failureDetails = failed.Payload.GetProperty("details");
        Assert.Equal(40001, failureDetails.GetProperty("code").GetInt32());
        var receipt = failureDetails.GetProperty("data").GetProperty("receipt");
        var operationId = receipt.GetProperty("operationId").GetString();
        Assert.StartsWith("nop_", operationId, StringComparison.Ordinal);
        Assert.Equal("failed", receipt.GetProperty("status").GetString());
        Assert.False(receipt.TryGetProperty("requestId", out _));
        Assert.DoesNotContain("\"requestId\"", failed.Payload.GetRawText(),
            StringComparison.OrdinalIgnoreCase);

        var lookup = await host.CallAsync(host.McpARead, "get_native_note_operation",
            new { noteId, requestId });
        Assert.False(lookup.IsError, lookup.Payload.GetRawText());
        var status = lookup.Payload.GetProperty("data");
        Assert.Equal("failed", status.GetProperty("state").GetString());
        Assert.Equal(operationId, status.GetProperty("operationId").GetString());
        Assert.Equal("failed", status.GetProperty("receipt").GetProperty("status").GetString());
        Assert.Equal(operationId, status.GetProperty("receipt").GetProperty("operationId").GetString());

        var replay = await host.CallAsync(host.McpAWrite, "upload_note_bundle",
            uploadArgs);
        Assert.True(replay.IsError);
        var replayReceipt = replay.Payload.GetProperty("details").GetProperty("data")
            .GetProperty("receipt");
        Assert.Equal(operationId, replayReceipt.GetProperty("operationId").GetString());
        Assert.Equal("failed", replayReceipt.GetProperty("status").GetString());
    }

    [SkippableFact]
    public async Task ExpiredReplayThroughMcpReturnsActionableConflict()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
        var package = Package(fixture);
        var requestId = Guid.NewGuid().ToString("D");
        var uploadArgs = new
        {
            noteId,
            requestId,
            packageBase64 = Convert.ToBase64String(package),
            promote = true,
        };

        var uploaded = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", uploadArgs);
        Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());

        await using (var scope = host.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var row = await db.NoteMcpOperations.SingleAsync(x =>
                x.OwnerId == host.UserB && x.RequestId == Guid.Parse(requestId));
            row.CompletedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(366);
            await db.SaveChangesAsync();
        }

        var lookup = await host.CallAsync(host.McpBRead, "get_native_note_operation",
            new { noteId, requestId });
        Assert.False(lookup.IsError, lookup.Payload.GetRawText());
        var status = lookup.Payload.GetProperty("data");
        Assert.Equal("succeeded", status.GetProperty("state").GetString());
        var receipt = status.GetProperty("receipt");
        Assert.Equal("applied", receipt.GetProperty("status").GetString());
        Assert.Contains("超过保留期", receipt.GetProperty("message").GetString());
        Assert.DoesNotContain(requestId, lookup.Payload.GetRawText(), StringComparison.Ordinal);

        var replay = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", uploadArgs);
        Assert.True(replay.IsError, replay.Payload.GetRawText());
        Assert.Equal(409, replay.Payload.GetProperty("code").GetInt32());
        var details = replay.Payload.GetProperty("details");
        Assert.Equal(40901, details.GetProperty("code").GetInt32());
        var message = details.GetProperty("message").GetString();
        Assert.Contains("保留期", message);
        Assert.Contains("请求标识", message);
        Assert.DoesNotContain("requestId", details.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(requestId, replay.Payload.GetRawText(), StringComparison.Ordinal);

        await using var verifyScope = host.Factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<PimDbContext>();
        var expired = await verifyDb.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == host.UserB && x.RequestId == Guid.Parse(requestId));
        Assert.Equal("completed", expired.State);
        Assert.Null(expired.ResponseJson);
        Assert.NotNull(expired.ResponsePurgedAt);
    }

    [SkippableFact]
    public async Task CapacityEvictedResponseReplayThroughMcpReturnsActionableConflict()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
        var package = Package(fixture);
        var requestId = Guid.NewGuid().ToString("D");
        var uploadArgs = new
        {
            noteId,
            requestId,
            packageBase64 = Convert.ToBase64String(package),
            promote = true,
        };

        var uploaded = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", uploadArgs);
        Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());
        var versionsBefore = await host.CallAsync(host.McpBRead, "get_native_note_versions",
            new { noteId });
        Assert.Equal(1, versionsBefore.Payload.GetProperty("data").GetProperty("total")
            .GetInt32());

        DateTimeOffset firstWriteAt;
        await using (var scope = host.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var row = await db.NoteMcpOperations.SingleAsync(x =>
                x.OwnerId == host.UserB && x.RequestId == Guid.Parse(requestId));
            firstWriteAt = row.CreatedAt;
            row.ResponseJson = null;
            row.ResponsePurgedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var lookup = await host.CallAsync(host.McpBRead, "get_native_note_operation",
            new { noteId, requestId });
        Assert.False(lookup.IsError, lookup.Payload.GetRawText());
        var status = lookup.Payload.GetProperty("data");
        Assert.Equal("succeeded", status.GetProperty("state").GetString());
        var receipt = status.GetProperty("receipt");
        Assert.Equal("applied", receipt.GetProperty("status").GetString());
        Assert.Contains("不再保留", receipt.GetProperty("message").GetString());
        Assert.DoesNotContain(requestId, lookup.Payload.GetRawText(), StringComparison.Ordinal);

        var replay = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", uploadArgs);
        Assert.True(replay.IsError, replay.Payload.GetRawText());
        Assert.Equal(409, replay.Payload.GetProperty("code").GetInt32());
        var details = replay.Payload.GetProperty("details");
        Assert.Equal(40901, details.GetProperty("code").GetInt32());
        var message = details.GetProperty("message").GetString();
        Assert.Contains("不再保留", message);
        Assert.Contains("新的请求标识", message);
        Assert.DoesNotContain("requestId", details.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(requestId, replay.Payload.GetRawText(), StringComparison.Ordinal);
        var replayReceipt = details.GetProperty("data").GetProperty("receipt");
        Assert.Equal("applied", replayReceipt.GetProperty("status").GetString());
        Assert.Equal(40901, replayReceipt.GetProperty("errorCode").GetInt32());

        var versionsAfter = await host.CallAsync(host.McpBRead, "get_native_note_versions",
            new { noteId });
        Assert.Equal(1, versionsAfter.Payload.GetProperty("data").GetProperty("total")
            .GetInt32());
        await using var verifyScope = host.Factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<PimDbContext>();
        var folded = await verifyDb.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == host.UserB && x.RequestId == Guid.Parse(requestId));
        Assert.Equal(firstWriteAt, folded.CreatedAt);
        Assert.Null(folded.ResponseJson);
        Assert.False(string.IsNullOrWhiteSpace(folded.Fingerprint));
    }

    [SkippableFact]
    public async Task OwnerCapacityExhaustionFailsClosedThroughMcpAndKeepsExistingReplay()
    {
        await using var host = await McpHost.CreateAsync(maxIdentityRowsPerOwner: 1);
        var noteId = Guid.NewGuid();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
        var package = Package(fixture);
        var firstRequestId = Guid.NewGuid();
        var firstArgs = new
        {
            noteId,
            requestId = firstRequestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(package),
            promote = true,
        };

        var first = await host.CallAsync(host.McpAWrite, "upload_note_bundle", firstArgs);
        Assert.False(first.IsError, first.Payload.GetRawText());

        var replay = await host.CallAsync(host.McpAWrite, "upload_note_bundle", firstArgs);
        Assert.False(replay.IsError, replay.Payload.GetRawText());
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());

        var secondRequestId = Guid.NewGuid();
        var rejected = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = secondRequestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(package),
            promote = false,
        });
        Assert.True(rejected.IsError, rejected.Payload.GetRawText());
        Assert.Equal(409, rejected.Payload.GetProperty("code").GetInt32());
        var details = rejected.Payload.GetProperty("details");
        Assert.Equal(40901, details.GetProperty("code").GetInt32());
        var message = details.GetProperty("message").GetString();
        Assert.Contains("容量上限", message);
        Assert.Contains("重试", message);
        Assert.DoesNotContain("requestId", rejected.Payload.GetRawText(),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secondRequestId.ToString("D"), rejected.Payload.GetRawText(),
            StringComparison.Ordinal);

        await using var scope = host.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.Equal(1, await db.NoteMcpOperations.CountAsync(x => x.OwnerId == host.UserA));
        Assert.False(await db.NoteMcpOperations.AsNoTracking()
            .AnyAsync(x => x.OwnerId == host.UserA && x.RequestId == secondRequestId));

        var lookup = await host.CallAsync(host.McpARead, "get_native_note_operation",
            new { noteId, requestId = firstRequestId.ToString("D") });
        Assert.False(lookup.IsError, lookup.Payload.GetRawText());
        Assert.Equal("succeeded", lookup.Payload.GetProperty("data").GetProperty("state")
            .GetString());
        Assert.Equal(1, (await host.CallAsync(host.McpARead, "get_native_notes", new { }))
            .Payload.GetProperty("data").GetProperty("total").GetInt32());
    }

    [SkippableFact]
    public async Task DefaultTwoHundredThousandCapacityRejectsNewIdentityAndKeepsFoldedReplay()
    {
        await using var host = await McpHost.CreateAsync();
        var retainedNoteId = Guid.NewGuid();
        var retainedRequestId = Guid.NewGuid();
        var retainedArgs = new
        {
            noteId = retainedNoteId,
            requestId = retainedRequestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: retainedNoteId))),
            promote = true,
        };
        var retainedWrite = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", retainedArgs);
        Assert.False(retainedWrite.IsError, retainedWrite.Payload.GetRawText());

        var foldedNoteId = Guid.NewGuid();
        var foldedRequestId = Guid.NewGuid();
        var foldedArgs = new
        {
            noteId = foldedNoteId,
            requestId = foldedRequestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: foldedNoteId))),
            promote = true,
        };
        var foldedWrite = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", foldedArgs);
        Assert.False(foldedWrite.IsError, foldedWrite.Payload.GetRawText());
        DateTimeOffset foldedCreatedAt;
        string foldedFingerprint;
        await using (var scope = host.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var row = await db.NoteMcpOperations.SingleAsync(x =>
                x.OwnerId == host.UserB && x.RequestId == foldedRequestId);
            foldedCreatedAt = row.CreatedAt;
            foldedFingerprint = row.Fingerprint;
            row.ResponseJson = null;
            row.ResponsePurgedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        await host.SeedOperationRowsAsync(host.UserB, Guid.NewGuid(), 199_997, retained: false,
            DateTimeOffset.UtcNow);
        Assert.Equal(199_999, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB));

        // The last identity slot is admitted through the real MCP write entry.
        var lastNoteId = Guid.NewGuid();
        var lastRequestId = Guid.NewGuid();
        var lastArgs = new
        {
            noteId = lastNoteId,
            requestId = lastRequestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: lastNoteId))),
            promote = true,
        };
        var lastWrite = await host.CallAsync(host.McpBWrite, "upload_note_bundle",
            lastArgs);
        Assert.False(lastWrite.IsError, lastWrite.Payload.GetRawText());
        Assert.Equal(200_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB));

        // A folded identity on the same owner remains queryable and replay still deduplicates
        // it at the absolute cap; it must not execute the upload again.
        var foldedStatus = await host.CallAsync(host.McpBRead, "get_native_note_operation",
            new { noteId = foldedNoteId, requestId = foldedRequestId.ToString("D") });
        Assert.False(foldedStatus.IsError, foldedStatus.Payload.GetRawText());
        var foldedData = foldedStatus.Payload.GetProperty("data");
        Assert.Equal("succeeded", foldedData.GetProperty("state").GetString());
        Assert.Contains("不再保留",
            foldedData.GetProperty("receipt").GetProperty("message").GetString());
        var foldedVersionsBefore = await host.CallAsync(host.McpBRead,
            "get_native_note_versions", new { noteId = foldedNoteId });
        Assert.False(foldedVersionsBefore.IsError, foldedVersionsBefore.Payload.GetRawText());
        var foldedTotal = foldedVersionsBefore.Payload.GetProperty("data")
            .GetProperty("total").GetInt32();
        Assert.Equal(1, foldedTotal);

        var foldedReplay = await host.CallAsync(host.McpBWrite, "upload_note_bundle",
            foldedArgs);
        Assert.True(foldedReplay.IsError, foldedReplay.Payload.GetRawText());
        Assert.Equal(409, foldedReplay.Payload.GetProperty("code").GetInt32());
        var foldedDetails = foldedReplay.Payload.GetProperty("details");
        Assert.Equal(40901, foldedDetails.GetProperty("code").GetInt32());
        var foldedMessage = foldedDetails.GetProperty("message").GetString();
        Assert.Contains("不再保留", foldedMessage);
        Assert.Contains("新的请求标识", foldedMessage);
        Assert.DoesNotContain(foldedRequestId.ToString("D"),
            foldedReplay.Payload.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("requestId", foldedDetails.GetRawText(),
            StringComparison.OrdinalIgnoreCase);
        var foldedVersionsAfter = await host.CallAsync(host.McpBRead,
            "get_native_note_versions", new { noteId = foldedNoteId });
        Assert.Equal(foldedTotal, foldedVersionsAfter.Payload.GetProperty("data")
            .GetProperty("total").GetInt32());
        var foldedRow = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == host.UserB && x.RequestId == foldedRequestId);
        Assert.Equal("completed", foldedRow.State);
        Assert.Equal(foldedCreatedAt, foldedRow.CreatedAt);
        Assert.Equal(foldedFingerprint, foldedRow.Fingerprint);
        Assert.Null(foldedRow.ResponseJson);

        // A retained identity still replays byte-for-byte at the cap without a second write.
        var retainedVersionsBefore = await host.CallAsync(host.McpBRead,
            "get_native_note_versions", new { noteId = retainedNoteId });
        var retainedTotal = retainedVersionsBefore.Payload.GetProperty("data")
            .GetProperty("total").GetInt32();
        var retainedReplay = await host.CallAsync(host.McpBWrite,
            "upload_note_bundle", retainedArgs);
        Assert.False(retainedReplay.IsError, retainedReplay.Payload.GetRawText());
        Assert.True(retainedReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        var retainedVersionsAfter = await host.CallAsync(host.McpBRead,
            "get_native_note_versions", new { noteId = retainedNoteId });
        Assert.Equal(retainedTotal, retainedVersionsAfter.Payload.GetProperty("data")
            .GetProperty("total").GetInt32());

        // A brand-new identity is rejected explicitly before the mutation, with no row and no
        // note version persisted.
        var rejectedNoteId = Guid.NewGuid();
        var rejectedRequestId = Guid.NewGuid();
        var rejected = await host.CallAsync(host.McpBWrite, "upload_note_bundle", new
        {
            noteId = rejectedNoteId,
            requestId = rejectedRequestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: rejectedNoteId))),
            promote = true,
        });
        Assert.True(rejected.IsError, rejected.Payload.GetRawText());
        Assert.Equal(409, rejected.Payload.GetProperty("code").GetInt32());
        var rejectedDetails = rejected.Payload.GetProperty("details");
        Assert.Equal(40901, rejectedDetails.GetProperty("code").GetInt32());
        var rejectedMessage = rejectedDetails.GetProperty("message").GetString();
        Assert.Contains("容量上限", rejectedMessage);
        Assert.Contains("200,000", rejectedMessage);
        Assert.DoesNotContain(rejectedRequestId.ToString("D"),
            rejected.Payload.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("requestId", rejectedDetails.GetRawText(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(200_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB));
        Assert.False(await host.Db.NoteMcpOperations.AsNoTracking().AnyAsync(x =>
            x.OwnerId == host.UserB && x.RequestId == rejectedRequestId));
        var rejectedVersions = await host.CallAsync(host.McpBRead,
            "get_native_note_versions", new { noteId = rejectedNoteId });
        Assert.True(rejectedVersions.IsError, rejectedVersions.Payload.GetRawText());
    }

    [SkippableFact]
    public async Task LevelOneRetainedResponseWarningFiresAtFortyThousandAndWriteStillSucceeds()
    {
        await using var host = await McpHost.CreateAsync();
        var seedNoteId = Guid.NewGuid();
        await host.SeedOperationRowsAsync(host.UserB, seedNoteId, 39_998, retained: true,
            DateTimeOffset.UtcNow);

        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("retained full-response usage crossed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("identity usage crossed", StringComparison.Ordinal));
        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        var levelOneBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoBefore = CapacityWarningCount(beforeMetrics, "identities");

        async Task WriteAsync()
        {
            var noteId = Guid.NewGuid();
            var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
            var requestId = Guid.NewGuid();
            var uploaded = await host.CallAsync(host.McpBWrite, "upload_note_bundle", new
            {
                noteId,
                requestId = requestId.ToString("D"),
                packageBase64 = Convert.ToBase64String(Package(fixture)),
                promote = true,
            });
            Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());
            var readBack = await host.ReadNoteAsync(host.McpBRead, noteId);
            Assert.Equal(noteId.ToString("D"),
                readBack.GetProperty("data").GetProperty("noteId").GetString());
        }

        // One real MCP write takes the owner from 39,998 to 39,999: still below level 1.
        await WriteAsync();
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("retained full-response usage crossed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("identity usage crossed", StringComparison.Ordinal));
        var belowMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(levelOneBefore,
            CapacityWarningCount(belowMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoBefore, CapacityWarningCount(belowMetrics, "identities"), 6);
        Assert.Contains(
            $"pim_native_note_mcp_retained_responses{{owner=\"{host.UserB:D}\"}} 39999",
            belowMetrics, StringComparison.Ordinal);
        var belowCapacity = await host.RestA.GetFromJsonAsync<JsonElement>(
            "/api/v1/admin/native-note-mcp-capacity");
        Assert.False(belowCapacity.GetProperty("data").GetProperty("manualInterventionRequired")
            .GetBoolean());

        // The second real write reaches 40,000 and must cross level 1 without rejecting.
        await WriteAsync();
        Assert.Contains(host.Logs.Messages, message =>
            message.Contains("retained full-response usage crossed", StringComparison.Ordinal));
        Assert.Contains(host.Logs.Messages, message =>
            message.Contains("level-1", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("identity usage crossed", StringComparison.Ordinal));

        var metrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(levelOneBefore + 1,
            CapacityWarningCount(metrics, "retained_responses"), 6);
        Assert.Equal(levelTwoBefore, CapacityWarningCount(metrics, "identities"), 6);
        Assert.Contains(
            $"pim_native_note_mcp_retained_responses{{owner=\"{host.UserB:D}\"}} 40000",
            metrics, StringComparison.Ordinal);
        Assert.True(await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB) < 160_000);

        var capacity = await host.RestA.GetFromJsonAsync<JsonElement>(
            "/api/v1/admin/native-note-mcp-capacity");
        var data = capacity.GetProperty("data");
        Assert.False(data.GetProperty("manualInterventionRequired").GetBoolean());
        var owner = data.GetProperty("owners").EnumerateArray()
            .Single(item => item.GetProperty("ownerId").GetGuid() == host.UserB);
        Assert.True(owner.GetProperty("retainedResponseWarning").GetBoolean());
        Assert.False(owner.GetProperty("identityWarning").GetBoolean());
    }

    [SkippableFact]
    public async Task RetentionSweepUpdatesLevelOneGaugeWithoutChangingIdentityOrWarnings()
    {
        await using var host = await McpHost.CreateAsync();
        var seedNoteId = Guid.NewGuid();
        await host.SeedOperationRowsAsync(host.UserB, seedNoteId, 39_999, retained: true,
            DateTimeOffset.UtcNow);

        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var args = new
        {
            noteId,
            requestId = requestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId))),
            promote = true,
        };

        // The real MCP write takes the seeded account from 39,999 to 40,000 retained full
        // responses. The account is then left without any MCP read or write until the sweep.
        var uploaded = await host.CallAsync(host.McpBWrite, "upload_note_bundle", args);
        Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());
        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == host.UserB && x.State == "completed" && x.ResponseJson != null));

        var written = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == host.UserB && x.RequestId == requestId);
        var fingerprint = written.Fingerprint;
        var createdAt = written.CreatedAt;
        var operationId = written.OperationId;

        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_retained_responses", host.UserB));
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_identities", host.UserB));
        var levelOneWarningsBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoWarningsBefore = CapacityWarningCount(beforeMetrics, "identities");

        // Simulate the retention window elapsing for exactly the real write identity. No MCP
        // request runs between this state change and the production background sweep path.
        var expiredCompletedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(366);
        await host.Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "note_mcp_operations"
            SET "completed_at" = {expiredCompletedAt}
            WHERE "owner_id" = {host.UserB}
              AND "request_id" = {requestId}
            """);

        var sweep = await host.RetentionSweeper.SweepOnceAsync(CancellationToken.None);
        Assert.Equal(1, sweep.OwnersScanned);
        Assert.Equal(1, sweep.FoldedResponses);
        Assert.Equal(0, sweep.FailedOwners);

        Assert.Equal(39_999, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == host.UserB && x.State == "completed" && x.ResponseJson != null));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB));
        var expired = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == host.UserB && x.RequestId == requestId);
        Assert.Equal("completed", expired.State);
        Assert.Null(expired.ResponseJson);
        Assert.NotNull(expired.ResponsePurgedAt);
        Assert.Equal(fingerprint, expired.Fingerprint);
        Assert.Equal(createdAt, expired.CreatedAt);
        Assert.Equal(operationId, expired.OperationId);
        Assert.Equal(noteId, expired.NoteId);

        var afterMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(39_999d, OwnerGauge(afterMetrics,
            "pim_native_note_mcp_retained_responses", host.UserB));
        Assert.Equal(40_000d, OwnerGauge(afterMetrics,
            "pim_native_note_mcp_identities", host.UserB));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(afterMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(afterMetrics, "identities"), 6);

        var status = await host.CallAsync(host.McpBRead, "get_native_note_operation",
            new { noteId, requestId = requestId.ToString("D") });
        Assert.False(status.IsError, status.Payload.GetRawText());
        var statusData = status.Payload.GetProperty("data");
        Assert.Equal("succeeded", statusData.GetProperty("state").GetString());
        Assert.Contains("超过保留期",
            statusData.GetProperty("receipt").GetProperty("message").GetString());

        var versionsBefore = await host.CallAsync(host.McpBRead, "get_native_note_versions",
            new { noteId });
        Assert.False(versionsBefore.IsError, versionsBefore.Payload.GetRawText());
        Assert.Equal(1, versionsBefore.Payload.GetProperty("data")
            .GetProperty("total").GetInt32());

        var replay = await host.CallAsync(host.McpBWrite, "upload_note_bundle", args);
        Assert.True(replay.IsError, replay.Payload.GetRawText());
        Assert.Equal(409, replay.Payload.GetProperty("code").GetInt32());
        var replayDetails = replay.Payload.GetProperty("details");
        Assert.Equal(40901, replayDetails.GetProperty("code").GetInt32());
        Assert.Contains("超过保留期", replayDetails.GetProperty("message").GetString());
        Assert.DoesNotContain(requestId.ToString("D"), replay.Payload.GetRawText(),
            StringComparison.Ordinal);

        var versionsAfter = await host.CallAsync(host.McpBRead, "get_native_note_versions",
            new { noteId });
        Assert.False(versionsAfter.IsError, versionsAfter.Payload.GetRawText());
        Assert.Equal(1, versionsAfter.Payload.GetProperty("data")
            .GetProperty("total").GetInt32());
        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB));
    }

    [SkippableFact]
    public async Task CrossInstancePublishOrderKeepsFoldedRetainedUsage()
    {
        await using var host = await McpHost.CreateAsync();
        var owner = host.UserB;
        var seedNoteId = Guid.NewGuid();
        var anchor = DateTimeOffset.UtcNow;
        await host.SeedOperationRowsAsync(owner, seedNoteId, 39_999, retained: true, anchor);

        var options = host.Factory.Services.GetRequiredService<DbContextOptions<PimDbContext>>();
        var limits = new NoteMcpOperationOptions();
        var writeLedger = new PublishGateLedger(
            new PostgresNoteMcpOperationLedger(options, limits));
        var writeStore = new NoteMcpOperationStore(writeLedger, TimeProvider.System, limits: limits);
        var foldLedger = new PostgresNoteMcpOperationLedger(options, limits);

        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var writeTask = writeStore.RunAsync(owner, requestId, noteId, "test_operation",
            new { value = requestId },
            _ => Task.FromResult(SyntheticResult(owner, noteId, requestId)),
            CancellationToken.None);

        // The write completion is committed and its publisher is waiting. The fold below commits
        // later but publishes first; the write then publishes with the folded count.
        await writeLedger.PublishEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));

        // Publish the pre-fold 40,000 sample through the same production publisher. The write
        // store's own publish is still blocked and will run after the fold.
        await NoteMcpOperationUsagePublisher.PublishRetainedAsync(foldLedger, owner, null);
        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_identities", owner));
        var levelOneWarningsBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoWarningsBefore = CapacityWarningCount(beforeMetrics, "identities");

        var expiredRequestId = Guid.Parse("10000000-0000-4000-8000-000000000001");
        var expiredBefore = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == expiredRequestId);
        var expiredCompletedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(366);
        await host.Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "note_mcp_operations"
            SET "completed_at" = {expiredCompletedAt}
            WHERE "owner_id" = {owner}
              AND "request_id" = {expiredRequestId}
            """);

        var fold = await foldLedger.PurgeResponsesAsync(owner, DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.Equal(39_999, fold.RetainedResponses);
        Assert.Equal(1, fold.FoldedResponses);
        await NoteMcpOperationUsagePublisher.PublishRetainedAsync(foldLedger, owner, null);

        var foldMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(39_999d, OwnerGauge(foldMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(foldMetrics,
            "pim_native_note_mcp_identities", owner));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(foldMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(foldMetrics, "identities"), 6);

        writeLedger.PublishRelease.TrySetResult();
        var writeResult = await writeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("ok", writeResult.Result);

        var writeMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(39_999d, OwnerGauge(writeMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(writeMetrics,
            "pim_native_note_mcp_identities", owner));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(writeMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(writeMetrics, "identities"), 6);

        Assert.Equal(39_999, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x => x.OwnerId == owner));
        var expiredAfter = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == expiredRequestId);
        Assert.Null(expiredAfter.ResponseJson);
        Assert.NotNull(expiredAfter.ResponsePurgedAt);
        Assert.Equal(expiredBefore.Fingerprint, expiredAfter.Fingerprint);
        Assert.Equal(expiredBefore.CreatedAt, expiredAfter.CreatedAt);
    }

    [SkippableFact]
    public async Task UsageSnapshotLockBlocksFoldCommitUntilRetainedUsageIsPublished()
    {
        await using var host = await McpHost.CreateAsync();
        var owner = host.UserB;
        await host.SeedOperationRowsAsync(owner, Guid.NewGuid(), 39_999, retained: true,
            DateTimeOffset.UtcNow);

        var options = host.Factory.Services.GetRequiredService<DbContextOptions<PimDbContext>>();
        var limits = new NoteMcpOperationOptions();
        var writeLedger = new SnapshotGateLedger(
            new PostgresNoteMcpOperationLedger(options, limits));
        var writeStore = new NoteMcpOperationStore(writeLedger, TimeProvider.System, limits: limits);
        var foldLedger = new PostgresNoteMcpOperationLedger(options, limits);

        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var writeTask = writeStore.RunAsync(owner, requestId, noteId, "test_operation",
            new { value = requestId },
            _ => Task.FromResult(SyntheticResult(owner, noteId, requestId)),
            CancellationToken.None);

        // The write has committed 40,000 and the publisher has read that count while holding
        // the per-owner advisory lock. The gauge is not set yet.
        await writeLedger.SnapshotTaken.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        var levelOneWarningsBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoWarningsBefore = CapacityWarningCount(beforeMetrics, "identities");

        await using (var probe = new NpgsqlConnection(host.ConnectionString))
        {
            await probe.OpenAsync();
            await using var probeTransaction = await probe.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(
                "SELECT pg_try_advisory_xact_lock(@namespace, hashtext(@owner))",
                probe, probeTransaction);
            command.Parameters.AddWithValue("namespace", 0x4E4D4350);
            command.Parameters.AddWithValue("owner", owner.ToString("D"));
            Assert.False((bool)(await command.ExecuteScalarAsync())!);
            await probeTransaction.RollbackAsync();
        }

        var expiredRequestId = Guid.Parse("10000000-0000-4000-8000-000000000001");
        var expiredCompletedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(366);
        await host.Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "note_mcp_operations"
            SET "completed_at" = {expiredCompletedAt}
            WHERE "owner_id" = {owner}
              AND "request_id" = {expiredRequestId}
            """);
        var foldTask = foldLedger.PurgeResponsesAsync(owner, DateTimeOffset.UtcNow,
            CancellationToken.None);
        await Task.Delay(500);
        Assert.False(foldTask.IsCompleted,
            "the fold commit must wait while the usage snapshot holds the owner lock");
        Assert.NotNull((await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == expiredRequestId)).ResponseJson);

        writeLedger.ReleaseSnapshot.TrySetResult();
        var wrote = await writeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("ok", wrote.Result);
        var fold = await foldTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, fold.FoldedResponses);
        Assert.Equal(39_999, fold.RetainedResponses);
        await NoteMcpOperationUsagePublisher.PublishRetainedAsync(foldLedger, owner, null);

        var metrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(39_999d, OwnerGauge(metrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(metrics,
            "pim_native_note_mcp_identities", owner));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(metrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(metrics, "identities"), 6);
        Assert.Equal(39_999, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner));
    }

    [SkippableFact]
    public async Task RetentionSweepPublishTimeoutIsRetriedForIdleOwnerUntilGaugeConverges()
    {
        await using var host = await McpHost.CreateAsync();
        var owner = host.UserB;
        await host.SeedOperationRowsAsync(owner, Guid.NewGuid(), 39_999, retained: true,
            DateTimeOffset.UtcNow);

        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var args = new
        {
            noteId,
            requestId = requestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId))),
            promote = true,
        };
        var uploaded = await host.CallAsync(host.McpBWrite, "upload_note_bundle", args);
        Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());

        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
        Assert.False(await host.Db.NoteMcpUsagePublishPending.AnyAsync(x => x.OwnerId == owner));

        var written = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == requestId);
        var fingerprint = written.Fingerprint;
        var createdAt = written.CreatedAt;
        var operationId = written.OperationId;

        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_identities", owner));
        var levelOneWarningsBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoWarningsBefore = CapacityWarningCount(beforeMetrics, "identities");

        // Leave the account without any further MCP read or write from here on. Exactly one
        // retained response is expired, so after the fold there is nothing left for the next
        // maintenance query to select except the durable pending-publication marker.
        var expiredCompletedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(366);
        await host.Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "note_mcp_operations"
            SET "completed_at" = {expiredCompletedAt}
            WHERE "owner_id" = {owner}
              AND "request_id" = {requestId}
            """);

        var options = host.Factory.Services.GetRequiredService<DbContextOptions<PimDbContext>>();
        var limits = new NoteMcpOperationOptions();
        var loggerFactory = host.Factory.Services.GetRequiredService<ILoggerFactory>();
        var gate = new FoldGateLedger(new PostgresNoteMcpOperationLedger(options, limits));
        var (sweeper, services) = BuildRetentionSweeper(options, limits,
            loggerFactory.CreateLogger<NoteMcpOperationRetentionSweeper>(), () => gate);
        using (services)
        {
            var sweepTask = sweeper.SweepOnceAsync(CancellationToken.None);
            var fold = await gate.FoldCommitted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, fold.FoldedResponses);
            Assert.Equal(39_999, fold.RetainedResponses);

            // The fold is committed while the publisher has not started yet. The gauge still
            // carries the pre-fold 40,000 sample.
            Assert.Equal(39_999, await host.Db.NoteMcpOperations.CountAsync(x =>
                x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
            Assert.Equal(40_000, await host.Db.NoteMcpOperations
                .CountAsync(x => x.OwnerId == owner));
            Assert.True(await host.Db.NoteMcpUsagePublishPending
                .AnyAsync(x => x.OwnerId == owner));
            var afterFoldMetrics = await host.RestA.GetStringAsync("/metrics");
            Assert.Equal(40_000d, OwnerGauge(afterFoldMetrics,
                "pim_native_note_mcp_retained_responses", owner));

            // Hold the same owner advisory lock from an independent connection so the production
            // publisher hits its two-second deadline after the fold has already committed.
            await using var blocker = new NpgsqlConnection(host.ConnectionString);
            await blocker.OpenAsync();
            await using var blockerTransaction = await blocker.BeginTransactionAsync();
            await using (var lockCommand = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(@namespace, hashtext(@owner))",
                blocker, blockerTransaction))
            {
                lockCommand.Parameters.AddWithValue("namespace", 0x4E4D4350);
                lockCommand.Parameters.AddWithValue("owner", owner.ToString("D"));
                await lockCommand.ExecuteNonQueryAsync();
            }

            gate.ReleaseFold.TrySetResult();
            var failed = await sweepTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, failed.OwnersScanned);
            Assert.Equal(1, failed.FoldedResponses);
            Assert.Equal(1, failed.FailedOwners);

            var failedMetrics = await host.RestA.GetStringAsync("/metrics");
            Assert.Equal(40_000d, OwnerGauge(failedMetrics,
                "pim_native_note_mcp_retained_responses", owner));
            Assert.Equal(40_000d, OwnerGauge(failedMetrics,
                "pim_native_note_mcp_identities", owner));
            Assert.Equal(levelOneWarningsBefore,
                CapacityWarningCount(failedMetrics, "retained_responses"), 6);
            Assert.Equal(levelTwoWarningsBefore,
                CapacityWarningCount(failedMetrics, "identities"), 6);
            Assert.True(await host.Db.NoteMcpUsagePublishPending
                .AnyAsync(x => x.OwnerId == owner));

            await blockerTransaction.RollbackAsync();
        }

        // The account stays idle and no expired response remains. The next sweep must still pick
        // the owner from the durable marker, publish the committed 39,999, and clear the marker.
        var (recovery, recoveryServices) = BuildRetentionSweeper(options, limits,
            loggerFactory.CreateLogger<NoteMcpOperationRetentionSweeper>());
        using (recoveryServices)
        {
            var recovered = await recovery.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(1, recovered.OwnersScanned);
            Assert.Equal(0, recovered.FoldedResponses);
            Assert.Equal(0, recovered.FailedOwners);
        }

        Assert.False(await host.Db.NoteMcpUsagePublishPending.AnyAsync(x => x.OwnerId == owner));
        Assert.Equal(39_999, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));

        var expired = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == requestId);
        Assert.Equal("completed", expired.State);
        Assert.Null(expired.ResponseJson);
        Assert.NotNull(expired.ResponsePurgedAt);
        Assert.Equal(fingerprint, expired.Fingerprint);
        Assert.Equal(createdAt, expired.CreatedAt);
        Assert.Equal(operationId, expired.OperationId);
        Assert.Equal(noteId, expired.NoteId);

        var afterMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(39_999d, OwnerGauge(afterMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(afterMetrics,
            "pim_native_note_mcp_identities", owner));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(afterMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(afterMetrics, "identities"), 6);

        var status = await host.CallAsync(host.McpBRead, "get_native_note_operation",
            new { noteId, requestId = requestId.ToString("D") });
        Assert.False(status.IsError, status.Payload.GetRawText());
        var statusData = status.Payload.GetProperty("data");
        Assert.Equal("succeeded", statusData.GetProperty("state").GetString());
        Assert.Contains("超过保留期",
            statusData.GetProperty("receipt").GetProperty("message").GetString());

        var versions = await host.CallAsync(host.McpBRead, "get_native_note_versions",
            new { noteId });
        Assert.False(versions.IsError, versions.Payload.GetRawText());
        Assert.Equal(1, versions.Payload.GetProperty("data").GetProperty("total").GetInt32());

        var replay = await host.CallAsync(host.McpBWrite, "upload_note_bundle", args);
        Assert.True(replay.IsError, replay.Payload.GetRawText());
        Assert.Equal(409, replay.Payload.GetProperty("code").GetInt32());
        Assert.Equal(40901,
            replay.Payload.GetProperty("details").GetProperty("code").GetInt32());
        Assert.Contains("超过保留期",
            replay.Payload.GetProperty("details").GetProperty("message").GetString());

        var versionsAfter = await host.CallAsync(host.McpBRead, "get_native_note_versions",
            new { noteId });
        Assert.False(versionsAfter.IsError, versionsAfter.Payload.GetRawText());
        Assert.Equal(1, versionsAfter.Payload.GetProperty("data")
            .GetProperty("total").GetInt32());
        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
    }

    [SkippableFact]
    public async Task RetentionSweepPublishExceptionIsRetriedWithoutChangingCommittedFoldOrWarnings()
    {
        await using var host = await McpHost.CreateAsync();
        var owner = host.UserB;
        await host.SeedOperationRowsAsync(owner, Guid.NewGuid(), 39_999, retained: true,
            DateTimeOffset.UtcNow);

        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var args = new
        {
            noteId,
            requestId = requestId.ToString("D"),
            packageBase64 = Convert.ToBase64String(Package(
                NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId))),
            promote = true,
        };
        var uploaded = await host.CallAsync(host.McpBWrite, "upload_note_bundle", args);
        Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());

        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(beforeMetrics,
            "pim_native_note_mcp_identities", owner));
        var levelOneWarningsBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoWarningsBefore = CapacityWarningCount(beforeMetrics, "identities");
        var warningLogsBefore = WarningLogCount(host.Logs.Messages);

        var expiredCompletedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(366);
        await host.Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "note_mcp_operations"
            SET "completed_at" = {expiredCompletedAt}
            WHERE "owner_id" = {owner}
              AND "request_id" = {requestId}
            """);

        var options = host.Factory.Services.GetRequiredService<DbContextOptions<PimDbContext>>();
        var limits = new NoteMcpOperationOptions();
        var loggerFactory = host.Factory.Services.GetRequiredService<ILoggerFactory>();
        var (failing, failingServices) = BuildRetentionSweeper(options, limits,
            loggerFactory.CreateLogger<NoteMcpOperationRetentionSweeper>(),
            () => new ThrowingPublishLedger(
                new PostgresNoteMcpOperationLedger(options, limits)));
        using (failingServices)
        {
            var failed = await failing.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(1, failed.OwnersScanned);
            Assert.Equal(1, failed.FoldedResponses);
            Assert.Equal(1, failed.FailedOwners);
        }

        // The fold committed, the publish exception left the durable marker in place, and the
        // gauge still shows the pre-fold sample. No warning threshold was re-evaluated.
        Assert.True(await host.Db.NoteMcpUsagePublishPending.AnyAsync(x => x.OwnerId == owner));
        Assert.Contains(host.Logs.Messages, message =>
            message.Contains("Failed to publish native-note MCP retained usage",
                StringComparison.Ordinal) &&
            message.Contains(owner.ToString("D"), StringComparison.Ordinal));
        var failedMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(40_000d, OwnerGauge(failedMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(failedMetrics,
            "pim_native_note_mcp_identities", owner));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(failedMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(failedMetrics, "identities"), 6);
        Assert.Equal(warningLogsBefore, WarningLogCount(host.Logs.Messages));

        var folded = await host.Db.NoteMcpOperations.AsNoTracking().SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == requestId);
        Assert.Null(folded.ResponseJson);
        Assert.NotNull(folded.ResponsePurgedAt);
        var purgedAt = folded.ResponsePurgedAt;

        var (recovery, recoveryServices) = BuildRetentionSweeper(options, limits,
            loggerFactory.CreateLogger<NoteMcpOperationRetentionSweeper>());
        using (recoveryServices)
        {
            var recovered = await recovery.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(1, recovered.OwnersScanned);
            Assert.Equal(0, recovered.FoldedResponses);
            Assert.Equal(0, recovered.FailedOwners);
        }

        Assert.False(await host.Db.NoteMcpUsagePublishPending.AnyAsync(x => x.OwnerId == owner));
        Assert.Equal(39_999, await host.Db.NoteMcpOperations.CountAsync(x =>
            x.OwnerId == owner && x.State == "completed" && x.ResponseJson != null));
        Assert.Equal(40_000, await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        var foldedAfterRecovery = await host.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestId);
        Assert.Null(foldedAfterRecovery.ResponseJson);
        Assert.Equal(purgedAt, foldedAfterRecovery.ResponsePurgedAt);

        var afterMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(39_999d, OwnerGauge(afterMetrics,
            "pim_native_note_mcp_retained_responses", owner));
        Assert.Equal(40_000d, OwnerGauge(afterMetrics,
            "pim_native_note_mcp_identities", owner));
        Assert.Equal(levelOneWarningsBefore,
            CapacityWarningCount(afterMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoWarningsBefore,
            CapacityWarningCount(afterMetrics, "identities"), 6);
        Assert.Equal(warningLogsBefore, WarningLogCount(host.Logs.Messages));
    }

    [SkippableFact]
    public async Task LevelTwoIdentityWarningFiresAtOneHundredSixtyThousandAndAdminShowsAction()
    {
        await using var host = await McpHost.CreateAsync();
        var seedNoteId = Guid.NewGuid();
        await host.SeedOperationRowsAsync(host.UserB, seedNoteId, 159_998, retained: false,
            DateTimeOffset.UtcNow);

        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("identity usage crossed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("retained full-response usage crossed", StringComparison.Ordinal));
        var beforeMetrics = await host.RestA.GetStringAsync("/metrics");
        var levelOneBefore = CapacityWarningCount(beforeMetrics, "retained_responses");
        var levelTwoBefore = CapacityWarningCount(beforeMetrics, "identities");

        async Task WriteAsync()
        {
            var noteId = Guid.NewGuid();
            var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
            var requestId = Guid.NewGuid();
            var uploaded = await host.CallAsync(host.McpBWrite, "upload_note_bundle", new
            {
                noteId,
                requestId = requestId.ToString("D"),
                packageBase64 = Convert.ToBase64String(Package(fixture)),
                promote = true,
            });
            Assert.False(uploaded.IsError, uploaded.Payload.GetRawText());
            var readBack = await host.ReadNoteAsync(host.McpBRead, noteId);
            Assert.Equal(noteId.ToString("D"),
                readBack.GetProperty("data").GetProperty("noteId").GetString());
        }

        // One real MCP write takes the owner from 159,998 to 159,999: still below level 2.
        await WriteAsync();
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("identity usage crossed", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("retained full-response usage crossed", StringComparison.Ordinal));
        var belowMetrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(levelOneBefore,
            CapacityWarningCount(belowMetrics, "retained_responses"), 6);
        Assert.Equal(levelTwoBefore, CapacityWarningCount(belowMetrics, "identities"), 6);
        Assert.Contains(
            $"pim_native_note_mcp_identities{{owner=\"{host.UserB:D}\"}} 159999",
            belowMetrics, StringComparison.Ordinal);
        var belowCapacity = await host.RestA.GetFromJsonAsync<JsonElement>(
            "/api/v1/admin/native-note-mcp-capacity");
        Assert.False(belowCapacity.GetProperty("data").GetProperty("manualInterventionRequired")
            .GetBoolean());

        // The second real write reaches 160,000 and must cross level 2 without rejecting.
        await WriteAsync();
        Assert.Contains(host.Logs.Messages, message =>
            message.Contains("identity usage crossed", StringComparison.Ordinal));
        Assert.Contains(host.Logs.Messages, message =>
            message.Contains("level-2", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Messages, message =>
            message.Contains("retained full-response usage crossed", StringComparison.Ordinal));

        var metrics = await host.RestA.GetStringAsync("/metrics");
        Assert.Equal(levelOneBefore,
            CapacityWarningCount(metrics, "retained_responses"), 6);
        Assert.Equal(levelTwoBefore + 1, CapacityWarningCount(metrics, "identities"), 6);
        Assert.Contains(
            $"pim_native_note_mcp_identities{{owner=\"{host.UserB:D}\"}} 160000",
            metrics, StringComparison.Ordinal);
        Assert.True(await host.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == host.UserB &&
                             x.State == "completed" &&
                             x.ResponseJson != null) < 40_000);

        var after = await host.RestA.GetFromJsonAsync<JsonElement>(
            "/api/v1/admin/native-note-mcp-capacity");
        var data = after.GetProperty("data");
        Assert.True(data.GetProperty("manualInterventionRequired").GetBoolean());
        Assert.Contains("导出", data.GetProperty("hint").GetString());
        var owner = data.GetProperty("owners").EnumerateArray()
            .Single(item => item.GetProperty("ownerId").GetGuid() == host.UserB);
        Assert.True(owner.GetProperty("identityWarning").GetBoolean());
        Assert.False(owner.GetProperty("retainedResponseWarning").GetBoolean());
        Assert.True(owner.GetProperty("identityCount").GetInt64() >= 160_000);

        var denied = await host.RestB.GetAsync("/api/v1/admin/native-note-mcp-capacity");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [SkippableFact]
    public async Task ConflictCandidatesCanBePromoted_AndLifecycleBlocksThenRestoresMutations()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var first = await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId));
        var second = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
        await host.SeedNoteAsync(host.UserA, second);

        var versions = await host.CallAsync(host.McpARead, "get_native_note_versions", new { noteId });
        Assert.False(versions.IsError);
        var data = versions.Payload.GetProperty("data");
        Assert.Equal(2, data.GetProperty("total").GetInt32());
        Assert.True(data.GetProperty("hasConflict").GetBoolean());
        Assert.Single(data.GetProperty("conflictCandidates").EnumerateArray());
        var headVersion = data.GetProperty("currentVersionId").GetGuid();
        var conflictVersion = data.GetProperty("conflictCandidates").EnumerateArray()
            .Single().GetProperty("versionId").GetGuid();
        Assert.NotEqual(headVersion, conflictVersion);
        var revision = data.GetProperty("revision").GetGuid();

        var stale = await host.CallAsync(host.McpAWrite, "promote_note_version", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = conflictVersion,
            expectedCurrentVersionId = headVersion,
            expectedRevision = Guid.NewGuid().ToString("D"),
        });
        Assert.True(stale.IsError);
        Assert.Equal(409, stale.Payload.GetProperty("code").GetInt32());

        var promoted = await host.CallAsync(host.McpAWrite, "promote_note_version", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = conflictVersion,
            expectedCurrentVersionId = headVersion,
            expectedRevision = revision.ToString("D"),
        });
        Assert.False(promoted.IsError);
        var promotedData = promoted.Payload.GetProperty("data").GetProperty("result");
        Assert.Equal(conflictVersion, promotedData.GetProperty("currentVersionId").GetGuid());
        var afterPromote = await host.CallAsync(host.McpARead, "get_native_note_versions", new { noteId });
        Assert.False(afterPromote.Payload.GetProperty("data").GetProperty("hasConflict").GetBoolean());

        var pending = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId);
        await host.Store.BeginAsync(host.UserA, pending.Request);
        var cancelRequestId = Guid.NewGuid().ToString("D");
        var cancelled = await host.CallAsync(host.McpAWrite, "cancel_native_note_upload", new
        {
            noteId, requestId = cancelRequestId, versionId = pending.Request.VersionId,
        });
        Assert.False(cancelled.IsError, cancelled.Payload.GetRawText());
        Assert.True(cancelled.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("removed").GetBoolean());
        var cancelReplay = await host.CallAsync(host.McpAWrite, "cancel_native_note_upload", new
        {
            noteId, requestId = cancelRequestId, versionId = pending.Request.VersionId,
        });
        Assert.True(cancelReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(2, (await host.CallAsync(host.McpARead, "get_native_note_versions",
                new { noteId })).Payload.GetProperty("data").GetProperty("total").GetInt32());

        var active = await host.ReadNoteAsync(host.McpARead, noteId);
        var activeRevision = active.GetProperty("data").GetProperty("revision").GetGuid();
        var deleteRequestId = Guid.NewGuid().ToString("D");
        var recycled = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId, requestId = deleteRequestId, expectedRevision = activeRevision.ToString("D"),
        });
        Assert.False(recycled.IsError, recycled.Payload.GetRawText());
        Assert.Equal("Recycled", recycled.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("status").GetString());
        var recycleReplay = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId, requestId = deleteRequestId, expectedRevision = activeRevision.ToString("D"),
        });
        Assert.True(recycleReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        var blockedRecycleUpload = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                packageBase64 = Convert.ToBase64String(Package(first)),
            });
        Assert.True(blockedRecycleUpload.IsError);
        Assert.Equal(409, blockedRecycleUpload.Payload.GetProperty("code").GetInt32());

        var recycledRevision = recycled.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("revision").GetGuid();
        var restored = await host.CallAsync(host.McpAWrite, "restore_note", new
        {
            noteId, requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = recycledRevision.ToString("D"),
        });
        Assert.False(restored.IsError);
        Assert.Equal("Active", restored.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("status").GetString());

        var restoredRevision = restored.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("revision").GetGuid();
        var deleted = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId, requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = restoredRevision.ToString("D"),
        });
        Assert.False(deleted.IsError);
        Assert.Equal("Recycled", deleted.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("status").GetString());
        Assert.Equal(0, (await host.CallAsync(host.McpARead, "get_native_notes", new { }))
            .Payload.GetProperty("data").GetProperty("total").GetInt32());
        Assert.Equal(1, (await host.CallAsync(host.McpARead, "get_native_notes",
                new { status = "Recycled" })).Payload.GetProperty("data").GetProperty("total").GetInt32());
        Assert.Equal("Recycled", (await host.ReadNoteAsync(host.McpARead, noteId))
            .GetProperty("data").GetProperty("status").GetString());

        var deletedRevision = deleted.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("revision").GetGuid();
        var missingRequestId = await host.RestA.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore", new
            {
                items = new[]
                {
                    new
                    { domain = "notes", type = "note", id = noteId, expectedRevision = deletedRevision },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, missingRequestId.StatusCode);

        var missingRevision = await host.RestA.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore", new
            {
                items = new[]
                {
                    new
                    { domain = "notes", type = "note", id = noteId, requestId = Guid.NewGuid() },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, missingRevision.StatusCode);
        Assert.Equal("Recycled", (await host.ReadNoteAsync(host.McpARead, noteId))
            .GetProperty("data").GetProperty("status").GetString());

        var failedRestoreBody = new
        {
            items = new[]
            {
                new
                {
                    domain = "notes",
                    type = "note",
                    id = noteId,
                    expectedRevision = Guid.NewGuid(),
                    requestId = Guid.NewGuid(),
                },
            },
        };
        var failedRestore = await host.RestA.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore", failedRestoreBody);
        Assert.Equal(HttpStatusCode.OK, failedRestore.StatusCode);
        using var failedRestoreJson = JsonDocument.Parse(
            await failedRestore.Content.ReadAsStringAsync());
        Assert.Equal("failed", failedRestoreJson.RootElement.GetProperty("data")
            .GetProperty("results")[0].GetProperty("status").GetString());

        var failedRestoreReplay = await host.RestA.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore", failedRestoreBody);
        Assert.Equal(HttpStatusCode.OK, failedRestoreReplay.StatusCode);
        using var failedReplayJson = JsonDocument.Parse(
            await failedRestoreReplay.Content.ReadAsStringAsync());
        Assert.Equal("failed", failedReplayJson.RootElement.GetProperty("data")
            .GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Equal("Recycled", (await host.ReadNoteAsync(host.McpARead, noteId))
            .GetProperty("data").GetProperty("status").GetString());

        var unifiedRestoreRequestId = Guid.NewGuid();
        var unifiedRestoreBody = new
        {
            items = new[]
            {
                new
                {
                    domain = "notes",
                    type = "note",
                    id = noteId,
                    expectedRevision = deletedRevision,
                    requestId = unifiedRestoreRequestId,
                },
            },
        };
        var unifiedRestore = await host.RestA.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore", unifiedRestoreBody);
        Assert.Equal(HttpStatusCode.OK, unifiedRestore.StatusCode);
        using var unifiedRestoreJson = JsonDocument.Parse(
            await unifiedRestore.Content.ReadAsStringAsync());
        var unifiedResult = unifiedRestoreJson.RootElement.GetProperty("data")
            .GetProperty("results")[0];
        Assert.Equal("succeeded", unifiedResult.GetProperty("status").GetString());
        Assert.False(unifiedResult.GetProperty("replayed").GetBoolean());

        var unifiedRestoreReplay = await host.RestA.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore", unifiedRestoreBody);
        Assert.Equal(HttpStatusCode.OK, unifiedRestoreReplay.StatusCode);
        using var unifiedReplayJson = JsonDocument.Parse(
            await unifiedRestoreReplay.Content.ReadAsStringAsync());
        var replayResult = unifiedReplayJson.RootElement.GetProperty("data")
            .GetProperty("results")[0];
        Assert.Equal("succeeded", replayResult.GetProperty("status").GetString());
        Assert.True(replayResult.GetProperty("replayed").GetBoolean());
        Assert.Equal(1, (await host.CallAsync(host.McpARead, "get_native_notes", new { }))
            .Payload.GetProperty("data").GetProperty("total").GetInt32());
    }

    [SkippableFact]
    public async Task VersionAndConflictReadsExposeIndependentContinuationPages()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId));
        await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId));
        await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId));

        var page = await host.CallAsync(host.McpARead, "get_native_note_versions", new
        {
            noteId,
            offset = 1,
            limit = 1,
            conflictOffset = 0,
            conflictLimit = 1,
            materialFileLimit = 1,
        });

        Assert.False(page.IsError, page.Payload.GetRawText());
        var data = page.Payload.GetProperty("data");
        Assert.Equal(3, data.GetProperty("total").GetInt32());
        Assert.Single(data.GetProperty("versions").EnumerateArray());
        Assert.Equal(1, data.GetProperty("versionOffset").GetInt32());
        Assert.Equal(1, data.GetProperty("versionLimit").GetInt32());
        Assert.True(data.GetProperty("versionHasMore").GetBoolean());
        Assert.Equal(2, data.GetProperty("versionNextOffset").GetInt32());
        var current = data.GetProperty("current");
        Assert.Single(current.GetProperty("files").EnumerateArray());
        Assert.Equal(1, current.GetProperty("filesLimit").GetInt32());
        Assert.True(current.GetProperty("filesHaveMore").GetBoolean());
        Assert.Equal(1, current.GetProperty("nextFilesOffset").GetInt32());
        Assert.Single(data.GetProperty("versions")[0].GetProperty("files").EnumerateArray());
        Assert.Equal(2, data.GetProperty("conflictTotal").GetInt32());
        Assert.Single(data.GetProperty("conflictCandidates").EnumerateArray());
        Assert.Equal(0, data.GetProperty("conflictOffset").GetInt32());
        Assert.Equal(1, data.GetProperty("conflictLimit").GetInt32());
        Assert.True(data.GetProperty("conflictHasMore").GetBoolean());
        Assert.Equal(1, data.GetProperty("conflictNextOffset").GetInt32());
        Assert.Equal(JsonValueKind.Object, data.GetProperty("current").ValueKind);

        var aggregatePage = await host.CallAsync(host.McpARead, "get_note", new
        {
            noteId,
            includeResults = false,
            versionLimit = 1,
            versionOffset = 1,
            conflictOffset = 0,
            conflictLimit = 1,
            materialFileLimit = 1,
        });

        Assert.False(aggregatePage.IsError, aggregatePage.Payload.GetRawText());
        var aggregateData = aggregatePage.Payload.GetProperty("data");
        Assert.Equal(3, aggregateData.GetProperty("versionTotal").GetInt32());
        Assert.Equal(1, aggregateData.GetProperty("versionOffset").GetInt32());
        Assert.True(aggregateData.GetProperty("versionHasMore").GetBoolean());
        Assert.Equal(2, aggregateData.GetProperty("versionNextOffset").GetInt32());
        Assert.Equal(2, aggregateData.GetProperty("conflictCandidateTotal").GetInt32());
        Assert.Equal(1, aggregateData.GetProperty("conflictCandidateLimit").GetInt32());
        Assert.True(aggregateData.GetProperty("conflictCandidateHasMore").GetBoolean());
        Assert.Equal(1, aggregateData.GetProperty("conflictCandidateNextOffset").GetInt32());
        Assert.Single(aggregateData.GetProperty("current").GetProperty("files").EnumerateArray());
        Assert.True(aggregateData.GetProperty("current").GetProperty("filesHaveMore").GetBoolean());

        var aggregateLastPage = await host.CallAsync(host.McpARead, "get_note", new
        {
            noteId,
            includeResults = false,
            versionLimit = aggregateData.GetProperty("versionLimit").GetInt32(),
            versionOffset = aggregateData.GetProperty("versionNextOffset").GetInt32(),
            conflictOffset = aggregateData.GetProperty("conflictCandidateNextOffset").GetInt32(),
            conflictLimit = aggregateData.GetProperty("conflictCandidateLimit").GetInt32(),
            materialFileLimit = 1,
        });
        Assert.False(aggregateLastPage.IsError, aggregateLastPage.Payload.GetRawText());
        var aggregateLastData = aggregateLastPage.Payload.GetProperty("data");
        Assert.False(aggregateLastData.GetProperty("versionHasMore").GetBoolean());
        Assert.False(aggregateLastData.GetProperty("conflictCandidateHasMore").GetBoolean());
        Assert.Single(aggregateLastData.GetProperty("versions").EnumerateArray());
        Assert.Single(aggregateLastData.GetProperty("conflictCandidates").EnumerateArray());
        Assert.True(aggregateLastData.GetProperty("versions")[0]
            .GetProperty("files").EnumerateArray().Any());
        Assert.True(aggregateLastData.GetProperty("conflictCandidates")[0]
            .GetProperty("files").EnumerateArray().Any());

        var lastPage = await host.CallAsync(host.McpARead, "get_native_note_versions", new
        {
            noteId,
            offset = data.GetProperty("versionNextOffset").GetInt32(),
            limit = data.GetProperty("versionLimit").GetInt32(),
            conflictOffset = data.GetProperty("conflictNextOffset").GetInt32(),
            conflictLimit = data.GetProperty("conflictLimit").GetInt32(),
            materialFileLimit = 1,
        });

        Assert.False(lastPage.IsError, lastPage.Payload.GetRawText());
        var lastData = lastPage.Payload.GetProperty("data");
        Assert.False(lastData.GetProperty("versionHasMore").GetBoolean());
        Assert.False(lastData.GetProperty("conflictHasMore").GetBoolean());
        Assert.Equal(JsonValueKind.Null, lastData.GetProperty("versionNextOffset").ValueKind);
        Assert.Equal(JsonValueKind.Null, lastData.GetProperty("conflictNextOffset").ValueKind);

        var materialFileIndexes = new Dictionary<Guid, HashSet<int>>();
        var materialFileTotals = new Dictionary<Guid, int>();
        var conflictVersionIds = new HashSet<Guid>();
        foreach (var initialMaterialPageData in new[] { data, lastData })
        {
            var materialFileOffset = 0;
            var materialPageData = initialMaterialPageData;
            while (true)
            {
                var nextMaterialOffsets = new List<int>();
                CaptureMaterialFiles(materialPageData.GetProperty("current"),
                    nextMaterialOffsets);
                foreach (var version in materialPageData.GetProperty("versions").EnumerateArray())
                    CaptureMaterialFiles(version, nextMaterialOffsets);
                foreach (var conflict in materialPageData.GetProperty("conflictCandidates").EnumerateArray())
                {
                    conflictVersionIds.Add(conflict.GetProperty("versionId").GetGuid());
                    CaptureMaterialFiles(conflict, nextMaterialOffsets);
                }

                if (nextMaterialOffsets.Count == 0) break;
                var nextMaterialFileOffset = nextMaterialOffsets.Min();
                Assert.True(nextMaterialFileOffset > materialFileOffset);
                materialFileOffset = nextMaterialFileOffset;
                var materialPage = await host.CallAsync(host.McpARead,
                    "get_native_note_versions", new
                    {
                        noteId,
                        offset = initialMaterialPageData.GetProperty("versionOffset").GetInt32(),
                        limit = initialMaterialPageData.GetProperty("versionLimit").GetInt32(),
                        conflictOffset = initialMaterialPageData.GetProperty("conflictOffset").GetInt32(),
                        conflictLimit = initialMaterialPageData.GetProperty("conflictLimit").GetInt32(),
                        materialFileOffset,
                        materialFileLimit = 1,
                    });
                Assert.False(materialPage.IsError, materialPage.Payload.GetRawText());
                materialPageData = materialPage.Payload.GetProperty("data");
            }
        }

        Assert.NotEmpty(materialFileTotals);
        Assert.Equal(data.GetProperty("total").GetInt32(), materialFileTotals.Count);
        Assert.Equal(data.GetProperty("conflictTotal").GetInt32(), conflictVersionIds.Count);
        foreach (var (versionId, totalFiles) in materialFileTotals)
            Assert.Equal(totalFiles, materialFileIndexes[versionId].Count);

        var pastEndPage = await host.CallAsync(host.McpARead,
            "get_native_note_versions", new
            {
                noteId,
                limit = 1,
                conflictLimit = 1,
                materialFileOffset = 10_000,
                materialFileLimit = 1,
            });
        Assert.False(pastEndPage.IsError, pastEndPage.Payload.GetRawText());
        var pastEndData = pastEndPage.Payload.GetProperty("data");
        var pastEndVersions = new List<JsonElement> { pastEndData.GetProperty("current") };
        pastEndVersions.AddRange(pastEndData.GetProperty("versions").EnumerateArray());
        pastEndVersions.AddRange(pastEndData.GetProperty("conflictCandidates").EnumerateArray());
        foreach (var version in pastEndVersions)
        {
            if (version.ValueKind != JsonValueKind.Object) continue;
            Assert.Equal(version.GetProperty("totalFiles").GetInt32(),
                version.GetProperty("filesOffset").GetInt32());
            Assert.Empty(version.GetProperty("files").EnumerateArray());
            Assert.False(version.GetProperty("filesHaveMore").GetBoolean());
            Assert.Equal(JsonValueKind.Null, version.GetProperty("nextFilesOffset").ValueKind);
        }

        void CaptureMaterialFiles(JsonElement version, List<int> nextMaterialOffsets)
        {
            if (version.ValueKind != JsonValueKind.Object) return;
            var versionId = version.GetProperty("versionId").GetGuid();
            var totalFiles = version.GetProperty("totalFiles").GetInt32();
            materialFileTotals[versionId] = totalFiles;
            if (!materialFileIndexes.TryGetValue(versionId, out var indexes))
            {
                indexes = [];
                materialFileIndexes.Add(versionId, indexes);
            }
            foreach (var file in version.GetProperty("files").EnumerateArray())
                indexes.Add(file.GetProperty("fileIndex").GetInt32());
            if (version.GetProperty("filesHaveMore").GetBoolean())
                nextMaterialOffsets.Add(version.GetProperty("nextFilesOffset").GetInt32());
        }
    }

    [SkippableFact]
    public async Task TagContinuationCanReadRemainingTagsInNoteScopedTagsOnlyMode()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        await host.Store.SetNoteTagsAsync(host.UserA, fixture.Request.NoteId,
            new SetNativeNoteTagsRequest(["alpha", "zeta"]));

        var first = await host.CallAsync(host.McpARead, "get_note", new
        {
            noteId = fixture.Request.NoteId,
            tagsOnly = true,
            tagLimit = 1,
        });
        Assert.False(first.IsError, first.Payload.GetRawText());
        var firstData = first.Payload.GetProperty("data");
        Assert.Equal(fixture.Request.NoteId, firstData.GetProperty("noteId").GetGuid());
        Assert.Equal(2, firstData.GetProperty("tagTotal").GetInt32());
        Assert.True(firstData.GetProperty("tagHasMore").GetBoolean());
        Assert.Equal(1, firstData.GetProperty("tagNextOffset").GetInt32());
        Assert.True(firstData.GetProperty("tagReadTagsOnly").GetBoolean());

        var second = await host.CallAsync(host.McpARead, "get_note", new
        {
            noteId = fixture.Request.NoteId,
            tagsOnly = true,
            tagOffset = firstData.GetProperty("tagNextOffset").GetInt32(),
            tagLimit = firstData.GetProperty("tagLimit").GetInt32(),
        });
        Assert.False(second.IsError, second.Payload.GetRawText());
        var secondData = second.Payload.GetProperty("data");
        Assert.Equal(fixture.Request.NoteId, secondData.GetProperty("noteId").GetGuid());
        Assert.False(secondData.GetProperty("tagHasMore").GetBoolean());
        Assert.Equal("zeta", secondData.GetProperty("tags")[0]
            .GetProperty("name").GetString());
    }

    [SkippableFact]
    public async Task ProcessingResultsAndSuggestionFailures_ExposeReceiptsWithoutFakingSuccess()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        var noteId = fixture.Request.NoteId;
        var versionId = fixture.Request.VersionId;

        var processing = await host.CallAsync(host.McpARead, "get_note_processing",
            new { noteId });
        Assert.False(processing.IsError);
        Assert.Equal("get_note_processing",
            processing.Payload.GetProperty("data").GetProperty("receipt")
                .GetProperty("operation").GetString());
        Assert.False(string.IsNullOrWhiteSpace(processing.Payload.GetProperty("data")
            .GetProperty("receipt").GetProperty("message").GetString()));

        var results = await host.CallAsync(host.McpARead, "get_note_result", new { noteId });
        Assert.False(results.IsError);
        Assert.Equal("get_note_result",
            results.Payload.GetProperty("data").GetProperty("receipt")
                .GetProperty("operation").GetString());
        Assert.Empty(results.Payload.GetProperty("data").GetProperty("artifacts").EnumerateArray());
        Assert.NotEqual("Completed",
            results.Payload.GetProperty("data").GetProperty("processing")
                .GetProperty("state").GetString());

        var start = await host.CallAsync(host.McpAWrite, "process_note", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = versionId.ToString("D"),
        });
        if (start.IsError)
        {
            Assert.Contains(start.Payload.GetProperty("code").GetInt32(), new[] { 409, 503 });
            Assert.False(start.Payload.TryGetProperty("data", out _));
        }
        else
        {
            var state = start.Payload.GetProperty("data").GetProperty("result")
                .GetProperty("state").GetString();
            Assert.NotEqual("Completed", state);
        }

        var afterStart = await host.CallAsync(host.McpARead, "get_note_processing",
            new { noteId });
        Assert.False(afterStart.IsError);
        var afterStartData = afterStart.Payload.GetProperty("data");
        Assert.Equal("get_note_processing",
            afterStartData.GetProperty("receipt").GetProperty("operation").GetString());
        var afterStartStatus = afterStartData.GetProperty("result");
        if (start.IsError)
        {
            Assert.True(
                !string.IsNullOrWhiteSpace(afterStartStatus.GetProperty("pendingReason").GetString())
                || afterStartStatus.GetProperty("issues").GetArrayLength() > 0,
                "A failed processing start must leave a visible pending reason or issue");
        }

        var retrySnapshot = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        var expectedRevision = retrySnapshot.Payload.GetProperty("data")
            .GetProperty("revision").GetGuid().ToString("D");
        var retry = await host.CallAsync(host.McpAWrite, "retry_note_processing", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = versionId.ToString("D"),
            expectedRevision,
            stepKeys = new[] { "complete_record" },
            consent = Consent(),
            acknowledgePossibleDuplicateCharge = true,
        });
        Assert.True(retry.IsError);
        Assert.Contains(retry.Payload.GetProperty("code").GetInt32(), new[] { 404, 409 });
        var retryWithoutSteps = await host.CallAsync(host.McpAWrite,
            "retry_note_processing", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                versionId = versionId.ToString("D"),
                expectedRevision,
                stepKeys = Array.Empty<string>(),
                consent = Consent(),
                acknowledgePossibleDuplicateCharge = false,
            });
        Assert.True(retryWithoutSteps.IsError);
        Assert.Equal(400, retryWithoutSteps.Payload.GetProperty("code").GetInt32());

        var adopt = await host.CallAsync(host.McpAWrite, "adopt_note_result", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            artifactId = Guid.NewGuid().ToString("D"),
            versionId = Guid.NewGuid().ToString("D"),
            expectedHeadRevision = Guid.NewGuid().ToString("D"),
            expectedContentSha256 = new string('0', 64),
        });
        Assert.True(adopt.IsError);
        Assert.Contains(adopt.Payload.GetProperty("code").GetInt32(), new[] { 404, 409 });

        var suggestions = await host.CallAsync(host.McpARead, "list_note_suggestions",
            new { noteId });
        Assert.False(suggestions.IsError);
        Assert.Equal(0, suggestions.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("total").GetInt32());

        var extraction = await host.CallAsync(host.McpAWrite,
            "generate_note_suggestions", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                artifactId = Guid.NewGuid().ToString("D"),
                versionId = Guid.NewGuid().ToString("D"),
                expectedContentSha256 = new string('0', 64),
                consent = Consent(),
                acknowledgePossibleCharge = true,
            });
        Assert.True(extraction.IsError);
        Assert.Contains(extraction.Payload.GetProperty("code").GetInt32(), new[] { 404, 409, 503 });

        var confirm = await host.CallAsync(host.McpAWrite, "confirm_note_suggestion", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            suggestionId = Guid.NewGuid().ToString("D"),
            expectedRevision = Guid.NewGuid().ToString("D"),
        });
        Assert.True(confirm.IsError);
        Assert.Equal(404, confirm.Payload.GetProperty("code").GetInt32());
        var dismiss = await host.CallAsync(host.McpAWrite, "dismiss_note_suggestion", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            suggestionId = Guid.NewGuid().ToString("D"),
            expectedRevision = Guid.NewGuid().ToString("D"),
        });
        Assert.True(dismiss.IsError);
        Assert.Equal(404, dismiss.Payload.GetProperty("code").GetInt32());
        Assert.Equal(0, (await host.CallAsync(host.McpARead, "list_note_suggestions",
                new { noteId })).Payload.GetProperty("data").GetProperty("result")
            .GetProperty("total").GetInt32());
    }

    [SkippableFact]
    public async Task AdoptAndSuggestionMutations_SucceedWithReceiptsAndIdempotentReplay()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        var noteId = fixture.Request.NoteId;

        var artifact = await host.DerivedStore.EnsureArtifactAsync(host.UserA, noteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var derivedVersionId = Guid.NewGuid();
        const string derivedContent = "# 采用测试\n\n已覆盖真实 PostgreSQL 派生版本。";
        await host.DerivedStore.AppendGeneratedAsync(host.UserA, artifact.ArtifactId,
            new NoteDerivedVersionDraft(
                derivedVersionId,
                NoteDerivedArtifactKind.CompleteRecord,
                null,
                null,
                fixture.Request.VersionId,
                null,
                derivedContent,
                new string('a', 64),
                new string('b', 64),
                "plan-v1",
                "prompt-v1",
                null,
                null,
                null,
                null,
                null),
            default);
        var publishedArtifact = await host.DerivedStore.GetArtifactAsync(host.UserA,
            artifact.ArtifactId, default);

        var firstContentPage = await host.CallAsync(host.McpARead,
            "get_note_result", new
            {
                noteId,
                artifactId = artifact.ArtifactId.ToString("D"),
                versionId = derivedVersionId.ToString("D"),
                contentOffset = 0,
                contentLimit = 2,
            });
        Assert.False(firstContentPage.IsError, firstContentPage.Payload.GetRawText());
        var firstContent = firstContentPage.Payload.GetProperty("data")
            .GetProperty("contents")[0];
        Assert.Equal("# ", firstContent.GetProperty("contentMarkdown").GetString());
        Assert.Equal(0, firstContent.GetProperty("contentOffset").GetInt32());
        Assert.True(firstContent.GetProperty("hasMoreContent").GetBoolean());
        var nextContentOffset = firstContent.GetProperty("nextContentOffset").GetInt32();
        Assert.Equal(2, nextContentOffset);

        var nextContentPage = await host.CallAsync(host.McpARead,
            "get_note_result", new
            {
                noteId,
                artifactId = artifact.ArtifactId.ToString("D"),
                versionId = derivedVersionId.ToString("D"),
                contentOffset = nextContentOffset,
                contentLimit = 100,
            });
        Assert.False(nextContentPage.IsError, nextContentPage.Payload.GetRawText());
        var nextContent = nextContentPage.Payload.GetProperty("data")
            .GetProperty("contents")[0];
        Assert.Equal(derivedContent[2..],
            nextContent.GetProperty("contentMarkdown").GetString());
        Assert.Equal(2, nextContent.GetProperty("contentOffset").GetInt32());
        Assert.False(nextContent.GetProperty("hasMoreContent").GetBoolean());

        var adoptRequestId = Guid.NewGuid();
        var adoptArgs = new
        {
            noteId,
            requestId = adoptRequestId.ToString("D"),
            artifactId = artifact.ArtifactId.ToString("D"),
            versionId = derivedVersionId.ToString("D"),
            expectedHeadRevision = publishedArtifact.HeadRevision.ToString("D"),
            expectedContentSha256 = firstContent.GetProperty("contentSha256").GetString(),
        };
        var staleContentHash = await host.CallAsync(host.McpAWrite,
            "adopt_note_result", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                artifactId = artifact.ArtifactId.ToString("D"),
                versionId = derivedVersionId.ToString("D"),
                expectedHeadRevision = publishedArtifact.HeadRevision.ToString("D"),
                expectedContentSha256 = new string('0', 64),
            });
        Assert.True(staleContentHash.IsError);
        Assert.Equal(409, staleContentHash.Payload.GetProperty("code").GetInt32());
        var adopted = await host.CallAsync(host.McpAWrite, "adopt_note_result", adoptArgs);
        Assert.False(adopted.IsError, adopted.Payload.GetRawText());
        var adoptedData = adopted.Payload.GetProperty("data");
        Assert.Equal("adopt_note_result",
            adoptedData.GetProperty("receipt").GetProperty("operation").GetString());
        Assert.False(adoptedData.GetProperty("receipt").GetProperty("replayed").GetBoolean());
        Assert.Equal(derivedVersionId,
            adoptedData.GetProperty("result").GetProperty("versionId").GetGuid());
        Assert.Equal(derivedVersionId,
            adoptedData.GetProperty("result").GetProperty("artifact")
                .GetProperty("headVersionId").GetGuid());
        Assert.False(adoptedData.GetProperty("result").GetProperty("hasConflict").GetBoolean());

        var adoptedReplay = await host.CallAsync(host.McpAWrite, "adopt_note_result",
            adoptArgs);
        Assert.False(adoptedReplay.IsError, adoptedReplay.Payload.GetRawText());
        Assert.True(adoptedReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(derivedVersionId, adoptedReplay.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("artifact").GetProperty("headVersionId").GetGuid());
        var adoptConflict = await host.CallAsync(host.McpAWrite, "adopt_note_result",
            new
            {
                noteId,
                requestId = adoptRequestId.ToString("D"),
                artifactId = artifact.ArtifactId.ToString("D"),
                versionId = Guid.NewGuid().ToString("D"),
                expectedHeadRevision = publishedArtifact.HeadRevision.ToString("D"),
                expectedContentSha256 = adoptArgs.expectedContentSha256,
            });
        Assert.True(adoptConflict.IsError);
        Assert.Equal(409, adoptConflict.Payload.GetProperty("code").GetInt32());

        var dismissTarget = await host.SeedSuggestionAsync(host.UserA, noteId, "待忽略建议");
        var dismissRequestId = Guid.NewGuid();
        var dismissArgs = new
        {
            noteId,
            requestId = dismissRequestId.ToString("D"),
            suggestionId = dismissTarget.SuggestionId.ToString("D"),
            expectedRevision = dismissTarget.Revision.ToString("D"),
        };
        var dismissed = await host.CallAsync(host.McpAWrite,
            "dismiss_note_suggestion", dismissArgs);
        Assert.False(dismissed.IsError, dismissed.Payload.GetRawText());
        Assert.Equal("Dismissed", dismissed.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("status").GetString());
        var dismissedReplay = await host.CallAsync(host.McpAWrite,
            "dismiss_note_suggestion", dismissArgs);
        Assert.True(dismissedReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());

        var confirmTarget = await host.SeedSuggestionAsync(host.UserA, noteId, "待确认建议");
        var confirmRequestId = Guid.NewGuid();
        var confirmArgs = new
        {
            noteId,
            requestId = confirmRequestId.ToString("D"),
            suggestionId = confirmTarget.SuggestionId.ToString("D"),
            expectedRevision = confirmTarget.Revision.ToString("D"),
        };
        var confirmed = await host.CallAsync(host.McpAWrite,
            "confirm_note_suggestion", confirmArgs);
        Assert.False(confirmed.IsError, confirmed.Payload.GetRawText());
        var confirmedResult = confirmed.Payload.GetProperty("data").GetProperty("result");
        Assert.Equal("Confirmed", confirmedResult.GetProperty("status").GetString());
        var taskId = confirmedResult.GetProperty("taskId").GetGuid();
        Assert.NotEqual(Guid.Empty, taskId);
        var confirmedReplay = await host.CallAsync(host.McpAWrite,
            "confirm_note_suggestion", confirmArgs);
        Assert.True(confirmedReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(taskId, confirmedReplay.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("taskId").GetGuid());

        var ownerBCannotConfirm = await host.CallAsync(host.McpBWrite,
            "confirm_note_suggestion", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                suggestionId = confirmTarget.SuggestionId.ToString("D"),
                expectedRevision = confirmedResult.GetProperty("revision").GetGuid().ToString("D"),
            });
        Assert.True(ownerBCannotConfirm.IsError);
        Assert.Equal(404, ownerBCannotConfirm.Payload.GetProperty("code").GetInt32());

        var suggestions = await host.CallAsync(host.McpARead, "list_note_suggestions",
            new { noteId });
        Assert.False(suggestions.IsError);
        Assert.Equal(2, suggestions.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("total").GetInt32());
    }

    [SkippableFact]
    public async Task RecycledNoteBlocksRestSuggestionMutationsAndStopsQueuedExtraction()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        var noteId = fixture.Request.NoteId;
        var snapshot = await host.Store.GetMcpSnapshotAsync(host.UserA, noteId, 1);
        await host.Store.RecycleAsync(host.UserA, noteId, snapshot.Revision);

        var extraction = new NoteTaskSuggestionExtractionEntity
        {
            UserId = host.UserA,
            RequestId = Guid.NewGuid(),
            RequestFingerprint = NoteTaskSuggestionService.Hash("recycled-rest"),
            NoteId = noteId,
            ArtifactId = Guid.NewGuid(),
            ArtifactVersionId = fixture.Request.VersionId,
            SourceContentSha256 = new string('a', 64),
            SourceInputSha256 = new string('b', 64),
            SourceManifestSha256 = new string('c', 64),
            SourceContentMarkdown = "recycled note content",
            ModelProfileId = Guid.NewGuid(),
            ModelRevision = Guid.NewGuid(),
            ModelEndpoint = "https://synthetic.invalid/v1",
            PromptVersion = NoteTaskSuggestionPrompt.Version,
            Status = NoteTaskSuggestionExtractionStatuses.Queued,
        };
        var suggestion = new NoteTaskSuggestionEntity
        {
            UserId = host.UserA,
            ExtractionId = extraction.Id,
            NoteId = noteId,
            ArtifactId = extraction.ArtifactId,
            ArtifactVersionId = extraction.ArtifactVersionId,
            SourceContentSha256 = extraction.SourceContentSha256,
            SourceInputSha256 = extraction.SourceInputSha256,
            SourceManifestSha256 = extraction.SourceManifestSha256,
            Title = "回收站建议",
            Kind = NoteTaskSuggestionKinds.Task,
            Priority = 5,
            Status = NoteTaskSuggestionStatuses.Draft,
        };
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AddRange(extraction, suggestion);
            await db.SaveChangesAsync();
        }

        var start = new StartNoteTaskSuggestionExtractionRequest(
            Guid.NewGuid(), host.UserA, noteId, extraction.ArtifactId,
            fixture.Request.VersionId, extraction.SourceContentSha256,
            new NoteDerivedGenerationConsent(
                Guid.NewGuid(), Guid.NewGuid(), "https://text.invalid/v1", true),
            AcknowledgePossibleCharge: true);
        var extractionResponse = await host.RestA.PostAsJsonAsync(
            "/api/v1/native-notes/task-suggestions/extractions", start);
        Assert.Equal(HttpStatusCode.Conflict, extractionResponse.StatusCode);
        Assert.Equal(40901,
            (await extractionResponse.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        var update = new StringContent(JsonSerializer.Serialize(new
        {
            expectedRevision = suggestion.Revision,
            title = "不应写入",
            priority = 9,
        }), Encoding.UTF8, "application/json");
        var updateResponse = await host.RestA.PutAsync(
            $"/api/v1/native-notes/task-suggestions/{suggestion.Id}", update);
        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);

        var confirmResponse = await host.RestA.PostAsJsonAsync(
            $"/api/v1/native-notes/task-suggestions/{suggestion.Id}/confirm",
            new ConfirmNoteTaskSuggestionRequest(Guid.NewGuid(), suggestion.Revision));
        Assert.Equal(HttpStatusCode.Conflict, confirmResponse.StatusCode);

        var dismissResponse = await host.RestA.PostAsJsonAsync(
            $"/api/v1/native-notes/task-suggestions/{suggestion.Id}/dismiss",
            new DismissNoteTaskSuggestionRequest(suggestion.Revision));
        Assert.Equal(HttpStatusCode.Conflict, dismissResponse.StatusCode);

        using (var scope = host.Factory.Services.CreateScope())
        {
            var job = scope.ServiceProvider
                .GetRequiredService<NoteTaskSuggestionExtractionJob>();
            await job.RunAsync(host.UserA, extraction.Id, default);
        }

        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var stopped = await db.Set<NoteTaskSuggestionExtractionEntity>()
                .AsNoTracking().SingleAsync(x => x.Id == extraction.Id);
            Assert.Equal(NoteTaskSuggestionExtractionStatuses.Failed, stopped.Status);
            Assert.Equal("note_recycled", stopped.ErrorCode);
            var unchanged = await db.Set<NoteTaskSuggestionEntity>()
                .AsNoTracking().SingleAsync(x => x.Id == suggestion.Id);
            Assert.Equal(NoteTaskSuggestionStatuses.Draft, unchanged.Status);
            Assert.Equal("回收站建议", unchanged.Title);
            Assert.Equal(1, await db.Set<NoteTaskSuggestionExtractionEntity>()
                .CountAsync(x => x.UserId == host.UserA && x.NoteId == noteId));
        }

        await host.Store.RestoreAsync(host.UserA, noteId, null);
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var afterRestore = await db.Set<NoteTaskSuggestionExtractionEntity>()
                .AsNoTracking().SingleAsync(x => x.Id == extraction.Id);
            Assert.Equal(NoteTaskSuggestionExtractionStatuses.Failed, afterRestore.Status);
        }
    }

    [SkippableFact]
    public async Task EventSuggestion_AllDayAndReminderFieldsPersistThroughMcpConfirmation()
    {
        await using var host = await McpHost.CreateAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);
        var suggestion = await host.SeedSuggestionAsync(host.UserA, fixture.Request.NoteId,
            "全天课程", NoteTaskSuggestionKinds.Event);
        var startDate = new DateOnly(2026, 12, 28);
        var endDate = new DateOnly(2026, 12, 29);
        var updated = await host.CallAsync(host.McpAWrite, "update_note_suggestion", new
        {
            noteId = fixture.Request.NoteId.ToString("D"),
            suggestionId = suggestion.SuggestionId.ToString("D"),
            requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = suggestion.Revision.ToString("D"),
            title = "全天课程",
            description = "全天安排",
            priority = 5,
            due = (DateTimeOffset?)null,
            taskBookId = (Guid?)null,
            calendarId = (Guid?)null,
            start = (DateTimeOffset?)null,
            end = (DateTimeOffset?)null,
            timeZoneId = "Asia/Shanghai",
            allDay = true,
            allDayStartDate = startDate.ToString("yyyy-MM-dd"),
            allDayEndDateExclusive = endDate.ToString("yyyy-MM-dd"),
            isReminderOn = true,
            reminderMinutesBeforeStart = 30,
        });
        Assert.False(updated.IsError, updated.Payload.GetRawText());
        var result = updated.Payload.GetProperty("data").GetProperty("result");
        Assert.True(result.GetProperty("allDay").GetBoolean());
        Assert.Equal(startDate, DateOnly.Parse(result.GetProperty("allDayStartDate").GetString()!));
        Assert.Equal(endDate, DateOnly.Parse(result.GetProperty("allDayEndDateExclusive").GetString()!));
        Assert.True(result.GetProperty("isReminderOn").GetBoolean());
        Assert.Equal(30, result.GetProperty("reminderMinutesBeforeStart").GetInt32());

        var confirmed = await host.CallAsync(host.McpAWrite, "confirm_note_suggestion", new
        {
            noteId = fixture.Request.NoteId.ToString("D"),
            suggestionId = suggestion.SuggestionId.ToString("D"),
            requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = result.GetProperty("revision").GetString(),
        });
        Assert.False(confirmed.IsError, confirmed.Payload.GetRawText());
        var eventId = confirmed.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("eventId").GetGuid();
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var created = await db.Set<EventEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == eventId);
        Assert.True(created.IsAllDay);
        Assert.Equal(startDate, created.AllDayStartDate);
        Assert.Equal(endDate, created.AllDayEndDateExclusive);
        Assert.True(created.IsReminderOn);
        Assert.Equal(30, created.ReminderMinutesBeforeStart);
    }

    [SkippableFact]
    public async Task HeadOnlyPromotionInvalidatesRevisionAndRejectsStaleLifecycleCas()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var first = await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId));
        var second = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId,
            baseId: first.Request.VersionId);
        await host.SeedNoteAsync(host.UserA, second, makeCurrent: false);

        var before = await host.CallAsync(host.McpARead, "get_native_note_versions", new { noteId });
        Assert.False(before.IsError, before.Payload.GetRawText());
        var beforeData = before.Payload.GetProperty("data");
        Assert.Equal(first.Request.VersionId, beforeData.GetProperty("currentVersionId").GetGuid());
        Assert.Equal(2, beforeData.GetProperty("total").GetInt32());
        Assert.False(beforeData.GetProperty("hasConflict").GetBoolean());
        var staleRevision = beforeData.GetProperty("revision").GetGuid();
        var secondState = beforeData.GetProperty("versions").EnumerateArray()
            .Single(item => item.GetProperty("versionId").GetGuid() == second.Request.VersionId);
        Assert.Equal("Uploaded", secondState.GetProperty("phase").GetString());
        Assert.False(secondState.GetProperty("hasConflict").GetBoolean());

        var promoted = await host.CallAsync(host.McpAWrite, "promote_note_version", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = second.Request.VersionId,
            expectedCurrentVersionId = first.Request.VersionId,
            expectedRevision = staleRevision.ToString("D"),
        });
        Assert.False(promoted.IsError, promoted.Payload.GetRawText());
        var promotedRevision = promoted.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("revision").GetGuid();

        var after = await host.CallAsync(host.McpARead, "get_native_note_versions", new { noteId });
        Assert.False(after.IsError, after.Payload.GetRawText());
        var afterData = after.Payload.GetProperty("data");
        Assert.Equal(second.Request.VersionId, afterData.GetProperty("currentVersionId").GetGuid());
        var newRevision = afterData.GetProperty("revision").GetGuid();
        Assert.NotEqual(staleRevision, newRevision);
        Assert.Equal(newRevision, promotedRevision);
        Assert.False(afterData.GetProperty("hasConflict").GetBoolean());
        Assert.Equal("Uploaded", afterData.GetProperty("versions").EnumerateArray()
            .Single(item => item.GetProperty("versionId").GetGuid() == second.Request.VersionId)
            .GetProperty("phase").GetString());

        var staleRecycle = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = staleRevision.ToString("D"),
        });
        Assert.True(staleRecycle.IsError);
        Assert.Equal(409, staleRecycle.Payload.GetProperty("code").GetInt32());

        var recycled = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            expectedRevision = newRevision.ToString("D"),
        });
        Assert.False(recycled.IsError, recycled.Payload.GetRawText());
        Assert.Equal("Recycled", recycled.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("status").GetString());
        var afterRecycle = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.Equal(second.Request.VersionId,
            afterRecycle.Payload.GetProperty("data").GetProperty("currentVersionId").GetGuid());
    }

    [SkippableFact]
    public async Task TextOnlyProcessingStartsAndRetriesFailedStepWithIdempotentReceipt()
    {
        await using var host = await McpHost.CreateAsync();
        await host.ConfigureTextModelAsync();
        var fixture = await host.SeedNoteAsync(host.UserA, TextOnlyFixture(Guid.NewGuid()));
        var noteId = fixture.Request.NoteId;
        var versions = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        var revision = versions.Payload.GetProperty("data").GetProperty("revision").GetGuid();
        var blockedStart = await host.CallAsync(host.McpAWrite,
            "process_note", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                versionId = fixture.Request.VersionId.ToString("D"),
                expectedRevision = revision.ToString("D"),
            });
        Assert.True(blockedStart.IsError, blockedStart.Payload.GetRawText());
        Assert.Equal(409, blockedStart.Payload.GetProperty("code").GetInt32());
        Assert.Empty(await host.DerivedStore.ListTasksAsync(host.UserA, noteId, default));
        await host.AuthorizeProcessingAsync();

        var startArgs = new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = fixture.Request.VersionId.ToString("D"),
            expectedRevision = revision.ToString("D"),
        };
        var started = await host.CallAsync(host.McpAWrite, "process_note",
            startArgs);
        Assert.False(started.IsError, started.Payload.GetRawText());
        var startedData = started.Payload.GetProperty("data");
        Assert.Equal("process_note",
            startedData.GetProperty("receipt").GetProperty("operation").GetString());
        Assert.False(startedData.GetProperty("receipt").GetProperty("replayed").GetBoolean());
        var startedStatus = startedData.GetProperty("result");
        Assert.Equal(fixture.Request.VersionId, startedStatus.GetProperty("versionId").GetGuid());
        Assert.NotEqual("Completed", startedStatus.GetProperty("state").GetString());
        Assert.NotEqual("NotApplicable",
            startedStatus.GetProperty("organization").GetProperty("state").GetString());
        var startedOrganizationRevision = startedStatus.GetProperty("organization")
            .GetProperty("revision").GetGuid();
        Assert.NotEqual(Guid.Empty, startedOrganizationRevision);

        var startedReplay = await host.CallAsync(host.McpAWrite,
            "process_note", startArgs);
        Assert.False(startedReplay.IsError, startedReplay.Payload.GetRawText());
        Assert.True(startedReplay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());

        var tasks = await host.DerivedStore.ListTasksAsync(host.UserA, noteId, default);
        var task = Assert.Single(tasks);
        Assert.False(task.Blocked);
        Assert.NotEmpty(task.Steps);
        var failedKey = task.Steps[0].Key;
        var failedSelector = NativeNoteMcpService.MapProcessingItemKey("organization", failedKey);
        var taskId = task.Request.TaskId;
        var updated = await host.DerivedStore.UpdateTaskAsync(host.UserA, taskId, state =>
        {
            var attempt = state.Steps.Single(step => step.Key == failedKey).Attempts[^1];
            attempt.Status = "Failed";
            attempt.ErrorCode = "synthetic_failure";
            attempt.ErrorMessage = "synthetic focused retry input";
        }, default);
        Assert.Equal(startedOrganizationRevision, task.Revision);
        Assert.NotEqual(task.Revision, updated.Revision);
        var duplicateTaskId = Guid.NewGuid();
        var taskFolder = Path.Combine(host.NativeNotesRoot, "derived", host.UserA.ToString("D"),
            "tasks");
        var taskPath = Path.Combine(taskFolder, taskId.ToString("D") + ".json");
        var duplicatePath = Path.Combine(taskFolder, duplicateTaskId.ToString("D") + ".json");
        var duplicate = JsonNode.Parse(await File.ReadAllTextAsync(taskPath))!.AsObject();
        duplicate["request"]!["taskId"] = duplicateTaskId.ToString("D");
        duplicate["createdAt"] = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O");
        await File.WriteAllTextAsync(duplicatePath, duplicate.ToJsonString());
        var consent = updated.Request.Consent;
        var retryConsent = new
        {
            modelId = consent.ModelId.ToString("D"),
            modelRevision = consent.ModelRevision.ToString("D"),
            endpoint = consent.Endpoint,
            confirmed = true,
        };
        var staleRetry = await host.CallAsync(host.McpAWrite,
            "retry_note_processing", new
            {
                noteId,
                requestId = Guid.NewGuid().ToString("D"),
                versionId = fixture.Request.VersionId.ToString("D"),
                expectedRevision = startedOrganizationRevision.ToString("D"),
                stepKeys = new[] { failedSelector },
                consent = retryConsent,
                acknowledgePossibleDuplicateCharge = true,
            });
        Assert.True(staleRetry.IsError, staleRetry.Payload.GetRawText());
        Assert.Equal(409, staleRetry.Payload.GetProperty("code").GetInt32());
        var afterStale = await host.DerivedStore.ReadTaskAsync(host.UserA, taskId, default);
        Assert.Equal(updated.Revision, afterStale.Revision);

        var currentProcessing = await host.CallAsync(host.McpARead,
            "get_note_processing", new
            {
                noteId,
                versionId = fixture.Request.VersionId.ToString("D"),
            });
        Assert.False(currentProcessing.IsError, currentProcessing.Payload.GetRawText());
        var currentRevision = currentProcessing.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("organization").GetProperty("revision")
            .GetGuid();
        Assert.Equal(updated.Revision, currentRevision);
        var retryArgs = new
        {
            noteId,
            requestId = Guid.NewGuid().ToString("D"),
            versionId = fixture.Request.VersionId.ToString("D"),
            expectedRevision = currentRevision.ToString("D"),
            stepKeys = new[] { failedSelector },
            consent = retryConsent,
            acknowledgePossibleDuplicateCharge = true,
        };
        var retried = await host.CallAsync(host.McpAWrite, "retry_note_processing",
            retryArgs);
        Assert.False(retried.IsError, retried.Payload.GetRawText());
        var retriedData = retried.Payload.GetProperty("data");
        Assert.Equal("retry_note_processing",
            retriedData.GetProperty("receipt").GetProperty("operation").GetString());
        Assert.False(retriedData.GetProperty("receipt").GetProperty("replayed").GetBoolean());
        var retriedProcessing = retriedData.GetProperty("result").GetProperty("processing");
        Assert.Equal(fixture.Request.VersionId,
            retriedProcessing.GetProperty("versionId").GetGuid());
        Assert.NotEqual("Completed", retriedProcessing.GetProperty("state").GetString());
        var organization = retriedProcessing.GetProperty("organization");
        Assert.True(organization.GetProperty("failedItems").GetInt32() >= 0);
        Assert.DoesNotContain("taskId", retriedData.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("attemptId", retriedData.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stepId", retriedData.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var replay = await host.CallAsync(host.McpAWrite, "retry_note_processing",
            retryArgs);
        Assert.False(replay.IsError, replay.Payload.GetRawText());
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        var afterReplay = await host.DerivedStore.ReadTaskAsync(host.UserA, taskId, default);
        Assert.Equal(2, afterReplay.Steps.Single(step => step.Key == failedKey).Attempts.Count);
        var duplicateAfterRetry = await host.DerivedStore.ReadTaskAsync(host.UserA,
            duplicateTaskId, default);
        Assert.Equal(updated.Revision, duplicateAfterRetry.Revision);
    }

    [SkippableFact]
    public async Task ProcessNoteAcceptsExplicitOrganizationModelForRecordedMaterial()
    {
        await using var host = await McpHost.CreateAsync();
        var model = await host.ConfigureTextModelAsync(includeVision: true);
        await host.AuthorizeProcessingAsync();
        var fixture = await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 160));

        var started = await host.CallAsync(host.McpAWrite, "process_note", new
        {
            noteId = fixture.Request.NoteId,
            versionId = fixture.Request.VersionId,
            requestId = Guid.NewGuid(),
            domains = new[] { "organization" },
            organizationModelId = model,
        });

        Assert.False(started.IsError, started.Payload.GetRawText());
        var task = await host.DerivedStore.TryReadInitialForVersionAsync(host.UserA,
            fixture.Request.VersionId, CancellationToken.None);
        Assert.NotNull(task);
        Assert.Equal(model, task!.Request.Consent.ModelId);
    }

    [SkippableFact]
    public async Task AutomaticProcessingPreservesSingleDomainMcpSelection()
    {
        await using var host = await McpHost.CreateAsync();
        await host.ConfigureProcessingModelsAsync();
        await host.AuthorizeProcessingAsync();
        var fixture = await host.SeedNoteAsync(host.UserA);

        var start = await host.CallAsync(host.McpAWrite, "process_note", new
        {
            noteId = fixture.Request.NoteId,
            versionId = fixture.Request.VersionId.ToString("D"),
            requestId = Guid.NewGuid().ToString("D"),
            domains = new[] { "organization" },
        });
        Assert.False(start.IsError, start.Payload.GetRawText());
        var result = start.Payload.GetProperty("data").GetProperty("result");
        Assert.Equal("idle", result.GetProperty("asr").GetProperty("state").GetString());
        Assert.NotEqual("idle", result.GetProperty("organization")
            .GetProperty("state").GetString());

        var processing = host.Factory.Services.GetRequiredService<NoteProcessingService>();
        _ = await processing.TryAutoStartAfterCompletionAsync(host.UserA,
            fixture.Request.VersionId, CancellationToken.None);

        var store = host.Factory.Services.GetRequiredService<NoteProcessingStore>();
        var record = await store.ReadAsync(host.UserA,
            NoteProcessingIdentity.Processing(host.UserA, fixture.Request.VersionId),
            CancellationToken.None);
        Assert.Equal(false, record.AsrRequested);
        Assert.Equal(true, record.OrganizationRequested);
        Assert.Null(record.AsrTaskId);
        Assert.NotNull(record.DerivedTaskId);
    }

    [SkippableFact]
    public async Task McpQualityRetryUsesSingleSegmentG07ChildAndReplaysSafely()
    {
        await using var host = await McpHost.CreateAsync();
        await host.ConfigureProcessingModelsAsync();
        await host.AuthorizeProcessingAsync();
        var fixture = await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create());

        var started = await host.CallAsync(host.McpAWrite, "process_note", new
        {
            noteId = fixture.Request.NoteId,
            versionId = fixture.Request.VersionId,
            requestId = Guid.NewGuid(),
            recordingScope = "all_recordings",
            domains = new[] { "asr" },
        });
        Assert.False(started.IsError, started.Payload.GetRawText());
        var asrTasks = host.Factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var parent = await asrTasks.TryReadInitialForVersionAsync(host.UserA,
            fixture.Request.VersionId, CancellationToken.None)
            ?? throw new InvalidOperationException("process_note did not create an ASR task");
        var parentUpdated = await asrTasks.UpdateAsync(host.UserA, parent.Request.TaskId, state =>
        {
            var step = Assert.Single(state.Steps);
            step.Current.Status = "Succeeded";
            step.MachineTranscript = "原成功转写";
            step.DisplayedTranscript = "原成功转写";
        }, CancellationToken.None);
        var requestId = Guid.NewGuid();
        var consent = parent.Request.Consent!;
        var arguments = new
        {
            noteId = fixture.Request.NoteId,
            versionId = fixture.Request.VersionId,
            requestId,
            expectedRevision = parentUpdated.Revision,
            domains = new[] { "asr" },
            segmentIndexes = new[] { 0 },
            asrConsent = new
            {
                modelId = consent.ModelId,
                modelRevision = consent.ModelRevision,
                endpoint = consent.Endpoint,
                presetId = consent.PresetId,
                presetVersion = consent.PresetVersion,
                confirmed = true,
            },
            acknowledgePossibleDuplicateCharge = true,
        };

        var retried = await host.CallAsync(host.McpAWrite, "retry_note_processing", arguments);
        Assert.False(retried.IsError, retried.Payload.GetRawText());
        var parentAfterRetry = await asrTasks.ReadAsync(host.UserA, parent.Request.TaskId,
            CancellationToken.None);
        var segment = Assert.Single(parentAfterRetry.Steps);
        var childId = Assert.IsType<Guid>(segment.SegmentRetryTaskId);
        var child = await asrTasks.ReadAsync(host.UserA, childId, CancellationToken.None);
        Assert.Equal(parent.Request.TaskId, child.Request.ParentTaskId);
        Assert.Equal(0, child.SegmentRetry!.SourceIndex);
        Assert.Equal("原成功转写", segment.DisplayedTranscript);

        var replay = await host.CallAsync(host.McpAWrite, "retry_note_processing", arguments);
        Assert.False(replay.IsError, replay.Payload.GetRawText());
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        var parentAfterReplay = await asrTasks.ReadAsync(host.UserA, parent.Request.TaskId,
            CancellationToken.None);
        Assert.Equal(childId, Assert.Single(parentAfterReplay.Steps).SegmentRetryTaskId);
    }

    [SkippableFact]
    public async Task DefaultMcpRetrySkipsNoContentSegmentsAndRetriesFailedWork()
    {
        await using var host = await McpHost.CreateAsync();
        await host.ConfigureProcessingModelsAsync();
        await host.AuthorizeProcessingAsync();
        var fixture = await host.SeedNoteAsync(host.UserA,
            NoteMaterialUploadStoreTests.Fixture.Create([160, 160]));
        var started = await host.CallAsync(host.McpAWrite, "process_note", new
        {
            noteId = fixture.Request.NoteId,
            versionId = fixture.Request.VersionId,
            requestId = Guid.NewGuid(),
            recordingScope = "all_recordings",
            domains = new[] { "asr" },
        });
        Assert.False(started.IsError, started.Payload.GetRawText());
        var asrTasks = host.Factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var task = await asrTasks.TryReadInitialForVersionAsync(host.UserA,
            fixture.Request.VersionId, CancellationToken.None)
            ?? throw new InvalidOperationException("process_note did not create an ASR task");
        task = await asrTasks.UpdateAsync(host.UserA, task.Request.TaskId, state =>
        {
            state.Steps[0].NoContentMarked = true;
            state.Steps[0].NoContentOperationId = Guid.NewGuid();
            state.Steps[0].Current.Status = "NoContent";
            state.Steps[1].Current.Status = "Failed";
            state.Steps[1].Current.ErrorMessage = "synthetic failed segment";
        }, CancellationToken.None);
        var consent = task.Request.Consent!;
        var retried = await host.CallAsync(host.McpAWrite, "retry_note_processing", new
        {
            noteId = fixture.Request.NoteId,
            versionId = fixture.Request.VersionId,
            requestId = Guid.NewGuid(),
            expectedRevision = task.Revision,
            asrConsent = new
            {
                modelId = consent.ModelId,
                modelRevision = consent.ModelRevision,
                endpoint = consent.Endpoint,
                presetId = consent.PresetId,
                presetVersion = consent.PresetVersion,
                confirmed = true,
            },
            acknowledgePossibleDuplicateCharge = true,
        });

        Assert.False(retried.IsError, retried.Payload.GetRawText());
        var after = await asrTasks.ReadAsync(host.UserA, task.Request.TaskId,
            CancellationToken.None);
        Assert.True(after.Steps[0].NoContentMarked);
        Assert.Equal("NoContent", after.Steps[0].Current.Status);
        Assert.Equal(task.Steps[1].Attempts.Count + 1, after.Steps[1].Attempts.Count);
        Assert.Equal("Queued", after.Steps[1].Current.Status);
    }

    private static object Consent() => new
    {
        modelId = Guid.NewGuid().ToString("D"),
        modelRevision = Guid.NewGuid().ToString("D"),
        endpoint = "https://synthetic.invalid/v1",
        confirmed = true,
    };

    private static byte[] Package(NoteMaterialUploadStoreTests.Fixture fixture,
        string? extraEntry = null, bool includeMaterialVersionJson = true,
        bool includeMaterialsJson = true)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (includeMaterialVersionJson)
                AddEntry(archive, "material-version.json",
                    Encoding.UTF8.GetBytes(fixture.Request.InputJson));
            if (includeMaterialsJson)
                AddEntry(archive, "materials.json",
                    Encoding.UTF8.GetBytes(fixture.Request.ManifestJson));
            using var manifest = JsonDocument.Parse(fixture.Request.ManifestJson);
            var index = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
                AddEntry(archive, file.GetProperty("path").GetString()!, fixture.Content[index++]);
            if (extraEntry is not null)
                AddEntry(archive, extraEntry, Encoding.UTF8.GetBytes("escape"));
        }
        return output.ToArray();
    }

    private static NoteMaterialUploadStoreTests.Fixture TextOnlyFixture(Guid noteId,
        Guid? baseVersionId = null)
    {
        var versionId = Guid.NewGuid();
        var blockId = Guid.NewGuid();
        const string text = "## 处理测试\n\n这是仅文本的固定材料，不依赖任何外部 AI 调用。";
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title = "处理测试笔记",
            revision = 1,
            createdAtMillis = 1,
            blocks = new[]
            {
                new { id = blockId.ToString("D"), kind = "markdown", text },
            },
        });
        // Keep the note JSON byte-for-byte identical to the embedded note object so the
        // manifest inputSha256 matches what NoteMaterialManifestValidator reads back.
        var inputJson =
            $"{{\"schemaVersion\":1,\"id\":\"{versionId:D}\",\"createdAtMillis\":1," +
            $"\"note\":{noteJson},\"recordings\":[]}}";
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(text);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = 1,
            inputSha256 = Sha256(Encoding.UTF8.GetBytes(inputJson)),
            files = new[]
            {
                new
                {
                    path = "note.json",
                    kind = "Document",
                    sha256 = Sha256(noteBytes),
                    sizeBytes = noteBytes.Length,
                },
                new
                {
                    path = "document.md",
                    kind = "Markdown",
                    sha256 = Sha256(markdownBytes),
                    sizeBytes = markdownBytes.Length,
                },
            },
        });
        return new(
            new BeginNoteMaterialUploadRequest(versionId, noteId, baseVersionId, inputJson,
                manifestJson, true),
            [noteBytes, markdownBytes]);
    }

    private static void AddEntry(ZipArchive archive, string path, byte[] content)
    {
        var entry = archive.CreateEntry(path);
        using var stream = entry.Open();
        stream.Write(content);
    }

    private static Dictionary<string, byte[]> ReadZip(byte[] zipBytes)
    {
        using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var output = new MemoryStream();
            stream.CopyTo(output);
            result[entry.FullName] = output.ToArray();
        }
        return result;
    }

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static double CapacityWarningCount(string metrics, string level)
    {
        var prefix = $"pim_native_note_mcp_capacity_warnings_total{{level=\"{level}\"}} ";
        foreach (var raw in metrics.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return double.Parse(line[prefix.Length..], CultureInfo.InvariantCulture);
        }
        return 0;
    }

    private static double OwnerGauge(string metrics, string name, Guid owner)
    {
        var prefix = $"{name}{{owner=\"{owner:D}\"}} ";
        foreach (var raw in metrics.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return double.Parse(line[prefix.Length..], CultureInfo.InvariantCulture);
        }
        Assert.Fail($"Metric {name} for owner {owner:D} was not exposed");
        return 0;
    }

    private static HttpRequestMessage Rpc(string method, object @params)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method,
                @params,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return request;
    }

    private static JsonElement ReadRpc(HttpResponseMessage response)
    {
        var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
        var data = text.Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(data is null ? text : data[5..].Trim());
        return document.RootElement.Clone();
    }

    private static NativeNoteMcpOperationResultDto<string> SyntheticResult(Guid owner,
        Guid noteId, Guid requestId)
        => new(
            new NativeNoteMcpReceiptDto(
                NoteMcpOperationStore.BuildOperationId(owner, "test_operation", requestId),
                "test_operation", noteId, null, "applied", false, DateTimeOffset.UtcNow, "ok"),
            "ok");

    private static int WarningLogCount(IReadOnlyList<string> messages)
        => messages.Count(message =>
            message.Contains("crossed the level-1 80% warning threshold",
                StringComparison.Ordinal) ||
            message.Contains("crossed the level-2 80% warning threshold",
                StringComparison.Ordinal));

    private static (NoteMcpOperationRetentionSweeper Sweeper, ServiceProvider Services)
        BuildRetentionSweeper(DbContextOptions<PimDbContext> options,
            NoteMcpOperationOptions limits,
            ILogger<NoteMcpOperationRetentionSweeper> logger,
            Func<INoteMcpOperationLedger>? createLedger = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<INoteMcpOperationLedger>(_ =>
            createLedger?.Invoke() ?? new PostgresNoteMcpOperationLedger(options, limits));
        var provider = services.BuildServiceProvider();
        var sweeper = new NoteMcpOperationRetentionSweeper(
            provider.GetRequiredService<IServiceScopeFactory>(), logger);
        return (sweeper, provider);
    }

    private sealed record ToolCall(bool IsError, JsonElement Payload);

    private sealed record McpHandle(Guid Id, string Token, HttpClient Client);

    private sealed class FoldGateLedger(INoteMcpOperationLedger inner)
        : INoteMcpOperationLedger
    {
        private int _gate = 1;

        public TaskCompletionSource<NoteMcpOperationPurgeResult> FoldCommitted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFold { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
        {
            var result = await inner.PurgeResponsesAsync(owner, now, ct);
            if (Interlocked.Exchange(ref _gate, 0) == 1)
            {
                FoldCommitted.TrySetResult(result);
                await ReleaseFold.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            return result;
        }

        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
            CancellationToken ct) => inner.BeginRetainedUsageSnapshotAsync(owner, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson, string receiptStatus, Guid? revision, string message,
            DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAsync(owner, requestId, responseJson, receiptStatus, revision,
                message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private sealed class ThrowingPublishLedger(INoteMcpOperationLedger inner)
        : INoteMcpOperationLedger
    {
        private int _throwPublish = 1;

        public Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
            CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _throwPublish, 0) == 1)
                throw new InvalidOperationException(
                    "synthetic retained-usage publish failure");
            return inner.BeginRetainedUsageSnapshotAsync(owner, ct);
        }

        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson, string receiptStatus, Guid? revision, string message,
            DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAsync(owner, requestId, responseJson, receiptStatus, revision,
                message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => inner.PurgeResponsesAsync(owner, now, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private sealed class PublishGateLedger(INoteMcpOperationLedger inner)
        : INoteMcpOperationLedger
    {
        private int _gatePublish = 1;

        public TaskCompletionSource PublishEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource PublishRelease { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(
            Guid owner, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _gatePublish, 0) == 1)
            {
                PublishEntered.TrySetResult();
                await PublishRelease.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            return await inner.BeginRetainedUsageSnapshotAsync(owner, CancellationToken.None);
        }

        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson, string receiptStatus, Guid? revision, string message,
            DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAsync(owner, requestId, responseJson, receiptStatus, revision,
                message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => inner.PurgeResponsesAsync(owner, now, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private sealed class SnapshotGateLedger(INoteMcpOperationLedger inner)
        : INoteMcpOperationLedger
    {
        private int _gateSnapshot = 1;

        public TaskCompletionSource SnapshotTaken { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseSnapshot { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(
            Guid owner, CancellationToken ct)
        {
            var snapshot = await inner.BeginRetainedUsageSnapshotAsync(owner, ct);
            if (Interlocked.Exchange(ref _gateSnapshot, 0) == 1)
            {
                SnapshotTaken.TrySetResult();
                await ReleaseSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            return snapshot;
        }

        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson, string receiptStatus, Guid? revision, string message,
            DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAsync(owner, requestId, responseJson, receiptStatus, revision,
                message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => inner.PurgeResponsesAsync(owner, now, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private sealed class McpHost : IAsyncDisposable
    {
        private readonly TempMigrationDatabase _database;
        private readonly string _root;

        private McpHost(WebApplicationFactory<Program> factory, TempMigrationDatabase database,
            string root, HttpClient restA, HttpClient restB, McpHandle aRead, McpHandle aWrite,
            McpHandle bRead, McpHandle bWrite, Guid userA, Guid userB,
            CapturingLoggerProvider logs)
        {
            Factory = factory;
            _database = database;
            _root = root;
            Logs = logs;
            RestA = restA;
            RestB = restB;
            McpARead = aRead.Client;
            McpAWrite = aWrite.Client;
            McpBRead = bRead.Client;
            McpBWrite = bWrite.Client;
            UserA = userA;
            UserB = userB;
        }

        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient RestA { get; }
        public HttpClient RestB { get; }
        public HttpClient McpARead { get; }
        public HttpClient McpAWrite { get; }
        public HttpClient McpBRead { get; }
        public HttpClient McpBWrite { get; }
        public Guid UserA { get; }
        public Guid UserB { get; }
        public string NativeNotesRoot => Path.Combine(_root, "materials");
        public CapturingLoggerProvider Logs { get; }
        public PimDbContext Db => _database.Db;
        public string ConnectionString => _database.ConnectionString;
        public NoteMaterialUploadStore Store => Factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        public NoteDerivedStore DerivedStore => Factory.Services.GetRequiredService<NoteDerivedStore>();
        public NoteMcpOperationRetentionSweeper RetentionSweeper => Factory.Services
            .GetServices<IHostedService>()
            .OfType<NoteMcpOperationRetentionSweeper>()
            .Single();

        public static async Task<McpHost> CreateAsync(int? maxIdentityRowsPerOwner = null)
        {
            var database = await TempMigrationDatabase.CreateAsync("test_native_note_mcp");
            await database.MigrateAsync();
            var root = Path.Combine(Path.GetTempPath(), "pim-native-note-mcp-pg",
                Guid.NewGuid().ToString("N"));
            var settings = new Dictionary<string, string?>
            {
                ["DisableHangfire"] = "true",
                ["Database:Migrations:FailFast"] = "false",
                ["GitHub:Repo"] = "invalid/invalid-test-repo-xyz",
                ["ConnectionStrings:DefaultConnection"] = database.ConnectionString,
                ["NativeNotes:StorageRoot"] = Path.Combine(root, "materials"),
                ["ManagedStorage:Root"] = Path.Combine(root, "binary"),
                ["DataProtection:KeysPath"] = Path.Combine(root, "keys"),
            };
            if (maxIdentityRowsPerOwner is { } maxIdentityRows)
                settings["NativeNotes:McpIdempotency:MaxIdentityRowsPerOwner"] =
                    maxIdentityRows.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                var logs = new CapturingLoggerProvider();
                foreach (var setting in settings)
                    builder.UseSetting(setting.Key, setting.Value);
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
                builder.ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(d =>
                        d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                    if (descriptor is not null) services.Remove(descriptor);
                    services.AddDbContext<PimDbContext>(options =>
                        options.UseNpgsql(database.ConnectionString));
                    // Program calls UseSerilog(), whose factory ignores providers added through
                    // ConfigureLogging. Replace the factory so the real ILogger<...> path used by
                    // the capacity store writes into the in-memory provider under test.
                    services.RemoveAll<ILoggerFactory>();
                    services.AddSingleton<ILoggerFactory>(_ =>
                        LoggerFactory.Create(logging => logging.AddProvider(logs)));
                });
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton(logs);
                });
            });

            var sessionA = await AuthRegistrationTestHost.SeedAndLoginAsync(factory,
                "native-note-mcp-a-" + Guid.NewGuid().ToString("N"), "admin");
            var userBName = "native-note-mcp-b-" + Guid.NewGuid().ToString("N");
            await AuthRegistrationTestHost.SeedUserAsync(factory, userBName, "user");
            var sessionB = await AuthRegistrationTestHost.LoginOkAsync(factory, userBName);
            var restA = AuthRegistrationTestHost.Authed(factory, sessionA.AccessToken);
            var restB = AuthRegistrationTestHost.Authed(factory, sessionB.AccessToken);
            var aRead = await CreateMcpAsync(restA, factory, "a-read", writes: false, reads: true);
            var aWrite = await CreateMcpAsync(restA, factory, "a-write", writes: true);
            var bRead = await CreateMcpAsync(restB, factory, "b-read", writes: false, reads: true);
            var bWrite = await CreateMcpAsync(restB, factory, "b-write", writes: true);
            var logProvider = factory.Services.GetRequiredService<CapturingLoggerProvider>();
            return new McpHost(factory, database, root, restA, restB, aRead, aWrite, bRead, bWrite,
                sessionA.UserId, sessionB.UserId, logProvider);
        }

        public Task SeedOperationRowsAsync(Guid owner, Guid noteId, int count, bool retained,
            DateTimeOffset anchor)
        {
            var responseJson = retained ? "{}" : null;
            return _database.Db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "note_mcp_operations"
                    ("owner_id", "request_id", "note_id", "operation", "operation_id",
                     "fingerprint", "state", "response_json", "created_at", "completed_at")
                SELECT {owner},
                       ('10000000-0000-4000-8000-' || lpad(i::text, 12, '0'))::uuid,
                       {noteId}, 'seed_operation', 'nop_seed', repeat('b', 64),
                       'completed', {responseJson}::text,
                       {anchor} - make_interval(secs => i),
                       {anchor} - make_interval(secs => i)
                FROM generate_series(1, {count}) AS i
                """);
        }

        public async Task<Guid> ConfigureTextModelAsync(bool includeVision = false)
        {
            var capabilities = new List<AiModelCapability>
            {
                AiModelCapability.Text,
                AiModelCapability.AudioUnderstanding,
            };
            if (includeVision) capabilities.Add(AiModelCapability.Vision);
            var model = await SuccessAsync(await RestA.PostAsJsonAsync("/api/v1/ai/models",
                new SaveAiModelRequest(
                    "native-note-mcp-text-" + Guid.NewGuid().ToString("N"),
                    "https://synthetic.invalid/v1", "native-note-test", true,
                    capabilities, 30, 1024,
                    "synthetic-native-note-text-key")));
            var modelId = model.GetProperty("id").GetGuid();
            var settings = await SuccessAsync(await RestA.GetAsync("/api/v1/ai/model-settings"));
            await SuccessAsync(await RestA.PutAsJsonAsync("/api/v1/ai/model-settings",
                new SaveAiModelSettingsRequest(settings.GetProperty("revision").GetGuid(), true,
                    modelId, null, null)));
            return modelId;
        }

        public async Task ConfigureProcessingModelsAsync()
        {
            var textModelId = await ConfigureTextModelAsync(includeVision: true);
            var asrModel = await SuccessAsync(await RestA.PostAsJsonAsync("/api/v1/ai/models",
                new SaveAiModelRequest(
                    "native-note-mcp-asr-" + Guid.NewGuid().ToString("N"),
                    "https://synthetic-asr.invalid/v1", "mimo-v2.5-asr", true,
                    [AiModelCapability.Transcription], 30, 1024, "synthetic-native-note-asr-key",
                    AsrPresetId: "mimo-asr")));
            var settings = await SuccessAsync(await RestA.GetAsync("/api/v1/ai/model-settings"));
            await SuccessAsync(await RestA.PutAsJsonAsync("/api/v1/ai/model-settings",
                new SaveAiModelSettingsRequest(settings.GetProperty("revision").GetGuid(), true,
                    textModelId, textModelId, asrModel.GetProperty("id").GetGuid())));
        }

        public async Task AuthorizeProcessingAsync()
        {
            var preferences = await SuccessAsync(await RestA.GetAsync(
                "/api/v1/native-notes/processing/preferences"));
            var targetRevision = preferences.GetProperty("currentDefaultTargetRevision")
                .GetGuid();
            var saved = await SuccessAsync(await RestA.PutAsJsonAsync(
                "/api/v1/native-notes/processing/preferences",
                new SaveNoteProcessingPreferencesRequest(
                    preferences.GetProperty("revision").GetGuid(), true,
                    ConfirmStandingAuthorization: true, AcknowledgePossibleCharge: true,
                    DefaultTargetRevision: targetRevision)));
            Assert.True(saved.GetProperty("standingAuthorizationValid").GetBoolean());
        }

        public async Task<NoteMaterialUploadStoreTests.Fixture> SeedNoteAsync(Guid owner,
            NoteMaterialUploadStoreTests.Fixture? fixture = null, bool makeCurrent = true)
        {
            fixture ??= NoteMaterialUploadStoreTests.Fixture.Create();
            await Store.BeginAsync(owner, fixture.Request);
            for (var file = 0; file < fixture.Content.Count; file++)
            {
                var bytes = fixture.Content[file];
                for (var offset = 0; offset < bytes.Length;
                     offset += NoteMaterialUploadOptions.PartSizeBytes)
                {
                    var chunk = bytes.AsSpan(offset,
                        Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - offset))
                        .ToArray();
                    await Store.UploadPartAsync(owner, fixture.Request.VersionId, file,
                        offset / NoteMaterialUploadOptions.PartSizeBytes, Sha256(chunk),
                        new MemoryStream(chunk, writable: false));
                }
            }
            await Store.CompleteAsync(owner, fixture.Request.VersionId, makeCurrent);
            return fixture;
        }

        public async Task<JsonElement> ReadNoteAsync(HttpClient mcp, Guid noteId)
        {
            var call = await CallAsync(mcp, "get_note", new { noteId });
            Assert.False(call.IsError, call.Payload.GetRawText());
            return call.Payload;
        }

        /// <summary>
        /// Creates a real client token, optionally enables one native-note read tool, exchanges it
        /// through POST /api/v1/mcp/verify, and returns an HttpClient carrying the mcp_tool JWT.
        /// </summary>
        public async Task<HttpClient> VerifyReadTokenAsync(string tool)
        {
            var created = await SuccessAsync(await RestA.PostAsJsonAsync("/api/v1/mcp/clients",
                new { name = "verified-read-" + Guid.NewGuid().ToString("N") }));
            var clientId = created.GetProperty("client").GetProperty("id").GetGuid();
            var rawToken = created.GetProperty("token").GetString()!;
            if (McpToolCatalog.ReadTools.Any(item => item.Name == tool &&
                    item.Group == "notes"))
            {
                var permissions = McpToolCatalog.DefaultPermissions();
                permissions["read"][tool] = true;
                await SuccessAsync(await RestA.PutAsJsonAsync(
                    $"/api/v1/mcp/clients/{clientId}", new { permissions }));
            }

            using var verifier = Factory.CreateClient();
            verifier.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", rawToken);
            var verified = await SuccessAsync(await verifier.PostAsJsonAsync(
                "/api/v1/mcp/verify", new { tool }));
            var client = Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", verified.GetProperty("accessToken").GetString());
            return client;
        }

        public async Task<(Guid SuggestionId, Guid Revision)> SeedSuggestionAsync(Guid owner,
            Guid noteId, string title, string kind = NoteTaskSuggestionKinds.Task)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var now = DateTimeOffset.UtcNow;
            var extraction = new NoteTaskSuggestionExtractionEntity
            {
                UserId = owner,
                RequestId = Guid.NewGuid(),
                RequestFingerprint = new string('0', 64),
                NoteId = noteId,
                ArtifactId = Guid.NewGuid(),
                ArtifactVersionId = Guid.NewGuid(),
                SourceContentSha256 = new string('0', 64),
                SourceInputSha256 = new string('0', 64),
                SourceManifestSha256 = new string('0', 64),
                SourceContentMarkdown = "# 测试",
                ModelProfileId = Guid.NewGuid(),
                ModelRevision = Guid.NewGuid(),
                ModelEndpoint = "http://127.0.0.1/unused",
                PromptVersion = "test",
                Status = NoteTaskSuggestionExtractionStatuses.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
                FinishedAt = now,
            };
            var suggestion = new NoteTaskSuggestionEntity
            {
                UserId = owner,
                ExtractionId = extraction.Id,
                Ordinal = 0,
                NoteId = noteId,
                ArtifactId = extraction.ArtifactId,
                ArtifactVersionId = extraction.ArtifactVersionId,
                SourceContentSha256 = extraction.SourceContentSha256,
                SourceInputSha256 = extraction.SourceInputSha256,
                SourceManifestSha256 = extraction.SourceManifestSha256,
                Title = title,
                Kind = kind,
                Description = "真实 HTTP + PostgreSQL 测试建议",
                Priority = 5,
                Status = NoteTaskSuggestionStatuses.Draft,
                Revision = Guid.NewGuid(),
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Set<NoteTaskSuggestionExtractionEntity>().Add(extraction);
            db.Set<NoteTaskSuggestionEntity>().Add(suggestion);
            await db.SaveChangesAsync();
            return (suggestion.Id, suggestion.Revision);
        }

        public async Task<ToolCall> CallAsync(HttpClient mcp, string name, object args)
        {
            using var response = await mcp.SendAsync(Rpc("tools/call", new
            {
                name,
                arguments = args,
            }));
            var wire = ReadRpc(response);
            Assert.False(wire.TryGetProperty("error", out _), wire.GetRawText());
            var result = wire.GetProperty("result");
            var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            var text = result.GetProperty("content").EnumerateArray()
                .First(item => item.GetProperty("type").GetString() == "text")
                .GetProperty("text").GetString();
            using var payload = JsonDocument.Parse(text!);
            return new ToolCall(isError, payload.RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            McpARead.Dispose();
            McpAWrite.Dispose();
            McpBRead.Dispose();
            McpBWrite.Dispose();
            RestA.Dispose();
            RestB.Dispose();
            await Factory.DisposeAsync();
            await _database.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        private static async Task<McpHandle> CreateMcpAsync(HttpClient rest,
            WebApplicationFactory<Program> factory, string name, bool writes, bool reads = false)
        {
            var created = await SuccessAsync(await rest.PostAsJsonAsync("/api/v1/mcp/clients",
                new { name }));
            var id = created.GetProperty("client").GetProperty("id").GetGuid();
            var token = created.GetProperty("token").GetString()!;
            if (writes || reads)
            {
                var permissions = McpToolCatalog.DefaultPermissions();
                var section = writes ? "write" : "read";
                permissions[section] = permissions[section]
                    .ToDictionary(item => item.Key, _ => true, StringComparer.Ordinal);
                await SuccessAsync(await rest.PutAsJsonAsync($"/api/v1/mcp/clients/{id}",
                    new { permissions }));
            }
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return new McpHandle(id, token, client);
        }

        private static async Task<JsonElement> SuccessAsync(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
            using var document = JsonDocument.Parse(text);
            Assert.Equal(0, document.RootElement.GetProperty("code").GetInt32());
            return document.RootElement.GetProperty("data").Clone();
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = new();

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_gate) return _messages.ToArray();
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._gate)
                    owner._messages.Add(formatter(state, exception));
            }
        }
    }
}

[CollectionDefinition("NativeNoteMcpRealDbIsolated", DisableParallelization = true)]
public sealed class NativeNoteMcpRealDbIsolatedCollection
{
}
