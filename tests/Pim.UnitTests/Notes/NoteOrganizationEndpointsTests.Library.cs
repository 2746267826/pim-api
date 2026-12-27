using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Common;
using Pim.Core.Modules;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed partial class NoteOrganizationEndpointsTests
{
    [Fact]
    public async Task RecordingMarkerEndpointsUseSessionIdentityAndRequireItsActiveLease()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "recording-markers");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var note = await CreateNoteAsync(store, owner.UserId);
        var sessionId = Guid.NewGuid();
        var root = $"{Root}/{note.NoteId}/recordings/{sessionId}/markers";
        var lease = await client.PutAsJsonAsync($"{Root}/{note.NoteId}/recording-lease",
            new { sessionId, active = true, deviceName = "Android" });
        lease.EnsureSuccessStatusCode();

        var created = await client.PostAsJsonAsync(root,
            new { sessionId, offsetSamples = 240_000L, text = "关键定义" });
        created.EnsureSuccessStatusCode();
        var marker = (await created.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteRecordingMarkerDto>>())!.Data!;
        Assert.Equal(note.NoteId, marker.NoteId);
        Assert.Equal(sessionId, marker.RecordingId);

        var listed = (await client.GetFromJsonAsync<ApiResponse<NativeNoteRecordingMarkersDto>>(root))!.Data!;
        Assert.Equal(16_000, listed.SampleRateHz);
        Assert.Equal(marker.Id, Assert.Single(listed.Items).Id);
        var updated = await client.PutAsJsonAsync($"{root}/{marker.Id}",
            new { text = "修订后的重点" });
        updated.EnsureSuccessStatusCode();
        var changed = (await updated.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteRecordingMarkerDto>>())!.Data!;
        Assert.Equal("修订后的重点", changed.Text);

        (await client.PutAsJsonAsync($"{Root}/{note.NoteId}/recording-lease",
            new { sessionId, active = false })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(root,
            new { sessionId, offsetSamples = 320_000L, text = "结束后不可新建" })).StatusCode);
        (await client.DeleteAsync($"{root}/{marker.Id}")).EnsureSuccessStatusCode();
        Assert.Empty((await client.GetFromJsonAsync<ApiResponse<NativeNoteRecordingMarkersDto>>(root))!
            .Data!.Items);
    }

    [Fact]
    public async Task MarkersFollowTheNoteAcrossPagesTagsFavoritesSearchMoveRestoreAndPurge()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "mark-owner");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "mark-other");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var foreign = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var course = await store.CreateFolderAsync(owner.UserId, new("课程"));
        var child = await store.CreateFolderAsync(owner.UserId, new("研究", course.FolderId));
        await CreateNoteAsync(store, owner.UserId, child.FolderId, ["课堂"]);
        await CreateNoteAsync(store, owner.UserId, child.FolderId, ["课堂"]);
        var before = await GetDirectoryAsync(client, course.FolderId);
        var original = before.Items.Last();
        var tag = Assert.Single(original.Tags!);
        var noteId = original.NoteId;
        var markers = $"{Root}/{noteId}/markers";
        var firstUrl = $"{Root}/directory?folderId={course.FolderId}&limit=1";
        var old = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(firstUrl))!.Data!;
        Assert.NotNull(old.NextCursor);
        Assert.Equal(HttpStatusCode.NotFound,
            (await foreign.PutAsJsonAsync(markers, new { isPinned = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(markers, new { })).StatusCode);
        (await client.PutAsJsonAsync(markers, new { isPinned = true })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(markers, new { isFavorite = true })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(markers, new { isFavorite = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.GetAsync(firstUrl + "&cursor=" + old.NextCursor)).StatusCode);
        var pinned = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(firstUrl))!.Data!;
        var row = Assert.Single(pinned.Items);
        Assert.Equal(noteId, row.NoteId);
        Assert.True(row.IsPinned && row.IsFavorite);
        Assert.Equal(original.CreatedAt, row.CreatedAt);
        Assert.Equal(original.LastModifiedAt, row.LastModifiedAt);
        Assert.Equal(original.CurrentVersionId, row.CurrentVersionId);
        var next = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            firstUrl + "&cursor=" + pinned.NextCursor))!.Data!;
        Assert.Equal(before.Items[0].NoteId, Assert.Single(next.Items).NoteId);
        Assert.Empty((await GetDirectoryAsync(client, null)).Items);
        var tagged = (await client.GetFromJsonAsync<ApiResponse<NativeNoteTagBrowsePageDto>>(
            $"{Root}/tags/{tag.TagId}/directory?sort=recent_created"))!.Data!;
        Assert.Equal(noteId, tagged.Items[0].NoteId);
        var results = (await client.GetFromJsonAsync<ApiResponse<GlobalSearchResult>>(
            "/api/v1/search?q=研究方法&scope=note&noteFields=title"))!.Data!;
        var hit = Assert.Single(results.Items, result => result.Id == noteId.ToString("D"));
        Assert.True(hit.IsFavorite == true && hit.IsPinned == true);
        Assert.Equal(child.FolderId, hit.FolderPath!.Last().FolderId);
        var all = await BulkPostAsync<NativeNoteBulkScopeDto>(client, "scope",
            new { scope = "search", q = "研究方法", noteFields = "title,body" });
        Assert.Equal(2, all.NoteIds.Count);
        Assert.Empty(all.FolderIds);
        await store.MoveFolderAsync(owner.UserId, child.FolderId, new(null));
        async Task<NativeNoteDirectoryPageDto> Favorites() =>
            (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(Root + "/favorites"))!.Data!;
        Assert.Equal(child.FolderId, Assert.Single(Assert.Single((await Favorites()).Items).FolderPath).FolderId);
        var deleted = await recycle.SoftDeleteAsync(owner.UserId, noteId);
        Assert.Empty((await Favorites()).Items);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PutAsJsonAsync(markers, new { isFavorite = false })).StatusCode);
        await recycle.RestoreAsync(owner.UserId, noteId, deleted.DeletedAt);
        Assert.True(Assert.Single((await Favorites()).Items).IsPinned);
        (await client.PutAsJsonAsync(markers, new { isPinned = false })).EnsureSuccessStatusCode();
        Assert.False(Assert.Single((await Favorites()).Items).IsPinned);
        var final = await recycle.SoftDeleteAsync(owner.UserId, noteId);
        await recycle.PurgeAsync(owner.UserId, noteId, final.DeletedAt);
        Assert.Empty((await Favorites()).Items);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Root}/{noteId}/organization")).StatusCode);
    }

    [Fact]
    public async Task BulkSelectionCollapsesSubtreesAndAtomicPreviewRejectsMembershipOrTargetChanges()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "bulk-move");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var parent = await store.CreateFolderAsync(owner.UserId, new("Class"));
        var child = await store.CreateFolderAsync(owner.UserId, new("子目录", parent.FolderId));
        var dest = await store.CreateFolderAsync(owner.UserId, new("目标"));
        var existing = await store.CreateFolderAsync(owner.UserId, new("class", dest.FolderId));
        var inside = await CreateNoteAsync(store, owner.UserId, child.FolderId);
        var single = await CreateNoteAsync(store, owner.UserId);
        var root = await BulkPostAsync<NativeNoteBulkScopeDto>(client, "scope", new { scope = "directory" });
        Assert.Equal(single.NoteId, Assert.Single(root.NoteIds));
        Assert.Equal(2, root.FolderIds.Count);
        var input = new NativeNoteBulkPreviewRequest("move",
            [new("folder", parent.FolderId), new("folder", child.FolderId), new("note", inside.NoteId),
                new("note", single.NoteId), new("note", single.NoteId)], dest.FolderId);
        var preview = await BulkPostAsync<NativeNoteBulkPreviewDto>(client, "preview", input);
        Assert.Equal(2, preview.Items.Count);
        Assert.Equal(2, preview.FolderCount);
        Assert.Equal(2, preview.NoteCount);
        Assert.False(preview.CanSubmit);
        Assert.Contains(preview.Items, item => item.Status == NativeNoteBulkPreviewStatus.rename);
        var cycle = await store.PreviewBulkAsync(owner.UserId, input with { TargetFolderId = child.FolderId });
        Assert.False(cycle.CanSubmit);
        var request = input with { Items = [new("folder", parent.FolderId, " 新  课 "), new("note", single.NoteId)] };
        var ready = await store.PreviewBulkAsync(owner.UserId, request);
        Assert.True(ready.CanSubmit);
        var added = await CreateNoteAsync(store, owner.UserId, parent.FolderId);
        var op = Guid.NewGuid();
        var stale = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", Attempt(request, ready, op));
        Assert.Equal(NativeNoteBulkReceiptStatus.stale, stale.Status);
        Assert.Null((await store.GetOrganizationAsync(owner.UserId, single.NoteId)).FolderId);
        var revised = await store.PreviewBulkAsync(owner.UserId, request);
        Assert.Equal(3, revised.NoteCount);
        await store.RenameFolderAsync(owner.UserId, dest.FolderId, new("变更后"));
        var movedTarget = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", Attempt(request, revised, op));
        Assert.Equal(NativeNoteBulkReceiptStatus.stale, movedTarget.Status);
        var confirmed = await store.PreviewBulkAsync(owner.UserId, request);
        Assert.Equal("变更后", Assert.Single(confirmed.TargetPath).Name);
        await CreateNoteAsync(store, owner.UserId);
        var attempt = Attempt(request, confirmed, op);
        var submissions = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", attempt)));
        Assert.All(submissions, result => Assert.All(result.Items, item =>
            Assert.Equal(NativeNoteBulkResultStatus.succeeded, item.Status)));
        Assert.Equal(submissions[0].RecordedAt, submissions[1].RecordedAt);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "/bulk/execute",
            attempt with { TargetFolderId = null })).StatusCode);
        var directory = await GetDirectoryAsync(client, dest.FolderId);
        Assert.Contains(directory.Folders, folder => folder.FolderId == existing.FolderId && folder.Name == "class");
        Assert.Contains(directory.Folders, folder => folder.FolderId == parent.FolderId && folder.Name == "新  课");
        Assert.Equal(child.FolderId, directory.Items.Single(item => item.NoteId == inside.NoteId).FolderId);
        Assert.Equal(parent.FolderId, directory.Items.Single(item => item.NoteId == added.NoteId).FolderId);
        Assert.Equal(dest.FolderId, directory.Items.Single(item => item.NoteId == single.NoteId).FolderId);
        Assert.False((await store.PreviewBulkAsync(owner.UserId, request)).CanSubmit);
    }

    [Fact]
    public async Task BulkRecycleProtectsEntireRecordingGroupAndRetriesOnlyFailedRoots()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "bulk-recycle");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var recycle = _factory.Services.GetRequiredService<NativeNoteRecycleService>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("课程"));
        var recording = await CreateNoteAsync(store, owner.UserId, folder.FolderId);
        await CreateNoteAsync(store, owner.UserId, folder.FolderId);
        var single = await CreateNoteAsync(store, owner.UserId);
        await store.SetMarkersAsync(owner.UserId, recording.NoteId, new(true, true));
        var input = new NativeNoteBulkPreviewRequest("recycle", [new("folder", folder.FolderId), new("note", single.NoteId)]);
        var preview = await store.PreviewBulkAsync(owner.UserId, input);
        var op = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var sessionUrl = $"{Root}/{recording.NoteId}/recording-lease";
        foreach (var sessionId in new[] { first, second })
        {
            var started = await client.PutAsJsonAsync(sessionUrl,
                new { sessionId, active = true, deviceName = "手机" });
            started.EnsureSuccessStatusCode();
            var lease = (await started.Content
                .ReadFromJsonAsync<ApiResponse<NativeNoteRecordingLeaseDto>>())!.Data!;
            Assert.Equal(sessionId, lease.SessionId);
            Assert.True(lease.Active);
        }
        var recordingPreview = await BulkPostAsync<NativeNoteBulkPreviewDto>(client, "preview", input);
        Assert.Contains(recordingPreview.Items, item => item.Id == folder.FolderId &&
            item.Status == NativeNoteBulkPreviewStatus.recording);
        (await client.PutAsJsonAsync(sessionUrl, new { sessionId = first, active = false })).EnsureSuccessStatusCode();
        var lateStart = await client.PutAsJsonAsync(sessionUrl,
            new { sessionId = first, active = true, deviceName = "迟到的开始" });
        var fencedLease = (await lateStart.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteRecordingLeaseDto>>())!.Data!;
        Assert.False(fencedLease.Active);
        Assert.Equal("手机", (await store.GetOrganizationAsync(owner.UserId, recording.NoteId)).RecordingDevice);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{Root}/{recording.NoteId}")).StatusCode);
        var attempt = Attempt(input, preview, op);
        var partial = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", attempt);
        Assert.Equal(NativeNoteBulkReceiptStatus.completed, partial.Status);
        Assert.Contains(partial.Items, item => item.Id == folder.FolderId &&
            item.Status == NativeNoteBulkResultStatus.failed);
        Assert.Contains(partial.Items, item => item.Id == single.NoteId &&
            item.Status == NativeNoteBulkResultStatus.succeeded);
        Assert.Equal(2, (await GetDirectoryAsync(client, folder.FolderId)).Items.Count);
        var tombstone = Assert.Single(await recycle.ListDeletedAsync(owner.UserId));
        Assert.Equal(single.NoteId, tombstone.NoteId);
        await recycle.RestoreAsync(owner.UserId, single.NoteId, tombstone.DeletedAt);
        var stopped = await client.PutAsJsonAsync(sessionUrl, new { sessionId = second, active = false });
        var stoppedLease = (await stopped.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteRecordingLeaseDto>>())!.Data!;
        Assert.False(stoppedLease.Active);
        var reconnectReplay = await client.PutAsJsonAsync(sessionUrl,
            new { sessionId = second, active = false });
        var replayedLease = (await reconnectReplay.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteRecordingLeaseDto>>())!.Data!;
        Assert.False(replayedLease.Active);
        Assert.Null((await store.GetOrganizationAsync(owner.UserId, recording.NoteId)).RecordingDevice);
        var tooBroad = Attempt(input, await store.PreviewBulkAsync(owner.UserId, input), op);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "/bulk/execute", tooBroad)).StatusCode);
        var retryInput = input with { Items = [new("folder", folder.FolderId)] };
        var retry = Attempt(retryInput, await store.PreviewBulkAsync(owner.UserId, retryInput), op);
        var done = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", retry);
        Assert.Equal(NativeNoteBulkResultStatus.succeeded, Assert.Single(done.Items).Status);
        var replay = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", attempt);
        Assert.Equal(partial.Items.ToArray(), replay.Items.ToArray());
        var deletedFolder = Assert.Single(await store.ListDeletedFoldersAsync(owner.UserId));
        Assert.Equal(2, deletedFolder.NoteCount);
        await recycle.RestoreFolderAsync(owner.UserId, folder.FolderId, deletedFolder.DeletedAt, false);
        var restored = await store.GetOrganizationAsync(owner.UserId, recording.NoteId);
        Assert.True(restored.IsFavorite && restored.IsPinned);
        Assert.Equal(folder.FolderId, restored.FolderId);
        Assert.Equal(single.NoteId, Assert.Single((await GetDirectoryAsync(client, null)).Items).NoteId);
    }

    [Fact]
    public async Task MissingReceiptCanBeFencedAndLateDeliveryCannotModifyTheNote()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "bulk-fence");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "bulk-isolated");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var foreign = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var dest = await store.CreateFolderAsync(owner.UserId, new("目标"));
        var note = await CreateNoteAsync(store, owner.UserId);
        var request = new NativeNoteBulkPreviewRequest("move", [new("note", note.NoteId)], dest.FolderId);
        var attempt = Attempt(request, await store.PreviewBulkAsync(owner.UserId, request), Guid.NewGuid());
        var path = $"{Root}/bulk/{attempt.OperationId}/{attempt.AttemptId}";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        (await client.PostAsync(path + "/close", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(path)).StatusCode);
        var late = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", attempt);
        Assert.Equal(NativeNoteBulkReceiptStatus.closed, late.Status);
        Assert.Null((await store.GetOrganizationAsync(owner.UserId, note.NoteId)).FolderId);
        var retry = attempt with { AttemptId = Guid.NewGuid() };
        var done = await BulkPostAsync<NativeNoteBulkReceiptDto>(client, "execute", retry);
        Assert.Equal(NativeNoteBulkReceiptStatus.completed, done.Status);
        Assert.Equal(dest.FolderId, (await store.GetOrganizationAsync(owner.UserId, note.NoteId)).FolderId);
        var closedAgain = (await client.GetFromJsonAsync<ApiResponse<NativeNoteBulkReceiptDto>>(path))!.Data!;
        Assert.Equal(NativeNoteBulkReceiptStatus.closed, closedAgain.Status);
    }

    private static NativeNoteBulkExecuteRequest Attempt(NativeNoteBulkPreviewRequest input,
        NativeNoteBulkPreviewDto preview, Guid operationId) => new(operationId, Guid.NewGuid(),
            preview.PreviewToken, input.Action, input.Items, input.TargetFolderId);

    private static async Task<T> BulkPostAsync<T>(HttpClient client, string action, object request)
    {
        var response = await client.PostAsJsonAsync($"{Root}/bulk/{action}", request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }
}
