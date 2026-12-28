using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pim.Api.Endpoints;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Module.Mcp.Services;
using Pim.Module.NoteTaskSuggestions.Services;
using Pim.UnitTests.Api;
using Pim.UnitTests.Harness.RealDb;
using Pim.UnitTests.Notes;
using Xunit;
using Xunit.Sdk;

namespace Pim.UnitTests.Mcp;

[Collection("NativeNoteMcpWriteAcceptanceIsolated")]
public sealed class NativeNoteMcpWriteAcceptanceTests
{
    private const string NoteMcpRoot = "/api/v1/native-notes/mcp";

    [Fact]
    public void NativeNoteCatalogAndEndpoints_RegisterCreateUpdateAndLifecycleTools()
    {
        var expectedWriteTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "upload_note_bundle",
            "promote_note_version",
            "cancel_native_note_upload",
            "restore_note",
            "delete_note",
            "process_note",
            "retry_note_processing",
            "adopt_note_result",
            "generate_note_suggestions",
            "confirm_note_suggestion",
            "dismiss_note_suggestion",
            "create_note",
            "update_note",
            "discard_note_version",
            "permanently_delete_note",
            "create_native_note_folder",
            "rename_native_note_folder",
            "move_native_note_folder",
            "delete_native_note_folder",
            "restore_native_note_folder",
            "set_native_note_tags",
            "rename_native_note_tag",
            "delete_native_note_tag",
            "restore_native_note_tag",
            "update_note_suggestion",
        };
        var catalogWrites = McpToolCatalog.WriteTools
            .Where(tool => tool.Group == "notes")
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var tableWrites = McpToolTable.All.Values
            .Where(tool => tool.Route.StartsWith(NoteMcpRoot, StringComparison.Ordinal)
                && tool.Method != "GET")
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var contractWrites = McpToolExecutor.ToolContract
            .Where(tool => expectedWriteTools.Contains(tool.Name))
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var contractNames = McpToolExecutor.ToolContract
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var catalogNames = McpToolCatalog.ReadTools.Concat(McpToolCatalog.WriteTools)
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var routes = RegisteredNativeNoteMcpRoutes();

        Assert.True(expectedWriteTools.SetEquals(catalogWrites));
        Assert.True(expectedWriteTools.SetEquals(tableWrites));
        Assert.True(expectedWriteTools.SetEquals(contractWrites));
        Assert.Contains("create_note", catalogNames);
        Assert.Contains("update_note", catalogNames);
        Assert.True(McpToolTable.All.ContainsKey("create_note"));
        Assert.True(McpToolTable.All.ContainsKey("update_note"));
        Assert.Contains("create_note", contractNames);
        Assert.Contains("update_note", contractNames);
        Assert.Contains("upload_note_bundle", catalogWrites);
        Assert.Contains(("POST", NoteMcpRoot + "/notes/{noteId:guid}/package"), routes);
        Assert.Contains(("POST", NoteMcpRoot + "/notes"), routes);
        Assert.Contains(("PATCH", NoteMcpRoot + "/notes/{noteId:guid}/content"), routes);
        Assert.Contains(("PUT", NoteMcpRoot + "/notes/{noteId:guid}/tags"), routes);
        Assert.Contains(("POST", NoteMcpRoot + "/folders/{folderId:guid}/recycle"), routes);

