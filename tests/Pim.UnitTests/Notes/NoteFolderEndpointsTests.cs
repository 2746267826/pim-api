using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Storage;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteFolderEndpointsTests : IDisposable
{
    private const string Root = "/api/v1/native-notes";
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);
    private readonly string _storage = Path.Combine(Path.GetTempPath(),
        "pim-note-folder-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public NoteFolderEndpointsTests() =>
        _factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("note-folders"))
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("NativeNotes:StorageRoot", Path.Combine(_storage, "materials"))
                .UseSetting("ManagedStorage:Root", Path.Combine(_storage, "binary"))
                .UseSetting("DataProtection:KeysPath", Path.Combine(_storage, "keys")));

    [Fact]
    public async Task ExplicitDirectoryScopesRootAndNamedParentsBeforePagingAndTotal()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-scope-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var project = await store.CreateFolderAsync(owner.UserId, new("项目"));
        var child = await store.CreateFolderAsync(owner.UserId, new("子目录", project.FolderId));
        var other = await store.CreateFolderAsync(owner.UserId, new("其他"));
        var rootNote = await CreateNoteAsync(store, owner.UserId);
        var projectNote = await CreateNoteAsync(store, owner.UserId, project.FolderId,
            inputCreatedAtMillis: 2);
        var childNote = await CreateNoteAsync(store, owner.UserId, child.FolderId,
            inputCreatedAtMillis: 3);
        var projectNote2 = await CreateNoteAsync(store, owner.UserId, project.FolderId,
            inputCreatedAtMillis: 4);
        var projectNote3 = await CreateNoteAsync(store, owner.UserId, project.FolderId,
            inputCreatedAtMillis: 5);

        var rootPage = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            Root + "/directory?offset=0&limit=1"))!.Data!;
        Assert.Null(rootPage.Folder);
        Assert.Empty(rootPage.Path);
        Assert.Equal(new[] { "其他", "项目" }, rootPage.Folders.Select(folder => folder.Name));
        Assert.DoesNotContain(rootPage.Folders, folder => folder.FolderId == child.FolderId);
        Assert.Equal(1, rootPage.Total);
        Assert.Equal(rootNote.NoteId, Assert.Single(rootPage.Items).NoteId);
        Assert.Null(rootPage.Items[0].FolderId);
        Assert.Empty(rootPage.Items[0].FolderPath);

        var parentPage = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?folderId={project.FolderId}&includeDescendants=true&offset=0&limit=1"))!.Data!;
        Assert.Equal(project.FolderId, parentPage.Folder?.FolderId);
        Assert.Equal(new[] { project.Name },
            parentPage.Path.Select(segment => segment.Name));
        Assert.Equal(child.FolderId, Assert.Single(parentPage.Folders).FolderId);
        Assert.Equal(4, parentPage.Total);
        Assert.Single(parentPage.Items);
        Assert.Contains(parentPage.Items[0].NoteId, new[] { projectNote.NoteId, projectNote2.NoteId, projectNote3.NoteId });
        Assert.Equal(project.FolderId, parentPage.Items[0].FolderId);
        Assert.Equal(new[] { "项目" }, parentPage.Items[0].FolderPath.Select(segment => segment.Name));

        var childPage = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?folderId={project.FolderId}&includeDescendants=true&offset=2&limit=1"))!.Data!;
        Assert.Equal(4, childPage.Total);
        Assert.Equal(childNote.NoteId, Assert.Single(childPage.Items).NoteId);
        Assert.Equal(new[] { "项目", "子目录" },
            childPage.Items[0].FolderPath.Select(segment => segment.Name));

        var directPage = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?folderId={project.FolderId}&includeDescendants=false&offset=0&limit=50"))!.Data!;
        Assert.Equal(3, directPage.Total);
        Assert.DoesNotContain(directPage.Items, item => item.NoteId == childNote.NoteId);
        Assert.All(directPage.Items, item => Assert.Equal(project.FolderId, item.FolderId));

        var legacyPage = (await client.GetFromJsonAsync<ApiResponse<NativeNotePageDto>>(
            Root + "?offset=0&limit=50"))!.Data!;
        Assert.Equal(5, legacyPage.Total);
        Assert.Equal(5, legacyPage.Items.Count);
        Assert.Equal(new[] { rootNote.NoteId, projectNote.NoteId, childNote.NoteId,
                projectNote2.NoteId, projectNote3.NoteId }.OrderBy(id => id),
            legacyPage.Items.Select(item => item.NoteId).OrderBy(id => id));

        var childOnly = (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?folderId={child.FolderId}&includeDescendants=false&offset=0&limit=50"))!.Data!;
        Assert.Equal(1, childOnly.Total);
        Assert.Equal(childNote.NoteId, Assert.Single(childOnly.Items).NoteId);
        Assert.Empty(childOnly.Folders);
        Assert.Equal(other.FolderId, rootPage.Folders.Single(folder => folder.FolderId == other.FolderId).FolderId);
    }

    [Fact]
    public async Task FirstCurrentAssignmentIsAtomicAndMoveIsNotUndoneByRepeatedCompleteOrContinuation()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-move-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var first = await store.CreateFolderAsync(owner.UserId, new("甲目录"));
        var second = await store.CreateFolderAsync(owner.UserId, new("乙目录"));
        var note = await CreateNoteAsync(store, owner.UserId, first.FolderId);
        var beforeMove = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);

        var moved = await store.MoveNoteToFolderAsync(owner.UserId, note.NoteId,
            new MoveNativeNoteToFolderRequest(second.FolderId));
        Assert.Equal(second.FolderId, moved.FolderId);
        Assert.Equal(new[] { "乙目录" }, moved.FolderPath.Select(segment => segment.Name));

        var afterMove = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);
        Assert.Equal(beforeMove, afterMove);
        Assert.Equal(0, (await GetDirectoryAsync(client, first.FolderId)).Total);
        Assert.Equal(1, (await GetDirectoryAsync(client, second.FolderId)).Total);

        await store.CompleteAsync(owner.UserId, note.VersionId);
        await store.MoveNoteToFolderAsync(owner.UserId, note.NoteId,
            new MoveNativeNoteToFolderRequest(second.FolderId));
        var afterRepeat = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);
        Assert.Equal(beforeMove, afterRepeat);
        Assert.Equal(second.FolderId, (await GetDirectoryAsync(client, second.FolderId)).Items[0].FolderId);

        var continuation = await CreateNoteAsync(store, owner.UserId, first.FolderId,
            noteId: note.NoteId, baseVersionId: note.VersionId);
        var afterContinuation = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);
        Assert.Equal(note.NoteId, afterContinuation.NoteId);
        Assert.Equal(continuation.VersionId, afterContinuation.VersionId);
        Assert.Equal(1, (await GetDirectoryAsync(client, second.FolderId)).Total);
        Assert.Equal(0, (await GetDirectoryAsync(client, first.FolderId)).Total);
        Assert.Equal(second.FolderId,
            (await GetDirectoryAsync(client, second.FolderId)).Items[0].FolderId);
    }

    [Fact]
    public async Task FolderRulesRejectDuplicatesIllegalMovesAndOtherAccounts()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-rules-owner");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-rules-other");
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var first = await store.CreateFolderAsync(owner.UserId, new(" AI "));
        Assert.Equal("AI", first.Name);
        var duplicate = await Assert.ThrowsAsync<DomainException>(() =>
            store.CreateFolderAsync(owner.UserId, new("ai")));
        Assert.Equal(40901, duplicate.ErrorCode);
        var child = await store.CreateFolderAsync(owner.UserId, new("ai", first.FolderId));
        Assert.Equal("ai", child.Name);

        var replay = await store.CreateFolderAsync(owner.UserId,
            new(" ai ", FolderId: child.FolderId, ParentFolderId: first.FolderId));
        Assert.Equal(child.FolderId, replay.FolderId);
        var idReuse = await Assert.ThrowsAsync<DomainException>(() =>
            store.CreateFolderAsync(owner.UserId,
                new("另一个名字", FolderId: child.FolderId, ParentFolderId: first.FolderId)));
        Assert.Equal(40901, idReuse.ErrorCode);

        var selfMove = await Assert.ThrowsAsync<DomainException>(() =>
            store.MoveFolderAsync(owner.UserId, first.FolderId,
                new MoveNativeNoteFolderRequest(first.FolderId)));
        Assert.Equal(40001, selfMove.ErrorCode);
        var descendantMove = await Assert.ThrowsAsync<DomainException>(() =>
            store.MoveFolderAsync(owner.UserId, first.FolderId,
                new MoveNativeNoteFolderRequest(child.FolderId)));
        Assert.Equal(40001, descendantMove.ErrorCode);
        var duplicateMove = await Assert.ThrowsAsync<DomainException>(() =>
            store.MoveFolderAsync(owner.UserId, child.FolderId,
                new MoveNativeNoteFolderRequest(null)));
        Assert.Equal(40901, duplicateMove.ErrorCode);
        var foldersAfterIllegalMoves = await store.ListFoldersAsync(owner.UserId);
        Assert.Null(foldersAfterIllegalMoves.Single(folder => folder.FolderId == first.FolderId)
            .ParentFolderId);
        Assert.Equal(first.FolderId, foldersAfterIllegalMoves.Single(folder => folder.FolderId == child.FolderId)
            .ParentFolderId);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Record.ExceptionAsync(() => store.CreateFolderAsync(owner.UserId,
                new("并发同名", FolderId: Guid.NewGuid())))));
        Assert.Single(attempts, failure => failure is null);
        var failed = Assert.Single(attempts, failure => failure is not null)!;
        Assert.Equal(40901, Assert.IsType<DomainException>(failed).ErrorCode);

        var note = await CreateNoteAsync(store, owner.UserId, first.FolderId);
        var invalidTarget = await Assert.ThrowsAsync<DomainException>(() =>
            store.MoveNoteToFolderAsync(owner.UserId, note.NoteId,
                new MoveNativeNoteToFolderRequest(Guid.NewGuid())));
        Assert.Equal(40401, invalidTarget.ErrorCode);
        var missingNote = await Assert.ThrowsAsync<DomainException>(() =>
            store.MoveNoteToFolderAsync(owner.UserId, Guid.NewGuid(),
                new MoveNativeNoteToFolderRequest(first.FolderId)));
        Assert.Equal(40401, missingNote.ErrorCode);
        var unchanged = await store.ListDirectoryAsync(owner.UserId, first.FolderId, false, 0, 50,
            NativeNoteSort.RecentEdited, null,
            (_, _, _, _) => Task.FromResult(EmptyProcessing()));
        Assert.Contains(unchanged.Items, item => item.NoteId == note.NoteId);

        Assert.Empty(await store.ListFoldersAsync(other.UserId));
        var otherParent = await Assert.ThrowsAsync<DomainException>(() =>
            store.CreateFolderAsync(other.UserId, new("入侵", first.FolderId)));
        Assert.Equal(40401, otherParent.ErrorCode);
        var otherMove = await Assert.ThrowsAsync<DomainException>(() =>
            store.MoveNoteToFolderAsync(other.UserId, note.NoteId,
                new MoveNativeNoteToFolderRequest(first.FolderId)));
        Assert.Equal(40401, otherMove.ErrorCode);
        var foreignBegin = NoteMaterialUploadStoreTests.Fixture.Create();
        var foreignFolder = await Assert.ThrowsAsync<DomainException>(() =>
            store.BeginAsync(other.UserId, foreignBegin.Request with { FolderId = first.FolderId }));
        Assert.Equal(40401, foreignFolder.ErrorCode);
        var cloneFixture = NoteMaterialUploadStoreTests.Fixture.Create(
            noteId: note.NoteId, baseId: note.VersionId);
        var invalidCloneFolder = await Assert.ThrowsAsync<DomainException>(() =>
            store.CloneAsync(owner.UserId, note.VersionId,
                new CloneNoteMaterialVersionRequest(note.VersionId,
                    cloneFixture.Request with { FolderId = Guid.NewGuid() })));
        Assert.Equal(40401, invalidCloneFolder.ErrorCode);
        var otherDirectory = await Assert.ThrowsAsync<DomainException>(() =>
            store.ListDirectoryAsync(other.UserId, first.FolderId, true, 0, 50,
                NativeNoteSort.RecentEdited, null,
                (_, _, _, _) => Task.FromResult(EmptyProcessing())));
        Assert.Equal(40401, otherDirectory.ErrorCode);
    }

    [Fact]
    public async Task SubtreeMovePreservesFolderIdsNoteIdsVersionsAndBundleContent()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-subtree-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var root = await store.CreateFolderAsync(owner.UserId, new("根级"));
        var child = await store.CreateFolderAsync(owner.UserId, new("子级", root.FolderId));
        var target = await store.CreateFolderAsync(owner.UserId, new("目标"));
        var note = await CreateNoteAsync(store, owner.UserId, child.FolderId);
        var before = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);

        var moved = await store.MoveFolderAsync(owner.UserId, root.FolderId,
            new MoveNativeNoteFolderRequest(target.FolderId));
        Assert.Equal(target.FolderId, moved.ParentFolderId);
        Assert.Equal(root.FolderId, moved.FolderId);
        var folders = await store.ListFoldersAsync(owner.UserId);
        Assert.Equal(root.FolderId, folders.Single(folder => folder.FolderId == root.FolderId).FolderId);
        Assert.Equal(root.FolderId, folders.Single(folder => folder.FolderId == child.FolderId).ParentFolderId);

        var after = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);
        Assert.Equal(before, after);
        var targetPage = await GetDirectoryAsync(client, target.FolderId);
        Assert.Equal(1, targetPage.Total);
        var item = Assert.Single(targetPage.Items);
        Assert.Equal(note.NoteId, item.NoteId);
        Assert.Equal(child.FolderId, item.FolderId);
        Assert.Equal(new[] { "目标", "根级", "子级" },
            item.FolderPath.Select(segment => segment.Name));
        Assert.Equal(root.FolderId, Assert.Single(targetPage.Folders).FolderId);

        var targetOnly = await GetDirectoryAsync(client, target.FolderId, includeDescendants: false);
        Assert.Equal(0, targetOnly.Total);
        Assert.Empty(targetOnly.Items);
        Assert.Equal(root.FolderId, Assert.Single(targetOnly.Folders).FolderId);
        var rootPage = await GetDirectoryAsync(client, root.FolderId);
        Assert.Equal(1, rootPage.Total);
        Assert.Equal(note.NoteId, Assert.Single(rootPage.Items).NoteId);
    }

    [Fact]
    public async Task SecondSessionAndFolderHttpEntryReadBackTheSameNoteIdentity()
    {
        const string username = "folder-second-session";
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, username);
        using var firstClient = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var folder = await store.CreateFolderAsync(owner.UserId, new("第二会话"));
        var empty = await GetDirectoryAsync(firstClient, folder.FolderId);
        Assert.Equal(0, empty.Total);
        Assert.Empty(empty.Items);
        var note = await CreateNoteAsync(store, owner.UserId, folder.FolderId);
        var firstRead = await ReadSnapshotAsync(store, owner.UserId, note.NoteId);

        var login = await AuthRegistrationTestHost.LoginOkAsync(_factory, username);
        using var secondClient = AuthRegistrationTestHost.Authed(_factory, login.AccessToken);
        var page = (await secondClient.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?folderId={folder.FolderId}&includeDescendants=false&offset=0&limit=50"))!.Data!;
        var item = Assert.Single(page.Items);
        Assert.Equal(note.NoteId, item.NoteId);
        Assert.Equal(note.VersionId, item.CurrentVersionId);
        Assert.Equal(folder.FolderId, item.FolderId);
        Assert.Equal(new[] { "第二会话" }, item.FolderPath.Select(segment => segment.Name));

        var current = (await secondClient.GetFromJsonAsync<ApiResponse<NoteMaterialVersionDto>>(
            $"{Root}/{note.NoteId}/current"))!.Data!;
        Assert.Equal(firstRead.VersionId, current.Upload.VersionId);
        Assert.Equal(firstRead.InputJson, current.InputJson);
        Assert.Equal(firstRead.ManifestJson, current.ManifestJson);
        var sourceBytes = await firstClient.GetByteArrayAsync(
            $"{Root}/versions/{note.VersionId}/files/0");
        var secondBytes = await secondClient.GetByteArrayAsync(
            $"{Root}/versions/{note.VersionId}/files/0");
        Assert.Equal(sourceBytes, secondBytes);
    }

    [Fact]
    public async Task HttpFolderEntryCreatesRenamesMovesAndAssignsNotesWithoutLosingIdentity()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-http-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var note = await CreateNoteAsync(store, owner.UserId);
        var folderId = Guid.NewGuid();
        var created = (await (await client.PostAsJsonAsync(Root + "/folders",
            new CreateNativeNoteFolderRequest(" 资料 ", FolderId: folderId))).Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderDto>>())!.Data!;
        Assert.Equal(folderId, created.FolderId);
        Assert.Equal("资料", created.Name);
        var replay = (await (await client.PostAsJsonAsync(Root + "/folders",
            new CreateNativeNoteFolderRequest("资料", FolderId: folderId))).Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderDto>>())!.Data!;
        Assert.Equal(created, replay);

        var childId = Guid.NewGuid();
        var renamed = (await (await client.PatchAsJsonAsync($"{Root}/folders/{folderId}",
            new RenameNativeNoteFolderRequest("项目资料"))).Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderDto>>())!.Data!;
        Assert.Equal("项目资料", renamed.Name);
        var child = (await (await client.PostAsJsonAsync(Root + "/folders",
            new CreateNativeNoteFolderRequest("子资料", folderId, childId))).Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderDto>>())!.Data!;
        Assert.Equal(folderId, child.ParentFolderId);

        var assigned = (await (await client.PutAsJsonAsync($"{Root}/{note.NoteId}/folder",
            new MoveNativeNoteToFolderRequest(child.FolderId))).Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderAssignmentDto>>())!.Data!;
        Assert.Equal(note.NoteId, assigned.NoteId);
        Assert.Equal(child.FolderId, assigned.FolderId);
        Assert.Equal(new[] { "项目资料", "子资料" },
            assigned.FolderPath.Select(segment => segment.Name));

        var moved = (await (await client.PostAsJsonAsync($"{Root}/folders/{folderId}/move",
            new MoveNativeNoteFolderRequest(null))).Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderDto>>())!.Data!;
        Assert.Null(moved.ParentFolderId);
        var page = await GetDirectoryAsync(client, folderId);
        Assert.Equal(note.NoteId, Assert.Single(page.Items).NoteId);
        Assert.Equal(note.VersionId, page.Items[0].CurrentVersionId);
    }

    [Fact]
    public async Task LegacyUploadBytesRemainResumableAndExplicitFolderRetryDoesNotReassign()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-legacy-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var first = await store.CreateFolderAsync(owner.UserId, new("原目录"));
        var second = await store.CreateFolderAsync(owner.UserId, new("移动后"));

        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        await store.BeginAsync(owner.UserId, fixture.Request);
        var accountFolder = Path.Combine(_storage, "materials", owner.UserId.ToString("D"));
        var requestPath = Path.Combine(accountFolder, fixture.Request.VersionId.ToString("D"),
            "request.json");
        var requestJson = await File.ReadAllTextAsync(requestPath);
        var legacyRequestJson = JsonSerializer.Serialize(new
        {
            versionId = fixture.Request.VersionId,
            noteId = fixture.Request.NoteId,
            baseVersionId = fixture.Request.BaseVersionId,
            inputJson = fixture.Request.InputJson,
            manifestJson = fixture.Request.ManifestJson,
            storageConsent = fixture.Request.StorageConsent,
        }, RequestJson);
        Assert.Equal(legacyRequestJson, requestJson);
        Assert.DoesNotContain("folderId", requestJson, StringComparison.OrdinalIgnoreCase);
        var legacyFingerprint = Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(legacyRequestJson))).ToLowerInvariant();
        using (var ledger = JsonDocument.Parse(await File.ReadAllTextAsync(
                   Path.Combine(accountFolder, "ledger.json"))))
        {
            Assert.Equal(legacyFingerprint, ledger.RootElement.GetProperty("versions")
                .GetProperty(fixture.Request.VersionId.ToString("D"))
                .GetProperty("fingerprint").GetString());
        }

        var reopened = ReopenStore();
        var resumed = await reopened.BeginAsync(owner.UserId, fixture.Request);
        Assert.Equal("Uploading", resumed.Phase);
        await UploadAllAsync(reopened, owner.UserId, fixture.Request, fixture.Content);
        Assert.True((await reopened.CompleteAsync(owner.UserId, fixture.Request.VersionId)).IsCurrent);
        Assert.Equal(1, (await GetDirectoryAsync(client, null)).Total);

        var note = await CreateNoteAsync(store, owner.UserId, first.FolderId);
        await store.MoveNoteToFolderAsync(owner.UserId, note.NoteId,
            new MoveNativeNoteToFolderRequest(second.FolderId));
        var retried = ReopenStore();
        await retried.BeginAsync(owner.UserId, note with { FolderId = first.FolderId });
        var changedBinding = await Assert.ThrowsAsync<DomainException>(() =>
            retried.BeginAsync(owner.UserId, note with { FolderId = second.FolderId }));
        Assert.Equal(40901, changedBinding.ErrorCode);
        await retried.CompleteAsync(owner.UserId, note.VersionId);
        Assert.Equal(0, (await GetDirectoryAsync(client, first.FolderId)).Total);
        Assert.Equal(1, (await GetDirectoryAsync(client, second.FolderId)).Total);
        Assert.Equal(second.FolderId,
            (await GetDirectoryAsync(client, second.FolderId)).Items[0].FolderId);
    }

    [Fact]
    public async Task PromoteFirstCurrentAssignsRequestedFolderAndExistingMoveWins()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-promote-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var requested = await store.CreateFolderAsync(owner.UserId, new("首次归属"));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(baseId: Guid.NewGuid());
        var request = fixture.Request with { FolderId = requested.FolderId };
        await store.BeginAsync(owner.UserId, request);
        await UploadAllAsync(store, owner.UserId, request, fixture.Content);
        Assert.Equal("Conflict", (await store.CompleteAsync(owner.UserId, request.VersionId)).Phase);
        Assert.Equal(0, (await GetDirectoryAsync(client, requested.FolderId)).Total);

        Assert.True((await store.PromoteAsync(owner.UserId, request.VersionId, null)).IsCurrent);
        var promoted = await GetDirectoryAsync(client, requested.FolderId);
        Assert.Equal(1, promoted.Total);
        Assert.Equal(request.NoteId, Assert.Single(promoted.Items).NoteId);
        Assert.Equal(requested.FolderId, promoted.Items[0].FolderId);

        var target = await store.CreateFolderAsync(owner.UserId, new("后续移动"));
        await store.MoveNoteToFolderAsync(owner.UserId, request.NoteId,
            new MoveNativeNoteToFolderRequest(target.FolderId));
        await store.PromoteAsync(owner.UserId, request.VersionId, request.VersionId);
        Assert.Equal(target.FolderId,
            (await GetDirectoryAsync(client, target.FolderId)).Items[0].FolderId);
        Assert.Equal(0, (await GetDirectoryAsync(client, requested.FolderId)).Total);
    }

    [Fact]
    public async Task DirectoryReadDoesNotTouchUnrelatedFolderPackagesBeforeScopeFiltering()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "folder-scope-metadata-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var readable = await store.CreateFolderAsync(owner.UserId, new("可读"));
        var broken = await store.CreateFolderAsync(owner.UserId, new("损坏", readable.FolderId));
        var directNote = await CreateNoteAsync(store, owner.UserId, readable.FolderId);
        var brokenNote = await CreateNoteAsync(store, owner.UserId, broken.FolderId);
        var brokenRequest = Path.Combine(_storage, "materials", owner.UserId.ToString("D"),
            brokenNote.VersionId.ToString("D"), "request.json");
        await File.WriteAllTextAsync(brokenRequest, "{");

        var root = await GetDirectoryAsync(client, null);
        Assert.Empty(root.Items);
        var direct = await GetDirectoryAsync(client, readable.FolderId, includeDescendants: false);
        Assert.Equal(directNote.NoteId, Assert.Single(direct.Items).NoteId);
        await Assert.ThrowsAnyAsync<Exception>(() => GetDirectoryAsync(client, broken.FolderId));
        await Assert.ThrowsAnyAsync<Exception>(() => GetDirectoryAsync(client, readable.FolderId));
    }

    [Fact]
    public async Task RecycledNotesAreExcludedBeforeDirectoryTotalsPagingAndProcessing()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "folder-recycled-scope-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var project = await store.CreateFolderAsync(owner.UserId, new("回收父级"));
        var child = await store.CreateFolderAsync(owner.UserId, new("回收子级", project.FolderId));
        var target = await store.CreateFolderAsync(owner.UserId, new("回收目标"));

        // Recycled notes carry the newest metadata so the old candidate order put them
        // on the first page and made the whole read fail with 409/40901.
        var rootActive = await CreateNoteAsync(store, owner.UserId, inputCreatedAtMillis: 10);
        var rootRecycled = await CreateNoteAsync(store, owner.UserId, inputCreatedAtMillis: 50);
        var projectActive = await CreateNoteAsync(store, owner.UserId, project.FolderId,
            inputCreatedAtMillis: 20);
        var projectActive2 = await CreateNoteAsync(store, owner.UserId, project.FolderId,
            inputCreatedAtMillis: 30);
        var childActive = await CreateNoteAsync(store, owner.UserId, child.FolderId,
            inputCreatedAtMillis: 40);
        var childRecycled = await CreateNoteAsync(store, owner.UserId, child.FolderId,
            inputCreatedAtMillis: 60);
        await store.RecycleAsync(owner.UserId, rootRecycled.NoteId, null);
        await store.RecycleAsync(owner.UserId, childRecycled.NoteId, null);

        async Task<NativeNoteDirectoryPageDto> ReadPageAsync(Guid? folderId,
            bool includeDescendants, int offset, int limit)
        {
            var query = $"includeDescendants={includeDescendants.ToString().ToLowerInvariant()}" +
                $"&offset={offset}&limit={limit}" +
                (folderId is { } id ? $"&folderId={id}" : string.Empty);
            var response = await client.GetAsync($"{Root}/directory?{query}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content
                .ReadFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>();
            Assert.Equal(0, body!.Code);
            return body.Data!;
        }

        var root = await ReadPageAsync(null, false, 0, 50);
        Assert.Equal(1, root.Total);
        Assert.Equal(rootActive.NoteId, Assert.Single(root.Items).NoteId);
        Assert.DoesNotContain(root.Items, item => item.NoteId == rootRecycled.NoteId);
        Assert.Contains(root.Folders, folder => folder.FolderId == project.FolderId);
        Assert.DoesNotContain(root.Folders, folder => folder.FolderId == child.FolderId);

        var parent = await ReadPageAsync(project.FolderId, true, 0, 50);
        Assert.Equal(3, parent.Total);
        Assert.Equal(new[] { childActive.NoteId, projectActive2.NoteId, projectActive.NoteId },
            parent.Items.Select(item => item.NoteId));
        Assert.DoesNotContain(parent.Items, item => item.NoteId == childRecycled.NoteId);
        Assert.Equal(child.FolderId, Assert.Single(parent.Folders).FolderId);

        var parentDirect = await ReadPageAsync(project.FolderId, false, 0, 50);
        Assert.Equal(2, parentDirect.Total);
        Assert.Equal(new[] { projectActive2.NoteId, projectActive.NoteId },
            parentDirect.Items.Select(item => item.NoteId));
        Assert.DoesNotContain(parentDirect.Items, item => item.NoteId == childRecycled.NoteId);

        var childOnly = await ReadPageAsync(child.FolderId, false, 0, 50);
        Assert.Equal(1, childOnly.Total);
        Assert.Equal(childActive.NoteId, Assert.Single(childOnly.Items).NoteId);
        Assert.DoesNotContain(childOnly.Items, item => item.NoteId == childRecycled.NoteId);

        // limit=1 first, middle and boundary pages must not expose 40901 or shift offsets.
        var paged = new List<Guid>();
        for (var offset = 0; offset < 4; offset++)
        {
            var page = await ReadPageAsync(project.FolderId, true, offset, 1);
            Assert.Equal(3, page.Total);
            if (offset < 3) paged.Add(Assert.Single(page.Items).NoteId);
            else Assert.Empty(page.Items);
        }
        Assert.Equal(new[] { childActive.NoteId, projectActive2.NoteId, projectActive.NoteId },
            paged);

        var rootFirst = await ReadPageAsync(null, false, 0, 1);
        Assert.Equal(1, rootFirst.Total);
        Assert.Equal(rootActive.NoteId, Assert.Single(rootFirst.Items).NoteId);
        var rootBoundary = await ReadPageAsync(null, false, 1, 1);
        Assert.Equal(1, rootBoundary.Total);
        Assert.Empty(rootBoundary.Items);

        var processed = new List<Guid>();
        var processedPage = await store.ListDirectoryAsync(owner.UserId, project.FolderId, true,
            0, 50, NativeNoteSort.RecentEdited, null, (_, noteId, _, _) =>
            {
                processed.Add(noteId);
                return Task.FromResult(EmptyProcessing());
            });
        Assert.Equal(3, processedPage.Total);
        Assert.Equal(new[] { childActive.NoteId, projectActive2.NoteId, projectActive.NoteId },
            processed);
        Assert.DoesNotContain(childRecycled.NoteId, processed);

        var rootProcessed = new List<Guid>();
        var rootProcessedPage = await store.ListDirectoryAsync(owner.UserId, null, false, 0, 50,
            NativeNoteSort.RecentEdited, null,
            (_, noteId, _, _) =>
            {
                rootProcessed.Add(noteId);
                return Task.FromResult(EmptyProcessing());
            });
        Assert.Equal(1, rootProcessedPage.Total);
        Assert.Equal(new[] { rootActive.NoteId }, rootProcessed);

        var rootMove = await client.PutAsJsonAsync($"{Root}/{rootRecycled.NoteId}/folder",
            new MoveNativeNoteToFolderRequest(project.FolderId));
        Assert.Equal(HttpStatusCode.Conflict, rootMove.StatusCode);
        var rootMoveBody = await rootMove.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.Equal(40901, rootMoveBody!.Code);

        var childMove = await client.PutAsJsonAsync($"{Root}/{childRecycled.NoteId}/folder",
            new MoveNativeNoteToFolderRequest(null));
        Assert.Equal(HttpStatusCode.Conflict, childMove.StatusCode);
        var childMoveBody = await childMove.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.Equal(40901, childMoveBody!.Code);

        Assert.Equal(1, (await ReadPageAsync(null, false, 0, 50)).Total);
        Assert.Equal(2, (await ReadPageAsync(project.FolderId, false, 0, 50)).Total);
        Assert.Equal(1, (await ReadPageAsync(child.FolderId, false, 0, 50)).Total);
        Assert.Equal(0, (await ReadPageAsync(target.FolderId, true, 0, 50)).Total);

        await store.RestoreAsync(owner.UserId, rootRecycled.NoteId, null);
        await store.RestoreAsync(owner.UserId, childRecycled.NoteId, null);

        var restoredRoot = await ReadPageAsync(null, false, 0, 50);
        Assert.Equal(2, restoredRoot.Total);
        var rootBack = Assert.Single(restoredRoot.Items,
            item => item.NoteId == rootRecycled.NoteId);
        Assert.Null(rootBack.FolderId);
        Assert.DoesNotContain(restoredRoot.Items, item => item.NoteId == childRecycled.NoteId);

        var restoredChild = await ReadPageAsync(child.FolderId, false, 0, 50);
        Assert.Equal(2, restoredChild.Total);
        var childBack = Assert.Single(restoredChild.Items,
            item => item.NoteId == childRecycled.NoteId);
        Assert.Equal(child.FolderId, childBack.FolderId);
        Assert.DoesNotContain(restoredChild.Items, item => item.NoteId == rootRecycled.NoteId);
        Assert.Equal(0, (await ReadPageAsync(target.FolderId, true, 0, 50)).Total);

        var activeMove = await client.PutAsJsonAsync($"{Root}/{projectActive.NoteId}/folder",
            new MoveNativeNoteToFolderRequest(target.FolderId));
        Assert.Equal(HttpStatusCode.OK, activeMove.StatusCode);
        var activeMoveBody = await activeMove.Content
            .ReadFromJsonAsync<ApiResponse<NativeNoteFolderAssignmentDto>>();
        Assert.Equal(target.FolderId, activeMoveBody!.Data!.FolderId);
        Assert.Equal(1, (await ReadPageAsync(target.FolderId, false, 0, 50)).Total);
        var projectAfterMove = await ReadPageAsync(project.FolderId, false, 0, 50);
        Assert.Equal(1, projectAfterMove.Total);
        Assert.Equal(projectActive2.NoteId, Assert.Single(projectAfterMove.Items).NoteId);
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_storage)) Directory.Delete(_storage, recursive: true);
    }

    private static async Task<NativeNoteDirectoryPageDto> GetDirectoryAsync(HttpClient client,
        Guid? folderId,
        bool includeDescendants = true)
    {
        var query = folderId is null ? string.Empty : $"&folderId={folderId}";
        var descendants = includeDescendants ? "true" : "false";
        return (await client.GetFromJsonAsync<ApiResponse<NativeNoteDirectoryPageDto>>(
            $"{Root}/directory?includeDescendants={descendants}" +
            $"{query}&offset=0&limit=50"))!.Data!;
    }

    private static NativeNoteProcessingSummaryDto EmptyProcessing() =>
        new("Uploaded", DateTimeOffset.UnixEpoch, NoteProcessingState.PendingProcessing,
            NoteProcessingChainState.PendingStart, NoteProcessingChainState.PendingStart,
            null, null);

    private NoteMaterialUploadStore ReopenStore() => new(
        _factory.Services.GetRequiredService<IOptions<NoteMaterialUploadOptions>>(),
        binaries: _factory.Services.GetRequiredService<ManagedBinaryStore>());

    private static async Task<BeginNoteMaterialUploadRequest> CreateNoteAsync(
        NoteMaterialUploadStore store,
        Guid userId,
        Guid? folderId = null,
        Guid? noteId = null,
        Guid? baseVersionId = null,
        long inputCreatedAtMillis = 1)
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(noteId: noteId, baseId: baseVersionId,
            noteCreatedAtMillis: inputCreatedAtMillis,
            inputCreatedAtMillis: inputCreatedAtMillis);
        var request = fixture.Request with { FolderId = folderId };
        await store.BeginAsync(userId, request);
        await UploadAllAsync(store, userId, request, fixture.Content);
        await store.CompleteAsync(userId, request.VersionId);
        return request;
    }

    private static async Task UploadAllAsync(NoteMaterialUploadStore store, Guid userId,
        BeginNoteMaterialUploadRequest request, IReadOnlyList<byte[]> content)
    {
        for (var fileIndex = 0; fileIndex < content.Count; fileIndex++)
        {
            var bytes = content[fileIndex];
            for (var partIndex = 0;
                 partIndex < (bytes.Length + NoteMaterialUploadOptions.PartSizeBytes - 1) /
                 NoteMaterialUploadOptions.PartSizeBytes;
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
    }

    private sealed record NoteSnapshot(Guid NoteId, Guid VersionId, string InputJson,
        string ManifestJson, string FirstFileSha256);

    private static async Task<NoteSnapshot> ReadSnapshotAsync(NoteMaterialUploadStore store,
        Guid userId, Guid noteId)
    {
        var current = await store.GetCurrentAsync(userId, noteId);
        using var output = new MemoryStream();
        await store.ReadFileAsync(userId, current.Upload.VersionId, 0, output);
        return new NoteSnapshot(noteId, current.Upload.VersionId, current.InputJson,
            current.ManifestJson, Convert.ToHexString(SHA256.HashData(output.ToArray())));
    }
}
