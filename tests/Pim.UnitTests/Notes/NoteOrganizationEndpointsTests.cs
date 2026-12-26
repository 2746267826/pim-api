using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pim.Api.Endpoints;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Storage;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteOrganizationEndpointsTests : IDisposable
{
    private const string Root = "/api/v1/native-notes";
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);
    private readonly string _storage = Path.Combine(Path.GetTempPath(),
        "pim-note-organization-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public NoteOrganizationEndpointsTests() =>
        _factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("note-organization"))
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("NativeNotes:StorageRoot", Path.Combine(_storage, "materials"))
                .UseSetting("ManagedStorage:Root", Path.Combine(_storage, "binary"))
                .UseSetting("DataProtection:KeysPath", Path.Combine(_storage, "keys")));

    [Fact]
    public async Task TagsAreAccountScopedCaseInsensitiveReusedAndManuallyDeduplicated()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "tag-scope-owner");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "tag-scope-other");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();

        var first = await CreateNoteAsync(store, owner.UserId, tags: ["AI"]);
        var second = await CreateNoteAsync(store, owner.UserId, tags: ["ai", "会议"]);
        var firstTags = (await store.GetNoteTagsAsync(owner.UserId, first.NoteId)).Tags;
        var secondTags = (await store.GetNoteTagsAsync(owner.UserId, second.NoteId)).Tags;
        var shared = Assert.Single(firstTags);
        Assert.Equal("AI", shared.Name);
        Assert.Contains(secondTags, tag => tag.TagId == shared.TagId && tag.Name == "AI");
        Assert.Contains(secondTags, tag => tag.Name == "会议");

        var changed = await client.PutAsJsonAsync($"{Root}/{second.NoteId}/tags",
            new SetNativeNoteTagsRequest([" AI ", "ai", "项目", "项目"]));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var changedBody = (await changed.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteTagAssignmentDto>>())!.Data!;
        Assert.Equal(2, changedBody.Tags.Count);
        Assert.Contains(changedBody.Tags, tag => tag.TagId == shared.TagId && tag.Name == "AI");
        Assert.Contains(changedBody.Tags, tag => tag.Name == "项目");

        var foreignList = (await otherClient.GetFromJsonAsync<ApiResponse<IReadOnlyList<NativeNoteTagDto>>>(
            Root + "/tags"))!.Data!;
        Assert.Empty(foreignList);
        var foreignNoteTags = await otherClient.GetAsync($"{Root}/{first.NoteId}/tags");
        Assert.Equal(HttpStatusCode.NotFound, foreignNoteTags.StatusCode);
    }

    [Fact]
    public async Task LegacyContentTagsAreMaterializedOnOrganizationReads()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "tag-legacy-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var note = await CreateNoteAsync(store, owner.UserId, tags: ["旧数据标签", "课堂"]);
        var ledgerPath = Path.Combine(_storage, "materials", owner.UserId.ToString("D"), "ledger.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        ledger.Remove("tags");
        ledger.Remove("noteTags");
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(RequestJson));

        var tags = (await client.GetFromJsonAsync<ApiResponse<IReadOnlyList<NativeNoteTagDto>>>(
            Root + "/tags"))!.Data!;
        Assert.Equal(new[] { "旧数据标签", "课堂" }, tags.Select(tag => tag.Name)
            .OrderBy(name => name, StringComparer.Ordinal));
        var assignments = (await client.GetFromJsonAsync<ApiResponse<NativeNoteTagAssignmentDto>>(
            $"{Root}/{note.NoteId}/tags"))!.Data!;
        Assert.Equal(new[] { "旧数据标签", "课堂" }, assignments.Tags
            .Select(tag => tag.Name).OrderBy(name => name, StringComparer.Ordinal));
        var directory = await GetDirectoryAsync(client, null);
        Assert.Equal(new[] { "旧数据标签", "课堂" }, Assert.Single(directory.Items).Tags!
            .Select(tag => tag.Name).OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task TagRenameMergeIncludesRecycledNotesAndBrowseShowsActivePaths()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "tag-merge-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var course = await store.CreateFolderAsync(owner.UserId, new("课程"));
        var child = await store.CreateFolderAsync(owner.UserId, new("机器学习", course.FolderId));
        var active = await CreateNoteAsync(store, owner.UserId, child.FolderId,
            tags: ["旧名称", "目标名称"]);
        var recycled = await CreateNoteAsync(store, owner.UserId, tags: ["旧名称"]);
        var oldTag = (await store.GetNoteTagsAsync(owner.UserId, active.NoteId)).Tags
            .Single(tag => tag.Name == "旧名称");
        var targetTag = (await store.GetNoteTagsAsync(owner.UserId, active.NoteId)).Tags
            .Single(tag => tag.Name == "目标名称");
        var recycledAt = await recycle.SoftDeleteAsync(owner.UserId, recycled.NoteId);
        var preview = (await client.GetFromJsonAsync<ApiResponse<NativeNoteTagRenamePreviewDto>>(
            $"{Root}/tags/{oldTag.TagId}/rename-preview?name={Uri.EscapeDataString("目标名称")}"))!.Data!;
        Assert.Equal(targetTag.TagId, preview.TargetTagId);
        Assert.Equal(2, preview.SourceNoteCount);
        Assert.Equal(1, preview.SourceRecycledNoteCount);
        Assert.Equal(1, preview.TargetNoteCount);

        var unconfirmed = await client.PatchAsJsonAsync($"{Root}/tags/{oldTag.TagId}",
            new RenameNativeNoteTagRequest("目标名称"));
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
        await store.SetNoteTagsAsync(owner.UserId, active.NoteId,
            new SetNativeNoteTagsRequest(["目标名称", "新增关联"]));
        var staleConfirmation = await client.PatchAsJsonAsync($"{Root}/tags/{oldTag.TagId}",
            new RenameNativeNoteTagRequest("目标名称", MergeExisting: true,
                ExpectedTargetTagId: preview.TargetTagId, ExpectedPreviewToken: preview.PreviewToken));
        Assert.Equal(HttpStatusCode.Conflict, staleConfirmation.StatusCode);
        preview = (await client.GetFromJsonAsync<ApiResponse<NativeNoteTagRenamePreviewDto>>(
            $"{Root}/tags/{oldTag.TagId}/rename-preview?name={Uri.EscapeDataString("目标名称")}"))!.Data!;
        var merged = await client.PatchAsJsonAsync($"{Root}/tags/{oldTag.TagId}",
            new RenameNativeNoteTagRequest("目标名称", MergeExisting: true,
                ExpectedTargetTagId: preview.TargetTagId, ExpectedPreviewToken: preview.PreviewToken));
        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);

        var browsed = (await client.GetFromJsonAsync<ApiResponse<NativeNoteTagBrowsePageDto>>(
            $"{Root}/tags/{targetTag.TagId}/directory?sort=recent_created&offset=0&limit=50"))!.Data!;
        Assert.Equal(1, browsed.Total);
        var item = Assert.Single(browsed.Items);
        Assert.Equal(active.NoteId, item.NoteId);
        Assert.Equal(child.FolderId, item.FolderId);
        Assert.Equal(new[] { "课程", "机器学习" }, item.FolderPath.Select(segment => segment.Name));
        Assert.DoesNotContain(browsed.Items, row => row.NoteId == recycled.NoteId);

        await recycle.RestoreAsync(owner.UserId, recycled.NoteId, recycledAt.DeletedAt);
        var restoredTags = (await store.GetNoteTagsAsync(owner.UserId, recycled.NoteId)).Tags;
        Assert.Equal(new[] { targetTag.TagId }, restoredTags.Select(tag => tag.TagId));
    }

    [Fact]
    public async Task RenamingOnlyTagCasePreservesIdentityAndUpdatesDisplayName()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "tag-case-owner");
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var note = await CreateNoteAsync(store, owner.UserId, tags: ["AI"]);
        var before = Assert.Single((await store.GetNoteTagsAsync(owner.UserId, note.NoteId)).Tags);

        var renamed = await store.RenameTagAsync(owner.UserId, before.TagId,
            new RenameNativeNoteTagRequest("ai"));
        var after = Assert.Single((await store.GetNoteTagsAsync(owner.UserId, note.NoteId)).Tags);

        Assert.Equal(before.TagId, renamed.TagId);
        Assert.Equal(before.TagId, after.TagId);
        Assert.Equal("ai", renamed.Name);
    }

    [Fact]
    public async Task TagRestoreRequiresReuseConfirmationSkipsPurgedNotesAndPurgeRemovesSnapshot()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "tag-restore-owner");
        var folder = await _factory.Services.GetRequiredService<NoteMaterialUploadStore>()
            .CreateFolderAsync(owner.UserId, new("标签回收目录"));
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var first = await CreateNoteAsync(store, owner.UserId, folder.FolderId, ["共享"]);
        var second = await CreateNoteAsync(store, owner.UserId, folder.FolderId, ["共享"]);
        var tag = (await store.GetNoteTagsAsync(owner.UserId, first.NoteId)).Tags.Single();
        var deletedTag = await store.DeleteTagAsync(owner.UserId, tag.TagId);
        Assert.Empty((await store.GetNoteTagsAsync(owner.UserId, first.NoteId)).Tags);
        Assert.Equal(2, Assert.Single(await store.ListDeletedTagsAsync(owner.UserId)).AssociatedNoteCount);

        await recycle.SoftDeleteFolderAsync(owner.UserId, folder.FolderId);
        var recycled = Assert.Single((await recycle.ListDeletedAsync(owner.UserId))
            .Where(item => item.NoteId == first.NoteId));
        await recycle.PurgeAsync(owner.UserId, first.NoteId, recycled.DeletedAt);
        Assert.Equal(1, Assert.Single(await store.ListDeletedFoldersAsync(owner.UserId)).NoteCount);
        Assert.Equal(1, Assert.Single(await store.ListDeletedTagsAsync(owner.UserId)).AssociatedNoteCount);
        var third = await CreateNoteAsync(store, owner.UserId, tags: ["共享"]);
        var existingTag = (await store.GetNoteTagsAsync(owner.UserId, third.NoteId)).Tags.Single();
        var preview = await store.GetTagRestorePreviewAsync(owner.UserId,
            deletedTag.TagId, deletedTag.DeletedAt);
        Assert.True(preview.RequiresReuseConfirmation);
        Assert.Equal(1, preview.RemainingNoteCount);
        Assert.Equal(1, preview.AdditionalAssociationCount);
        Assert.Equal(existingTag.TagId, preview.ExistingTagId);
        await Assert.ThrowsAsync<DomainException>(() => store.RestoreTagAsync(owner.UserId,
            deletedTag.TagId, deletedTag.DeletedAt, confirmExistingTag: false));

        await store.RenameTagAsync(owner.UserId, existingTag.TagId,
            new RenameNativeNoteTagRequest("共享已改名"));
        await Assert.ThrowsAsync<DomainException>(() => store.RestoreTagAsync(
            owner.UserId, deletedTag.TagId, deletedTag.DeletedAt,
            confirmExistingTag: true, expectedExistingTagId: preview.ExistingTagId));

        var replacement = await CreateNoteAsync(store, owner.UserId, tags: ["共享"]);
        var replacementTag = Assert.Single(
            (await store.GetNoteTagsAsync(owner.UserId, replacement.NoteId)).Tags);
        var refreshedPreview = await store.GetTagRestorePreviewAsync(owner.UserId,
            deletedTag.TagId, deletedTag.DeletedAt);
        Assert.Equal(replacementTag.TagId, refreshedPreview.ExistingTagId);
        var restored = await store.RestoreTagAsync(owner.UserId, deletedTag.TagId,
            deletedTag.DeletedAt, confirmExistingTag: true,
            expectedExistingTagId: refreshedPreview.ExistingTagId);
        Assert.Equal(1, restored.AssociatedNoteCount);
        var current = (await store.GetNoteTagsAsync(owner.UserId, second.NoteId)).Tags;
        Assert.Single(current);
        Assert.Equal(refreshedPreview.ExistingTagId, current[0].TagId);
        await Assert.ThrowsAsync<DomainException>(() =>
            store.GetNoteTagsAsync(owner.UserId, first.NoteId));

        var deletedAgain = await store.DeleteTagAsync(owner.UserId, restored.TagId);
        Assert.True(await store.PurgeTagAsync(owner.UserId, restored.TagId, deletedAgain.DeletedAt));
        Assert.Empty(await store.ListDeletedTagsAsync(owner.UserId));
        Assert.Empty((await store.GetNoteTagsAsync(owner.UserId, second.NoteId)).Tags);
    }

    [Fact]
    public async Task BatchRestoreProcessesFolderBeforeItsNotesAndReturnsRequestOrder()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "folder-batch-restore-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("批量恢复目录"));
        var note = await CreateNoteAsync(store, owner.UserId, folder.FolderId);
        var deletedFolder = await recycle.SoftDeleteFolderAsync(owner.UserId, folder.FolderId);
        var recycleBinPage = (await client.GetFromJsonAsync<ApiResponse<UnifiedRecycleBinPageDto>>(
            "/api/v1/recycle-bin?domain=notes"))!.Data!;
        var deletedNote = Assert.Single(recycleBinPage.Items,
            item => item.Type == "note" && item.Id == note.NoteId);
        Assert.NotNull(deletedNote.Revision);

        var response = await client.PostAsJsonAsync("/api/v1/recycle-bin/restore",
            new UnifiedRecycleBinRestoreRequest([
                new UnifiedRecycleBinRestoreItem("notes", "note", note.NoteId,
                    deletedNote.Revision!.Value, Guid.NewGuid()),
                new UnifiedRecycleBinRestoreItem("notes", "folder", folder.FolderId,
                    ExpectedDeletedAt: deletedFolder.DeletedAt),
            ]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var receipt = (await response.Content
            .ReadFromJsonAsync<ApiResponse<UnifiedRecycleBinRestoreResponse>>())!.Data!;
        Assert.Equal(new[] { "note", "folder" }, receipt.Results.Select(item => item.Type));
        Assert.All(receipt.Results, item => Assert.Equal("succeeded", item.Status));
        var restoredNote = Assert.Single((await GetDirectoryAsync(client, folder.FolderId)).Items);
        Assert.Equal(note.NoteId, restoredNote.NoteId);
        Assert.Equal(folder.FolderId, restoredNote.FolderId);
    }

    [Fact]
    public async Task FolderRestoreFallsBackToRootAndUsesFreshSequentialNames()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-restore-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var parent = await store.CreateFolderAsync(owner.UserId, new("原目录"));
        var child = await store.CreateFolderAsync(owner.UserId, new("子目录", parent.FolderId));
        var note = await CreateNoteAsync(store, owner.UserId, child.FolderId,
            tags: ["保留标签"]);
        var before = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();

        var childDeleted = await recycle.SoftDeleteFolderAsync(owner.UserId, child.FolderId);
        await recycle.SoftDeleteFolderAsync(owner.UserId, parent.FolderId);
        await store.CreateFolderAsync(owner.UserId, new("原目录"));
        await store.CreateFolderAsync(owner.UserId, new("子目录"));
        await store.CreateFolderAsync(owner.UserId, new("子目录（恢复）"));

        var preview = (await client.GetFromJsonAsync<ApiResponse<NativeNoteFolderRestorePreviewDto>>(
            $"{Root}/folders/{child.FolderId}/restore-preview?expectedDeletedAt={Uri.EscapeDataString(childDeleted.DeletedAt.ToString("O"))}"))!.Data!;
        Assert.True(preview.ParentMissing);
        Assert.Equal("子目录（恢复 2）", preview.ProposedName);
        Assert.Empty(preview.TargetPath);
        var unconfirmed = await client.PostAsJsonAsync($"{Root}/folders/{child.FolderId}/restore",
            new RestoreNativeNoteFolderRequest(childDeleted.DeletedAt));
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);

        var response = await client.PostAsJsonAsync($"{Root}/folders/{child.FolderId}/restore",
            new RestoreNativeNoteFolderRequest(childDeleted.DeletedAt,
                ConfirmRootFallback: true, ExpectedRestoredName: preview.ProposedName));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var restoredFolder = (await response.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderRecycleDto>>())!.Data!;
        Assert.Equal(child.FolderId, restoredFolder.FolderId);
        Assert.Equal("子目录（恢复 2）", restoredFolder.Name);
        var root = await GetDirectoryAsync(client, null);
        Assert.Empty(root.Items);
        Assert.Contains(root.Folders, item => item.FolderId == child.FolderId);
        var restoredNote = Assert.Single((await GetDirectoryAsync(client, child.FolderId)).Items);
        Assert.Equal(note.NoteId, restoredNote.NoteId);
        Assert.Equal(child.FolderId, restoredNote.FolderId);
        Assert.Equal(new[] { "子目录（恢复 2）" },
            restoredNote.FolderPath.Select(segment => segment.Name));
        Assert.Equal(before, await ReadSnapshotAsync(store, owner.UserId, note.NoteId));
    }

    [Fact]
    public async Task FolderRestoreRequiresConfirmationForSuffixWhenOriginalParentExists()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-name-confirm-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var parent = await store.CreateFolderAsync(owner.UserId, new("课程"));
        var folder = await store.CreateFolderAsync(owner.UserId, new("机器学习", parent.FolderId));
        var deleted = await recycle.SoftDeleteFolderAsync(owner.UserId, folder.FolderId);
        await store.CreateFolderAsync(owner.UserId, new("机器学习", parent.FolderId));
        await store.CreateFolderAsync(owner.UserId, new("机器学习（恢复）", parent.FolderId));

        var preview = (await client.GetFromJsonAsync<ApiResponse<NativeNoteFolderRestorePreviewDto>>(
            $"{Root}/folders/{folder.FolderId}/restore-preview?expectedDeletedAt={Uri.EscapeDataString(deleted.DeletedAt.ToString("O"))}"))!.Data!;
        Assert.False(preview.ParentMissing);
        Assert.Equal("机器学习（恢复 2）", preview.ProposedName);
        var unconfirmed = await client.PostAsJsonAsync($"{Root}/folders/{folder.FolderId}/restore",
            new RestoreNativeNoteFolderRequest(deleted.DeletedAt));
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);

        var confirmed = await client.PostAsJsonAsync($"{Root}/folders/{folder.FolderId}/restore",
            new RestoreNativeNoteFolderRequest(deleted.DeletedAt,
                ExpectedRestoredName: preview.ProposedName));
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var restored = (await confirmed.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderRecycleDto>>())!.Data!;
        Assert.Equal(preview.ProposedName, restored.Name);
        var repeated = await recycle.RestoreFolderAsync(owner.UserId, folder.FolderId,
            deleted.DeletedAt, confirmRootFallback: false,
            expectedRestoredName: preview.ProposedName);
        Assert.False(repeated.Changed);
    }

    [Fact]
    public async Task FolderDeleteRequiresFreshImpactPreviewAndPurgedFolderIdCannotBeReused()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "folder-delete-preview-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("待回收"));
        var preview = await store.GetFolderDeletePreviewAsync(owner.UserId, folder.FolderId);
        await CreateNoteAsync(store, owner.UserId, folder.FolderId);

        var stale = await client.DeleteAsync($"{Root}/folders/{folder.FolderId}?expectedPreviewToken=" +
            Uri.EscapeDataString(preview.PreviewToken));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains(await store.ListFoldersAsync(owner.UserId),
            item => item.FolderId == folder.FolderId);

        var currentPreview = await store.GetFolderDeletePreviewAsync(owner.UserId,
            folder.FolderId);
        Assert.Equal(1, currentPreview.NoteCount);
        var deleteResponse = await client.DeleteAsync(
            $"{Root}/folders/{folder.FolderId}?expectedPreviewToken=" +
            Uri.EscapeDataString(currentPreview.PreviewToken));
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        var deleted = (await deleteResponse.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderRecycleDto>>())!.Data!;
        Assert.Equal(1, deleted.NoteCount);
        var repeatedDelete = await recycle.SoftDeleteFolderAsync(owner.UserId, folder.FolderId);
        Assert.False(repeatedDelete.Changed);
        await recycle.RestoreFolderAsync(owner.UserId, folder.FolderId,
            deleted.DeletedAt, confirmRootFallback: false);
        var staleReplay = await client.DeleteAsync(
            $"{Root}/folders/{folder.FolderId}?expectedPreviewToken=" +
            Uri.EscapeDataString(currentPreview.PreviewToken));
        Assert.Equal(HttpStatusCode.Conflict, staleReplay.StatusCode);
        Assert.Contains(await store.ListFoldersAsync(owner.UserId),
            item => item.FolderId == folder.FolderId);

        var restoredPreview = await store.GetFolderDeletePreviewAsync(owner.UserId,
            folder.FolderId);
        var deletedAgain = await recycle.SoftDeleteFolderAsync(owner.UserId,
            folder.FolderId, expectedPreviewToken: restoredPreview.PreviewToken);
        Assert.True(await recycle.PurgeFolderAsync(owner.UserId, folder.FolderId,
            deletedAgain.DeletedAt));

        await Assert.ThrowsAsync<DomainException>(() => store.CreateFolderAsync(owner.UserId,
            new CreateNativeNoteFolderRequest("复用旧标识", FolderId: folder.FolderId)));
    }

    [Fact]
    public async Task RecycleBinReadResumesFolderDeletionInterruptedAfterItsSnapshotWasWritten()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "folder-delete-resume-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("中断恢复"));
        var note = await CreateNoteAsync(store, owner.UserId, folder.FolderId);

        var pending = await store.DeleteFolderTreeAsync(owner.UserId, folder.FolderId);
        Assert.True(pending.Pending);
        Assert.Empty((await store.ListDeletedAsync(owner.UserId)));
        await Assert.ThrowsAsync<DomainException>(() => store.SetNoteTagsAsync(
            owner.UserId, note.NoteId, new SetNativeNoteTagsRequest(["不应写入回收中的笔记"])));

        var response = await client.GetFromJsonAsync<ApiResponse<UnifiedRecycleBinPageDto>>(
            "/api/v1/recycle-bin?domain=notes");
        Assert.NotNull(response?.Data);
        Assert.Contains(response!.Data!.Items, item =>
            item.Type == "folder" && item.Id == folder.FolderId);
        Assert.Contains(response.Data.Items, item =>
            item.Type == "note" && item.Id == note.NoteId);
        Assert.False(Assert.Single(await store.ListDeletedFoldersAsync(owner.UserId)).Pending);
    }

    [Fact]
    public async Task FolderRecycleBlocksAnActiveRecordingUntilThatSessionEnds()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "folder-recording-lease-owner");
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("录音占用目录"));
        var request = await CreateNoteAsync(store, owner.UserId, folder.FolderId);
        using var input = JsonDocument.Parse(request.InputJson);
        var recordingId = input.RootElement.GetProperty("recordings")[0]
            .GetProperty("id").GetGuid();

        await store.SetRecordingLeaseAsync(owner.UserId, request.NoteId,
            new SetNativeNoteRecordingLeaseRequest(recordingId, true, "Windows"));
        await Assert.ThrowsAsync<DomainException>(() =>
            store.DeleteFolderTreeAsync(owner.UserId, folder.FolderId));

        await store.SetRecordingLeaseAsync(owner.UserId, request.NoteId,
            new SetNativeNoteRecordingLeaseRequest(recordingId, false));
        var deleted = await store.DeleteFolderTreeAsync(owner.UserId, folder.FolderId);
        Assert.True(deleted.Changed);
    }

    [Fact]
    public async Task RestoringOneNoteFromDeletedFolderMovesItToRootAndLeavesOtherItemsForFolderRestore()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-single-restore-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("笔记目录"));
        var note = await CreateNoteAsync(store, owner.UserId, folder.FolderId);
        var folderRecycle = await recycle.SoftDeleteFolderAsync(owner.UserId, folder.FolderId);
        var deletedNote = Assert.Single(await recycle.ListDeletedAsync(owner.UserId));

        await recycle.RestoreAsync(owner.UserId, note.NoteId, deletedNote.DeletedAt);
        var rootPage = await GetDirectoryAsync(client, null);
        Assert.Equal(note.NoteId, Assert.Single(rootPage.Items).NoteId);
        Assert.Empty(rootPage.Items[0].FolderPath);
        var deletedFolders = await store.ListDeletedFoldersAsync(owner.UserId);
        Assert.Equal(0, Assert.Single(deletedFolders).NoteCount);

        await recycle.RestoreFolderAsync(owner.UserId, folder.FolderId,
            folderRecycle.DeletedAt, confirmRootFallback: false);
        Assert.Equal(note.NoteId, Assert.Single((await GetDirectoryAsync(client, null)).Items).NoteId);
        Assert.Empty(await store.ListDeletedFoldersAsync(owner.UserId));
    }

    [Fact]
    public async Task CompletingNewNoteUploadAfterFolderRecycleKeepsUploadPendingInsteadOfMovingToRoot()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "folder-upload-race-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("上传目标"));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var request = fixture.Request with { FolderId = folder.FolderId };
        await store.BeginAsync(owner.UserId, request);

        await recycle.SoftDeleteFolderAsync(owner.UserId, folder.FolderId);
        for (var fileIndex = 0; fileIndex < fixture.Content.Count; fileIndex++)
        {
            var bytes = fixture.Content[fileIndex];
            var partCount = (bytes.Length + NoteMaterialUploadOptions.PartSizeBytes - 1)
                / NoteMaterialUploadOptions.PartSizeBytes;
            for (var partIndex = 0; partIndex < partCount; partIndex++)
            {
                var start = partIndex * NoteMaterialUploadOptions.PartSizeBytes;
                var chunk = bytes.AsSpan(start,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - start))
                    .ToArray();
                var hash = Convert.ToHexString(SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(owner.UserId, request.VersionId, fileIndex,
                    partIndex, hash, new MemoryStream(chunk));
            }
        }

        var error = await Assert.ThrowsAsync<DomainException>(
            () => store.CompleteAsync(owner.UserId, request.VersionId));
        Assert.Contains("目标目录", error.Message);
        var root = await GetDirectoryAsync(client, null);
        Assert.Empty(root.Items);
        Assert.Empty(root.Folders);
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_storage)) Directory.Delete(_storage, recursive: true);
    }

    private static async Task<BeginNoteMaterialUploadRequest> CreateNoteAsync(
        NoteMaterialUploadStore store,
        Guid userId,
        Guid? folderId = null,
        IReadOnlyList<string>? tags = null)
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        var request = fixture.Request with { FolderId = folderId };
        IReadOnlyList<byte[]> content = fixture.Content;
        if (tags is not null)
        {
            var updated = WithTags(request, content, tags);
            request = updated.Request;
            content = updated.Content;
        }
        await store.BeginAsync(userId, request);
        for (var fileIndex = 0; fileIndex < content.Count; fileIndex++)
        {
            var bytes = content[fileIndex];
            for (var partIndex = 0;
                 partIndex < (bytes.Length + NoteMaterialUploadOptions.PartSizeBytes - 1)
                    / NoteMaterialUploadOptions.PartSizeBytes;
                 partIndex++)
            {
                var start = partIndex * NoteMaterialUploadOptions.PartSizeBytes;
                var chunk = bytes.AsSpan(start,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - start)).ToArray();
                var hash = Convert.ToHexString(SHA256.HashData(chunk)).ToLowerInvariant();
                await store.UploadPartAsync(userId, request.VersionId, fileIndex, partIndex,
                    hash, new MemoryStream(chunk));
            }
        }
        await store.CompleteAsync(userId, request.VersionId);
        return request;
    }

    private static (BeginNoteMaterialUploadRequest Request, IReadOnlyList<byte[]> Content) WithTags(
        BeginNoteMaterialUploadRequest request,
        IReadOnlyList<byte[]> content,
        IReadOnlyList<string> tags)
    {
        var input = JsonNode.Parse(request.InputJson)!.AsObject();
        var note = input["note"]!.AsObject();
        note["tags"] = JsonSerializer.SerializeToNode(tags, RequestJson);
        var noteJson = note.ToJsonString(RequestJson);
        var inputJson = input.ToJsonString(RequestJson);
        var manifest = JsonNode.Parse(request.ManifestJson)!.AsObject();
        manifest["inputSha256"] = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(inputJson))).ToLowerInvariant();
        var noteFile = manifest["files"]!.AsArray()[0]!.AsObject();
        noteFile["sha256"] = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(noteJson))).ToLowerInvariant();
        noteFile["sizeBytes"] = Encoding.UTF8.GetByteCount(noteJson);
        var updatedContent = content.ToArray();
        updatedContent[0] = Encoding.UTF8.GetBytes(noteJson);
        return (request with
        {
            InputJson = inputJson,
            ManifestJson = manifest.ToJsonString(RequestJson),
        }, updatedContent);
    }

    private static async Task<NativeNoteDirectoryPageDto> GetDirectoryAsync(
        HttpClient client, Guid? folderId)
    {
        var folder = folderId is { } id ? $"&folderId={id:D}" : string.Empty;
        return (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?includeDescendants=true&offset=0&limit=50{folder}"))!.Data!;
    }

    private static async Task<NoteSnapshot> ReadSnapshotAsync(
        NoteMaterialUploadStore store, Guid userId, Guid noteId)
    {
        var current = await store.GetCurrentAsync(userId, noteId);
        using var output = new MemoryStream();
        await store.ReadFileAsync(userId, current.Upload.VersionId, 0, output);
        return new NoteSnapshot(noteId, current.Upload.VersionId, current.InputJson,
            current.ManifestJson, Convert.ToHexString(SHA256.HashData(output.ToArray())));
    }

    private sealed record NoteSnapshot(Guid NoteId, Guid VersionId, string InputJson,
        string ManifestJson, string FirstFileSha256);
}