        var registered = routes.Select(route =>
            (route.Method, NormalizeRoute(route.Route))).ToHashSet();
        var missingRoutes = McpToolTable.All.Values
            .Where(tool => tool.Route.StartsWith(NoteMcpRoot, StringComparison.Ordinal))
            .Where(tool => !registered.Contains((tool.Method, NormalizeRoute(tool.Route))))
            .Select(tool => $"{tool.Name}: {tool.Method} {tool.Route}")
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        Assert.Empty(missingRoutes);
    }

    [Fact]
    public void NativeNoteReadPermissions_AreOptInForEveryNativeNoteReadTool()
    {
        var permissions = McpToolCatalog.DefaultPermissions();
        foreach (var tool in McpToolCatalog.ReadTools.Where(tool =>
                     tool.Group == "notes"))
        {
            Assert.False(tool.DefaultEnabled, tool.Name);
            Assert.False(permissions["read"][tool.Name], tool.Name);
        }
    }

    [SkippableFact]
    public async Task PackageUploadPromotionReplayAndOwnerBoundaries_RunThroughRealMcpHttp()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var initial = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 16, noteId: noteId);
        var initialArgs = new
        {
            noteId,
            requestId = Guid.NewGuid(),
            packageBase64 = Convert.ToBase64String(Package(initial)),
        };

        var firstUpload = await host.CallAsync(host.McpAWrite, "upload_note_bundle", initialArgs);
        Assert.False(firstUpload.IsError, firstUpload.Payload.GetRawText());
        var firstReceipt = firstUpload.Payload.GetProperty("data").GetProperty("receipt");
        Assert.Equal("applied", firstReceipt.GetProperty("status").GetString());
        Assert.False(firstReceipt.GetProperty("replayed").GetBoolean());
        var firstResult = firstUpload.Payload.GetProperty("data").GetProperty("result");
        var firstVersionId = firstResult.GetProperty("upload").GetProperty("versionId").GetGuid();
        Assert.Equal(firstVersionId, firstResult.GetProperty("currentVersionId").GetGuid());

        var initialVersions = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.False(initialVersions.IsError, initialVersions.Payload.GetRawText());
        var initialSnapshot = initialVersions.Payload.GetProperty("data");
        Assert.Equal(1, initialSnapshot.GetProperty("total").GetInt32());
        Assert.Equal(firstVersionId,
            initialSnapshot.GetProperty("currentVersionId").GetGuid());

        var downloadedPackage = await host.CallAsync(host.McpARead,
            "get_native_note_package", new { noteId });
        Assert.False(downloadedPackage.IsError, downloadedPackage.Payload.GetRawText());
        var packageData = downloadedPackage.Payload.GetProperty("data");
        var downloadedBytes = Convert.FromBase64String(
            packageData.GetProperty("contentBase64").GetString()!);
        Assert.Equal(downloadedBytes.LongLength,
            packageData.GetProperty("byteLength").GetInt64());
        Assert.Equal(Sha256(downloadedBytes),
            packageData.GetProperty("contentSha256").GetString());
        var downloadedFiles = ReadZip(downloadedBytes);
        using (var manifest = JsonDocument.Parse(initial.Request.ManifestJson))
        {
            var index = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
                Assert.Equal(initial.Content[index++],
                    downloadedFiles[file.GetProperty("path").GetString()!]);
        }

        var next = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 8, noteId: noteId);
        var nextArgs = new
        {
            noteId,
            requestId = Guid.NewGuid(),
            packageBase64 = Convert.ToBase64String(Package(next)),
            expectedCurrentVersionId = firstVersionId,
            expectedRevision = initialSnapshot.GetProperty("revision").GetGuid(),
        };
        var secondUpload = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", nextArgs);
        Assert.False(secondUpload.IsError, secondUpload.Payload.GetRawText());
        var secondResult = secondUpload.Payload.GetProperty("data").GetProperty("result");
        var secondVersionId = secondResult.GetProperty("upload").GetProperty("versionId").GetGuid();
        Assert.NotEqual(firstVersionId, secondVersionId);
        Assert.Equal(secondVersionId, secondResult.GetProperty("currentVersionId").GetGuid());
        Assert.Equal(secondVersionId, secondResult.GetProperty("upload").GetProperty("versionId").GetGuid());

        var staleBaselineUpload = await host.CallAsync(host.McpAWrite,
            "upload_note_bundle", new
            {
                noteId,
                requestId = Guid.NewGuid(),
                packageBase64 = Convert.ToBase64String(Package(next)),
                expectedCurrentVersionId = firstVersionId,
                expectedRevision = initialSnapshot.GetProperty("revision").GetGuid(),
            });
        Assert.True(staleBaselineUpload.IsError, staleBaselineUpload.Payload.GetRawText());
        Assert.Equal(409, staleBaselineUpload.Payload.GetProperty("code").GetInt32());

        var replay = await host.CallAsync(host.McpAWrite, "upload_note_bundle", nextArgs);
        Assert.False(replay.IsError, replay.Payload.GetRawText());
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(secondVersionId,
            replay.Payload.GetProperty("data").GetProperty("result")
                .GetProperty("upload").GetProperty("versionId").GetGuid());

        var finalVersions = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.False(finalVersions.IsError, finalVersions.Payload.GetRawText());
        var finalSnapshot = finalVersions.Payload.GetProperty("data");
        Assert.Equal(2, finalSnapshot.GetProperty("total").GetInt32());
        Assert.Equal(secondVersionId, finalSnapshot.GetProperty("currentVersionId").GetGuid());
        Assert.True(AssertionFails(() => Assert.Equal(3,
            finalSnapshot.GetProperty("total").GetInt32())),
            "A replay-as-new-version oracle must fail when only two versions are persisted.");

        var defaultIncremental = await host.CallAsync(host.McpAWrite,
            "process_note", new
            {
                noteId,
                requestId = Guid.NewGuid(),
            });
        Assert.True(defaultIncremental.IsError, defaultIncremental.Payload.GetRawText());
        Assert.Equal(409, defaultIncremental.Payload.GetProperty("code").GetInt32());
        Assert.Contains("持续授权", defaultIncremental.Payload
            .GetProperty("details").GetProperty("message").GetString(), StringComparison.Ordinal);
        var processingAfterRejectedStart = await host.CallAsync(host.McpARead,
            "get_note_processing", new { noteId });
        Assert.False(processingAfterRejectedStart.IsError,
            processingAfterRejectedStart.Payload.GetRawText());
        Assert.Equal(0, processingAfterRejectedStart.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("asr").GetProperty("totalItems").GetInt32());
        Assert.Equal(0, processingAfterRejectedStart.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("organization").GetProperty("totalItems").GetInt32());

        var mismatchedRetrySelectors = await host.CallAsync(host.McpAWrite,
            "retry_note_processing", new
            {
                noteId,
                requestId = Guid.NewGuid(),
                expectedRevision = finalSnapshot.GetProperty("revision").GetGuid(),
                domains = new[] { "asr" },
                stepKeys = new[] { "complete_record" },
            });
        Assert.True(mismatchedRetrySelectors.IsError,
            mismatchedRetrySelectors.Payload.GetRawText());
        Assert.Equal(400, mismatchedRetrySelectors.Payload.GetProperty("code").GetInt32());

        var deniedWrite = await host.CallAsync(host.McpAReadOnly,
            "get_native_note_versions", new { noteId });
        Assert.False(deniedWrite.IsError, deniedWrite.Payload.GetRawText());
        deniedWrite = await host.CallAsync(host.McpAReadOnly,
            "upload_note_bundle", new
            {
                noteId,
                requestId = Guid.NewGuid(),
                packageBase64 = Convert.ToBase64String(Package(next)),
            });
        Assert.True(deniedWrite.IsError, deniedWrite.Payload.GetRawText());
        Assert.Equal(403, deniedWrite.Payload.GetProperty("code").GetInt32());
        Assert.True(AssertionFails(() => Assert.False(deniedWrite.IsError)),
            "A read-only-ticket success oracle must fail against the real MCP response.");
        var afterDenied = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.Equal(2, afterDenied.Payload.GetProperty("data").GetProperty("total").GetInt32());

        var otherOwnerWrite = await host.CallAsync(host.McpBWrite, "delete_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedRevision = Guid.NewGuid(),
        });
        var missingNoteId = Guid.NewGuid();
        var missingNoteWrite = await host.CallAsync(host.McpBWrite, "delete_note", new
        {
            noteId = missingNoteId,
            requestId = Guid.NewGuid(),
            expectedRevision = Guid.NewGuid(),
        });
        Assert.True(otherOwnerWrite.IsError, otherOwnerWrite.Payload.GetRawText());
        Assert.True(missingNoteWrite.IsError, missingNoteWrite.Payload.GetRawText());
        Assert.Equal(404, otherOwnerWrite.Payload.GetProperty("code").GetInt32());
        Assert.Equal(404, missingNoteWrite.Payload.GetProperty("code").GetInt32());
        Assert.Equal(40401, otherOwnerWrite.Payload.GetProperty("details")
            .GetProperty("code").GetInt32());
        Assert.Equal(40401, missingNoteWrite.Payload.GetProperty("details")
            .GetProperty("code").GetInt32());
        Assert.Equal(otherOwnerWrite.Payload.GetProperty("details").GetProperty("message").GetString(),
            missingNoteWrite.Payload.GetProperty("details").GetProperty("message").GetString());
        Assert.True(AssertionFails(() => Assert.False(otherOwnerWrite.IsError)),
            "A cross-owner write-success oracle must fail against the real HTTP pipeline.");

        var otherOwnerRead = await host.CallAsync(host.McpBRead, "get_note", new { noteId });
        var missingNoteRead = await host.CallAsync(host.McpBRead, "get_note",
            new { noteId = missingNoteId });
        Assert.True(otherOwnerRead.IsError, otherOwnerRead.Payload.GetRawText());
        Assert.True(missingNoteRead.IsError, missingNoteRead.Payload.GetRawText());
        Assert.Equal(otherOwnerRead.Payload.GetProperty("code").GetInt32(),
            missingNoteRead.Payload.GetProperty("code").GetInt32());
        Assert.Equal(otherOwnerRead.Payload.GetProperty("details").GetProperty("message").GetString(),
            missingNoteRead.Payload.GetProperty("details").GetProperty("message").GetString());
    }

    [SkippableFact]
    public async Task CreatePatchAndFolderTagLifecycle_PreserveContentThroughRealMcpHttp()
    {
        await using var host = await McpHost.CreateAsync();
        var parentFolderCall = await host.CallAsync(host.McpAWrite, "create_native_note_folder", new
        {
            requestId = Guid.NewGuid(),
            name = "学习资料",
        });
        Assert.False(parentFolderCall.IsError, parentFolderCall.Payload.GetRawText());
        var parentFolderId = parentFolderCall.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("folderId").GetGuid();
        var folderRequestId = Guid.NewGuid();
        var folderCall = await host.CallAsync(host.McpAWrite, "create_native_note_folder", new
        {
            requestId = folderRequestId,
            name = "课程笔记",
            parentFolderId,
        });
        Assert.False(folderCall.IsError, folderCall.Payload.GetRawText());
        var folder = folderCall.Payload.GetProperty("data").GetProperty("result");
        var folderId = folder.GetProperty("folderId").GetGuid();
        Assert.Equal(parentFolderId, folder.GetProperty("parentFolderId").GetGuid());

        var createRequest = new
        {
            requestId = Guid.NewGuid(),
            title = "原生笔记创建验收",
            markdown = "# 原始正文\n\n先创建再编辑。",
            folderId,
            tags = new[] { "R05", "课堂" },
        };
        var created = await host.CallAsync(host.McpAWrite, "create_note", createRequest);
        Assert.False(created.IsError, created.Payload.GetRawText());
        Assert.Equal("applied", created.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("status").GetString());
        var createdResult = created.Payload.GetProperty("data").GetProperty("result");
        var noteId = createdResult.GetProperty("upload").GetProperty("noteId").GetGuid();
        var initialVersionId = createdResult.GetProperty("currentVersionId").GetGuid();

        var replay = await host.CallAsync(host.McpAWrite, "create_note", createRequest);
        Assert.False(replay.IsError, replay.Payload.GetRawText());
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(noteId, replay.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("upload").GetProperty("noteId").GetGuid());

        var initialDetailCall = await host.CallAsync(host.McpARead, "get_note",
            new { noteId });
        Assert.False(initialDetailCall.IsError, initialDetailCall.Payload.GetRawText());
        var initialDetail = initialDetailCall.Payload.GetProperty("data");
        Assert.Equal("原生笔记创建验收", initialDetail.GetProperty("title").GetString());
        Assert.Equal("# 原始正文\n\n先创建再编辑。",
            initialDetail.GetProperty("content").GetProperty("markdown").GetString());
        Assert.Equal(folderId, initialDetail.GetProperty("folder").GetProperty("folderId").GetGuid());
        Assert.Equal(new[] { "学习资料", "课程笔记" }, initialDetail.GetProperty("folder")
            .GetProperty("path").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray());
        Assert.Equal(new[] { "R05", "课堂" }, initialDetail.GetProperty("tags")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToArray());
        Assert.Equal(initialVersionId, initialDetail.GetProperty("currentVersionId").GetGuid());

        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 160,
            noteId: noteId, baseId: initialVersionId);
        var packageCall = await host.CallAsync(host.McpAWrite, "upload_note_bundle", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            packageBase64 = Convert.ToBase64String(Package(fixture)),
            expectedCurrentVersionId = initialVersionId,
            expectedRevision = initialDetail.GetProperty("revision").GetGuid(),
        });
        Assert.False(packageCall.IsError, packageCall.Payload.GetRawText());
        var packageResult = packageCall.Payload.GetProperty("data").GetProperty("result");
        var materialVersionId = packageResult.GetProperty("currentVersionId").GetGuid();
        var packageBeforeTitlePatch = await host.CallAsync(host.McpARead,
            "get_native_note_package", new { noteId });
        Assert.False(packageBeforeTitlePatch.IsError, packageBeforeTitlePatch.Payload.GetRawText());
        var originalDocument = ReadZip(Convert.FromBase64String(packageBeforeTitlePatch.Payload
            .GetProperty("data").GetProperty("contentBase64").GetString()!))["document.md"];

        var titleOnlyPatch = await host.CallAsync(host.McpAWrite, "update_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedCurrentVersionId = materialVersionId,
            expectedRevision = packageResult.GetProperty("revision").GetGuid(),
            title = "原生笔记标题已更新",
        });
        Assert.False(titleOnlyPatch.IsError, titleOnlyPatch.Payload.GetRawText());
        materialVersionId = titleOnlyPatch.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("currentVersionId").GetGuid();
        var packageAfterTitlePatch = await host.CallAsync(host.McpARead,
            "get_native_note_package", new { noteId });
        Assert.False(packageAfterTitlePatch.IsError, packageAfterTitlePatch.Payload.GetRawText());
        var preservedDocument = ReadZip(Convert.FromBase64String(packageAfterTitlePatch.Payload
            .GetProperty("data").GetProperty("contentBase64").GetString()!))["document.md"];
        Assert.Equal(originalDocument, preservedDocument);

        var beforePatchCall = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(beforePatchCall.IsError, beforePatchCall.Payload.GetRawText());
        var beforePatch = beforePatchCall.Payload.GetProperty("data");
        var tagsBeforePatch = beforePatch.GetProperty("tags").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray();
        var patchRequest = new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedCurrentVersionId = materialVersionId,
            expectedRevision = beforePatch.GetProperty("revision").GetGuid(),
            title = "原生笔记完成编辑",
            markdown = "# 已更新正文\n\n照片、手写和录音继续保留。",
        };
        var patched = await host.CallAsync(host.McpAWrite, "update_note", patchRequest);
        Assert.False(patched.IsError, patched.Payload.GetRawText());
        var patchResult = patched.Payload.GetProperty("data").GetProperty("result");
        var updatedVersionId = patchResult.GetProperty("currentVersionId").GetGuid();
        Assert.NotEqual(materialVersionId, updatedVersionId);

        var stalePatch = await host.CallAsync(host.McpAWrite, "update_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedCurrentVersionId = materialVersionId,
            expectedRevision = beforePatch.GetProperty("revision").GetGuid(),
            markdown = "不应覆盖当前正文",
        });
        Assert.True(stalePatch.IsError, stalePatch.Payload.GetRawText());
        Assert.Equal(409, stalePatch.Payload.GetProperty("code").GetInt32());

        var updatedCall = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(updatedCall.IsError, updatedCall.Payload.GetRawText());
        var updated = updatedCall.Payload.GetProperty("data");
        Assert.Equal("原生笔记完成编辑", updated.GetProperty("title").GetString());
        Assert.Equal("# 已更新正文\n\n照片、手写和录音继续保留。",
            updated.GetProperty("content").GetProperty("markdown").GetString());
        Assert.Equal(folderId, updated.GetProperty("folder").GetProperty("folderId").GetGuid());
        Assert.Equal(tagsBeforePatch, updated.GetProperty("tags")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToArray());
        var blocks = updated.GetProperty("content").GetProperty("blocks").EnumerateArray().ToArray();
        Assert.Contains(blocks, block => block.GetProperty("kind").GetString() == "photo");
        Assert.Contains(blocks, block => block.GetProperty("kind").GetString() == "ink");
        Assert.Single(updated.GetProperty("content").GetProperty("recordings").EnumerateArray());
        Assert.Equal(0, updated.GetProperty("processing").GetProperty("asr")
            .GetProperty("totalItems").GetInt32());
        Assert.Equal(0, updated.GetProperty("processing").GetProperty("organization")
            .GetProperty("totalItems").GetInt32());

        var assignedTags = await host.CallAsync(host.McpAWrite, "set_native_note_tags", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedRevision = updated.GetProperty("revision").GetGuid(),
            names = new[] { "已编辑", "R05" },
        });
        Assert.False(assignedTags.IsError, assignedTags.Payload.GetRawText());
        var afterTagAssignment = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(afterTagAssignment.IsError, afterTagAssignment.Payload.GetRawText());
        updated = afterTagAssignment.Payload.GetProperty("data");
        Assert.Equal(new[] { "R05", "已编辑" }, updated.GetProperty("tags")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToArray());

        var downloadedPackage = await host.CallAsync(host.McpARead,
            "get_native_note_package", new { noteId });
        Assert.False(downloadedPackage.IsError, downloadedPackage.Payload.GetRawText());
        var downloadedBytes = Convert.FromBase64String(downloadedPackage.Payload.GetProperty("data")
            .GetProperty("contentBase64").GetString()!);
        var downloadedFiles = ReadZip(downloadedBytes);
        using var manifest = JsonDocument.Parse(fixture.Request.ManifestJson);
        var fileIndex = 0;
        foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            var path = file.GetProperty("path").GetString()!;
            var kind = file.GetProperty("kind").GetString();
            if (kind is "Photo" or "InkPreview" or "RecordingManifest" or "AudioChunk")
                Assert.Equal(fixture.Content[fileIndex], downloadedFiles[path]);
            fileIndex++;
        }

        var folderCatalogCall = await host.CallAsync(host.McpARead,
            "get_native_note_folders", new { });
        Assert.False(folderCatalogCall.IsError, folderCatalogCall.Payload.GetRawText());
        var folderCatalogItem = folderCatalogCall.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Single(item => item.GetProperty("folder").GetProperty("folderId").GetGuid() == folderId);
        var folderView = folderCatalogItem.GetProperty("folder");
        var renameRequest = new
        {
            folderId,
            requestId = Guid.NewGuid(),
            name = "课程笔记已整理",
            expectedUpdatedAt = folderView.GetProperty("updatedAt").GetDateTimeOffset(),
        };
        var renamedFolder = await host.CallAsync(host.McpAWrite, "rename_native_note_folder",
            renameRequest);
        Assert.False(renamedFolder.IsError, renamedFolder.Payload.GetRawText());
        var changedFolderCas = await host.CallAsync(host.McpAWrite, "rename_native_note_folder",
            new
            {
                folderId,
                requestId = Guid.NewGuid(),
                name = renameRequest.name,
                expectedUpdatedAt = renameRequest.expectedUpdatedAt.AddSeconds(1),
            });
        Assert.True(changedFolderCas.IsError, changedFolderCas.Payload.GetRawText());
        Assert.Equal(409, changedFolderCas.Payload.GetProperty("code").GetInt32());
        var movedFolder = await host.CallAsync(host.McpAWrite, "move_native_note_folder", new
        {
            folderId,
            requestId = Guid.NewGuid(),
            parentFolderId,
            expectedUpdatedAt = renamedFolder.Payload.GetProperty("data")
                .GetProperty("result").GetProperty("updatedAt").GetDateTimeOffset(),
        });
        Assert.False(movedFolder.IsError, movedFolder.Payload.GetRawText());
        Assert.Equal(parentFolderId, movedFolder.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("parentFolderId").GetGuid());
        var refreshedFolderCatalog = await host.CallAsync(host.McpARead,
            "get_native_note_folders", new { });
        Assert.False(refreshedFolderCatalog.IsError, refreshedFolderCatalog.Payload.GetRawText());
        folderCatalogItem = refreshedFolderCatalog.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Single(item => item.GetProperty("folder").GetProperty("folderId").GetGuid() == folderId);
        var previewToken = folderCatalogItem.GetProperty("deletePreview")
            .GetProperty("previewToken").GetString();
        var folderDeleted = await host.CallAsync(host.McpAWrite, "delete_native_note_folder", new
        {
            folderId,
            requestId = Guid.NewGuid(),
            expectedPreviewToken = previewToken,
        });
        Assert.False(folderDeleted.IsError, folderDeleted.Payload.GetRawText());
        var deletedAt = folderDeleted.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("deletedAt").GetDateTimeOffset();
        var folderRestored = await host.CallAsync(host.McpAWrite, "restore_native_note_folder", new
        {
            folderId,
            requestId = Guid.NewGuid(),
            expectedDeletedAt = deletedAt,
        });
        Assert.False(folderRestored.IsError, folderRestored.Payload.GetRawText());
        var restoredDetail = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(restoredDetail.IsError, restoredDetail.Payload.GetRawText());
        Assert.Equal(folderId, restoredDetail.Payload.GetProperty("data").GetProperty("folder")
            .GetProperty("folderId").GetGuid());

        var tagsCall = await host.CallAsync(host.McpARead, "get_native_note_tags", new { });
        Assert.False(tagsCall.IsError, tagsCall.Payload.GetRawText());
        var editedTag = tagsCall.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Single(item => item.GetProperty("name").GetString() == "已编辑");
        var tagId = editedTag.GetProperty("tagId").GetGuid();
        var tagUpdatedAt = editedTag.GetProperty("updatedAt").GetDateTimeOffset();
        var renamePreview = await host.CallAsync(host.McpARead,
            "get_native_note_tag_rename_preview", new { tagId, name = "已完成" });
        Assert.False(renamePreview.IsError, renamePreview.Payload.GetRawText());
        var preview = renamePreview.Payload.GetProperty("data");
        Assert.False(preview.GetProperty("requiresMergeConfirmation").GetBoolean());
        var renameTag = await host.CallAsync(host.McpAWrite, "rename_native_note_tag", new
        {
            tagId,
            requestId = Guid.NewGuid(),
            name = "已完成",
            expectedUpdatedAt = tagUpdatedAt,
        });
        Assert.False(renameTag.IsError, renameTag.Payload.GetRawText());
        var renamed = await host.CallAsync(host.McpARead, "get_native_note_tags", new { });
        var activeTag = renamed.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Single(item => item.GetProperty("tagId").GetGuid() == tagId);
        Assert.Equal("已完成", activeTag.GetProperty("name").GetString());
        var targetTag = renamed.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Single(item => item.GetProperty("name").GetString() == "R05");
        var mergePreviewCall = await host.CallAsync(host.McpARead,
            "get_native_note_tag_rename_preview", new { tagId, name = "R05" });
        Assert.False(mergePreviewCall.IsError, mergePreviewCall.Payload.GetRawText());
        var mergePreview = mergePreviewCall.Payload.GetProperty("data");
        Assert.True(mergePreview.GetProperty("requiresMergeConfirmation").GetBoolean());
        var mergedTag = await host.CallAsync(host.McpAWrite, "rename_native_note_tag", new
        {
            tagId,
            requestId = Guid.NewGuid(),
            name = "R05",
            expectedUpdatedAt = activeTag.GetProperty("updatedAt").GetDateTimeOffset(),
            mergeExisting = true,
            expectedTargetTagId = targetTag.GetProperty("tagId").GetGuid(),
            expectedPreviewToken = mergePreview.GetProperty("previewToken").GetString(),
        });
        Assert.False(mergedTag.IsError, mergedTag.Payload.GetRawText());
        Assert.Equal(targetTag.GetProperty("tagId").GetGuid(), mergedTag.Payload
            .GetProperty("data").GetProperty("result").GetProperty("tagId").GetGuid());
        var mergedCatalog = await host.CallAsync(host.McpARead, "get_native_note_tags", new { });
        Assert.Single(mergedCatalog.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Where(item => item.GetProperty("name").GetString() == "R05"));
        var assignedAfterMerge = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(assignedAfterMerge.IsError, assignedAfterMerge.Payload.GetRawText());
        Assert.Single(assignedAfterMerge.Payload.GetProperty("data").GetProperty("tags")
            .EnumerateArray());
        activeTag = mergedCatalog.Payload.GetProperty("data").GetProperty("items")
            .EnumerateArray().Single(item => item.GetProperty("tagId").GetGuid() ==
                targetTag.GetProperty("tagId").GetGuid());
        var deleteTag = await host.CallAsync(host.McpAWrite, "delete_native_note_tag", new
        {
            tagId = activeTag.GetProperty("tagId").GetGuid(),
            requestId = Guid.NewGuid(),
            expectedUpdatedAt = activeTag.GetProperty("updatedAt").GetDateTimeOffset(),
        });
        Assert.False(deleteTag.IsError, deleteTag.Payload.GetRawText());
        var tagDeletedAt = deleteTag.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("deletedAt").GetDateTimeOffset();
        var restoreTag = await host.CallAsync(host.McpAWrite, "restore_native_note_tag", new
        {
            tagId = activeTag.GetProperty("tagId").GetGuid(),
            requestId = Guid.NewGuid(),
            expectedDeletedAt = tagDeletedAt,
        });
        Assert.False(restoreTag.IsError, restoreTag.Payload.GetRawText());
        var finalDetail = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.Equal(new[] { "R05" }, finalDetail.Payload.GetProperty("data")
            .GetProperty("tags").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray());

        var currentNote = finalDetail.Payload.GetProperty("data");
        var recycled = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedRevision = currentNote.GetProperty("revision").GetGuid(),
        });
        Assert.False(recycled.IsError, recycled.Payload.GetRawText());
        Assert.Equal("Recycled", recycled.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("status").GetString());
        var recycledDetail = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(recycledDetail.IsError, recycledDetail.Payload.GetRawText());
        Assert.Equal("Recycled", recycledDetail.Payload.GetProperty("data")
            .GetProperty("status").GetString());
        var recycledSuggestions = await host.CallAsync(host.McpARead,
            "list_note_suggestions", new { noteId });
        Assert.False(recycledSuggestions.IsError, recycledSuggestions.Payload.GetRawText());
        var recycledRevision = recycled.Payload.GetProperty("data").GetProperty("result")
            .GetProperty("revision").GetGuid();
        var restored = await host.CallAsync(host.McpAWrite, "restore_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedRevision = recycledRevision,
        });
        Assert.False(restored.IsError, restored.Payload.GetRawText());
        Assert.Equal("Active", restored.Payload.GetProperty("data")
            .GetProperty("result").GetProperty("status").GetString());
        var restoredNote = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.False(restoredNote.IsError, restoredNote.Payload.GetRawText());
        var restoredContent = restoredNote.Payload.GetProperty("data");
        Assert.Equal("# 已更新正文\n\n照片、手写和录音继续保留。",
            restoredContent.GetProperty("content").GetProperty("markdown").GetString());
        Assert.Contains(restoredContent.GetProperty("content").GetProperty("blocks")
            .EnumerateArray(), block => block.GetProperty("kind").GetString() == "photo");
        Assert.Single(restoredContent.GetProperty("content").GetProperty("recordings")
            .EnumerateArray());

        var recycledAgain = await host.CallAsync(host.McpAWrite, "delete_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedRevision = restoredContent.GetProperty("revision").GetGuid(),
        });
        Assert.False(recycledAgain.IsError, recycledAgain.Payload.GetRawText());

        var purgePreview = await host.CallAsync(host.McpARead,
            "get_native_note_permanent_delete_preview", new { noteId });
        Assert.False(purgePreview.IsError, purgePreview.Payload.GetRawText());
        var previewData = purgePreview.Payload.GetProperty("data");
        Assert.Equal(noteId, previewData.GetProperty("noteId").GetGuid());
        Assert.True(previewData.GetProperty("canPurge").GetBoolean());
        Assert.True(previewData.GetProperty("materialVersions").GetInt32() >= 1);

        var purgeRequest = new
        {
            noteId,
            requestId = Guid.NewGuid(),
            expectedRevision = previewData.GetProperty("revision").GetGuid(),
            expectedDeletedAt = previewData.GetProperty("deletedAt").GetDateTimeOffset(),
            confirm = true,
        };
        var purged = await host.CallAsync(host.McpAWrite, "permanently_delete_note",
            purgeRequest);
        Assert.False(purged.IsError, purged.Payload.GetRawText());
        var purgeResult = purged.Payload.GetProperty("data").GetProperty("result");
        Assert.Equal(noteId, purgeResult.GetProperty("noteId").GetGuid());
        Assert.True(purgeResult.GetProperty("materialVersions").GetInt32() >= 1);

        var afterPurge = await host.CallAsync(host.McpARead, "get_note", new { noteId });
        Assert.True(afterPurge.IsError, afterPurge.Payload.GetRawText());
        Assert.Equal(404, afterPurge.Payload.GetProperty("code").GetInt32());
        var suggestionsAfterPurge = await host.CallAsync(host.McpARead,
            "list_note_suggestions", new { noteId });
        Assert.True(suggestionsAfterPurge.IsError, suggestionsAfterPurge.Payload.GetRawText());
        Assert.Equal(404, suggestionsAfterPurge.Payload.GetProperty("code").GetInt32());
        var purgeReplay = await host.CallAsync(host.McpAWrite, "permanently_delete_note",
            purgeRequest);
        Assert.False(purgeReplay.IsError, purgeReplay.Payload.GetRawText());
        var purgeReplayData = purgeReplay.Payload.GetProperty("data");
        var purgeReplayReceipt = purgeReplayData.GetProperty("receipt");
        Assert.True(purgeReplayReceipt.GetProperty("replayed").GetBoolean());
        Assert.Equal("applied", purgeReplayReceipt.GetProperty("status").GetString());
        Assert.True(!purgeReplayData.TryGetProperty("result", out var replayResult) ||
            replayResult.ValueKind == JsonValueKind.Null);
        var operationStatus = await host.CallAsync(host.McpARead, "get_native_note_operation", new
        {
            noteId,
            requestId = purgeRequest.requestId,
        });
        Assert.False(operationStatus.IsError, operationStatus.Payload.GetRawText());
        var operationData = operationStatus.Payload.GetProperty("data");
        Assert.Equal("succeeded", operationData.GetProperty("state").GetString());
        Assert.Equal(noteId, operationData.GetProperty("noteId").GetGuid());
        Assert.Equal("applied", operationData.GetProperty("receipt")
            .GetProperty("status").GetString());

        var confirmedPurgeRetry = await host.CallAsync(host.McpAWrite,
            "permanently_delete_note", new
            {
                purgeRequest.noteId,
                requestId = Guid.NewGuid(),
                purgeRequest.expectedRevision,
                purgeRequest.expectedDeletedAt,
                purgeRequest.confirm,
            });
        Assert.False(confirmedPurgeRetry.IsError, confirmedPurgeRetry.Payload.GetRawText());
        var confirmedRetryData = confirmedPurgeRetry.Payload.GetProperty("data");
        Assert.Equal(noteId, confirmedRetryData.GetProperty("result")
            .GetProperty("noteId").GetGuid());
        Assert.Equal("applied", confirmedRetryData.GetProperty("receipt")
            .GetProperty("status").GetString());
    }

    private static HashSet<(string Method, string Route)> RegisteredNativeNoteMcpRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.AddScoped<NativeNoteMcpService>();
        builder.Services.AddScoped<NoteTaskSuggestionService>();
        builder.Services.AddScoped<NoteMaterialUploadStore>();
        builder.Services.AddScoped<NoteAsrService>();
        builder.Services.AddScoped<NoteDerivedService>();
        builder.Services.AddScoped<NativeNoteRecycleService>();
        builder.Services.AddScoped<NoteMcpOperationStore>();
        builder.Services.AddScoped<ICurrentUserService>(_ =>
            throw new InvalidOperationException("Route inventory does not resolve services."));
        using var app = builder.Build();
        app.MapNoteMcpEndpoints();

        return ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith(NoteMcpRoot,
                StringComparison.Ordinal) == true)
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?
                .HttpMethods.Select(method => (method,
                    endpoint.RoutePattern.RawText ?? string.Empty)) ?? [])
            .ToHashSet();
    }

    private static string NormalizeRoute(string route)
        => System.Text.RegularExpressions.Regex.Replace(route.TrimEnd('/'),
            @"\{[^}]+\}", "{parameter}");

    private static bool AssertionFails(Action assertion)
    {
        try
        {
            assertion();
            return false;
        }
        catch (XunitException)
        {
            return true;
        }
    }

    private static byte[] Package(NoteMaterialUploadStoreTests.Fixture fixture)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "material-version.json", Encoding.UTF8.GetBytes(fixture.Request.InputJson));
            AddEntry(archive, "materials.json", Encoding.UTF8.GetBytes(fixture.Request.ManifestJson));
            using var manifest = JsonDocument.Parse(fixture.Request.ManifestJson);
            var index = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
                AddEntry(archive, file.GetProperty("path").GetString()!, fixture.Content[index++]);
        }
        return output.ToArray();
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

    private sealed class McpHost : IAsyncDisposable
    {
        private readonly TempMigrationDatabase _database;
        private readonly string _root;

        private McpHost(TempMigrationDatabase database, WebApplicationFactory<Program> factory,
            string root, HttpClient restA, HttpClient restB, HttpClient mcpARead,
            HttpClient mcpAReadOnly, HttpClient mcpAWrite, HttpClient mcpBRead,
            HttpClient mcpBWrite)
        {
            _database = database;
            Factory = factory;
            _root = root;
            RestA = restA;
            RestB = restB;
            McpARead = mcpARead;
            McpAReadOnly = mcpAReadOnly;
            McpAWrite = mcpAWrite;
            McpBRead = mcpBRead;
            McpBWrite = mcpBWrite;
        }

        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient RestA { get; }
        public HttpClient RestB { get; }
        public HttpClient McpARead { get; }
        public HttpClient McpAReadOnly { get; }
        public HttpClient McpAWrite { get; }
        public HttpClient McpBRead { get; }
        public HttpClient McpBWrite { get; }

        public static async Task<McpHost> CreateAsync()
        {
            var database = await TempMigrationDatabase.CreateAsync("test_native_note_mcp_write");
            await database.MigrateAsync();
            var root = Path.Combine(Path.GetTempPath(), "pim-native-note-mcp-write",
                Guid.NewGuid().ToString("N"));
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("DisableHangfire", "true");
                builder.UseSetting("Database:Migrations:FailFast", "false");
                builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
                builder.UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString);
                builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(root, "materials"));
                builder.UseSetting("ManagedStorage:Root", Path.Combine(root, "binary"));
                builder.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"));
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<DbContextOptions<PimDbContext>>();
                    services.AddDbContext<PimDbContext>(options =>
                        options.UseNpgsql(database.ConnectionString));
                });
            });

            try
            {
                var userA = await AuthRegistrationTestHost.SeedAndLoginAsync(factory,
                    "r05-mcp-a-" + Guid.NewGuid().ToString("N"), "admin");
                var userB = await AuthRegistrationTestHost.SeedAndLoginAsync(factory,
                    "r05-mcp-b-" + Guid.NewGuid().ToString("N"));
                var restA = AuthRegistrationTestHost.Authed(factory, userA.AccessToken);
                var restB = AuthRegistrationTestHost.Authed(factory, userB.AccessToken);
                var mcpARead = await CreateMcpClientAsync(restA, factory,
                    "native-note-write-a-read", writes: false, nativeReads: true);
                var mcpAReadOnly = await CreateMcpClientAsync(restA, factory,
                    "native-note-write-a-read-only", writes: false, nativeReads: true);
                var mcpAWrite = await CreateMcpClientAsync(restA, factory,
                    "native-note-write-a-write", writes: true, nativeReads: true);
                var mcpBRead = await CreateMcpClientAsync(restB, factory,
                    "native-note-write-b-read", writes: false, nativeReads: true);
                var mcpBWrite = await CreateMcpClientAsync(restB, factory,
                    "native-note-write-b-write", writes: true, nativeReads: false);
                return new McpHost(database, factory, root, restA, restB,
                    mcpARead, mcpAReadOnly, mcpAWrite, mcpBRead, mcpBWrite);
            }
            catch
            {
                await factory.DisposeAsync();
                await database.DisposeAsync();
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                throw;
            }
        }

        public async Task<ToolCall> CallAsync(HttpClient client, string name, object arguments)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "tools/call",
                    @params = new { name, arguments },
                }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
            var data = text.Split('\n').Select(line => line.Trim())
                .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(data is null ? text : data[5..].Trim());
            var rpc = document.RootElement;
            Assert.False(rpc.TryGetProperty("error", out _), rpc.GetRawText());
            var result = rpc.GetProperty("result");
            var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            var payloadText = result.GetProperty("content").EnumerateArray()
                .First(item => item.GetProperty("type").GetString() == "text")
                .GetProperty("text").GetString();
            using var payload = JsonDocument.Parse(payloadText!);
            return new ToolCall(isError, payload.RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            McpARead.Dispose();
            McpAReadOnly.Dispose();
            McpAWrite.Dispose();
            McpBRead.Dispose();
            McpBWrite.Dispose();
            RestA.Dispose();
            RestB.Dispose();
            await Factory.DisposeAsync();
            await _database.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        private static async Task<HttpClient> CreateMcpClientAsync(HttpClient rest,
            WebApplicationFactory<Program> factory, string name, bool writes, bool nativeReads)
        {
            using var createdResponse = await rest.PostAsJsonAsync("/api/v1/mcp/clients", new { name });
            var created = await SuccessAsync(createdResponse);
            var clientId = created.GetProperty("client").GetProperty("id").GetGuid();
            var token = created.GetProperty("token").GetString()!;
            var permissions = McpToolCatalog.DefaultPermissions();
            if (nativeReads)
            {
                foreach (var tool in McpToolCatalog.ReadTools.Where(tool =>
                             tool.Group == "notes"))
                    permissions["read"][tool.Name] = true;
            }
            if (writes)
                permissions["write"] = permissions["write"]
                    .ToDictionary(item => item.Key, _ => true, StringComparer.Ordinal);
            using var updatedResponse = await rest.PutAsJsonAsync(
                $"/api/v1/mcp/clients/{clientId:D}", new { permissions });
            _ = await SuccessAsync(updatedResponse);

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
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

    private sealed record ToolCall(bool IsError, JsonElement Payload);
}

[CollectionDefinition("NativeNoteMcpWriteAcceptanceIsolated", DisableParallelization = true)]
public sealed class NativeNoteMcpWriteAcceptanceIsolatedCollection
{
}
