using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    public async Task<NativeNoteOrganizationDto> GetOrganizationAsync(Guid userId, Guid noteId,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireLibraryNote(ledger, noteId);
        return Organization(ledger, noteId);
    }

    public async Task<NativeNoteOrganizationDto> SetMarkersAsync(Guid userId, Guid noteId,
        SetNativeNoteMarkersRequest request, CancellationToken ct = default)
    {
        if (request.IsPinned is null && request.IsFavorite is null)
            throw Invalid("请选择要更新的置顶或收藏状态");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireLibraryNote(ledger, noteId);
        var changed = SetMarker(ledger.PinnedNotes, noteId, request.IsPinned);
        changed |= SetMarker(ledger.FavoriteNotes, noteId, request.IsFavorite);
        if (changed) await SaveLedgerAsync(userId, ledger, ct);
        return Organization(ledger, noteId);
    }

    private static bool SetMarker(HashSet<Guid> notes, Guid noteId, bool? value) => value switch
    {
        true => notes.Add(noteId),
        false => notes.Remove(noteId),
        null => false
    };

    private static NativeNoteOrganizationDto Organization(Ledger ledger, Guid noteId)
    {
        var folderId = NoteFolderId(ledger, noteId);
        return new(noteId, folderId, FolderPath(ledger, folderId),
            ledger.PinnedNotes.Contains(noteId), ledger.FavoriteNotes.Contains(noteId),
            RecordingDevice(ledger, noteId));
    }

    private static void RequireLibraryNote(Ledger ledger, Guid noteId)
    {
        RequireActive(ledger, noteId, "整理笔记");
        if (IsInDeletedFolder(ledger, noteId)) throw Conflict("笔记所在文件夹正在回收");
        if (Current(ledger, noteId) is not { } versionId ||
            !ledger.Versions.TryGetValue(Key(versionId), out var version) ||
            version.NoteId != noteId || version.Phase != "Uploaded")
            throw new DomainException(40401, "笔记不存在或尚未完整保存");
    }

    public async Task<NativeNoteDirectoryPageDto> ListFavoritesAsync(Guid userId,
        int offset, int limit, NativeNoteSort sort, string? cursor,
        Func<Guid, Guid, Guid, CancellationToken, Task<NativeNoteProcessingSummaryDto>> processing,
        CancellationToken ct = default)
        => (await ListLibraryAsync(userId, new("favorites"), offset, limit, sort, cursor,
            processing, ct)).Page;

    public async Task<NativeNoteBulkScopeDto> GetBulkScopeAsync(Guid userId,
        NativeNoteBulkScopeRequest request, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var scope = LibraryScope(ledger, request);
        return new(scope.Folders.Select(folder => folder.FolderId).ToArray(),
            scope.Notes.Select(note => note.NoteId).ToArray());
    }

    // Select-all and the paged views must use the same account, active heads and folder rules.
    private sealed record LibraryHead(Guid NoteId, Guid VersionId, Guid? FolderId);
    private sealed record LibrarySelection(StoredFolder? Folder, StoredTag? Tag,
        IReadOnlyList<NativeNoteFolderDto> Folders, IReadOnlyList<LibraryHead> Notes);

    private static LibrarySelection LibraryScope(Ledger ledger, NativeNoteBulkScopeRequest request)
    {
        StoredFolder? folder = null;
        StoredTag? tag = null;
        IReadOnlyList<NativeNoteFolderDto> folders = [];
        HashSet<Guid> descendants = [];
        var folderId = NormalizeParent(request.FolderId);
        switch (request.Scope)
        {
            case "directory":
                if (folderId is { } id)
                {
                    if (!ledger.Folders.TryGetValue(Key(id), out folder))
                        throw new DomainException(40401, "目录不存在");
                    if (request.IncludeDescendants) descendants = DescendantFolderIds(ledger, id);
                }
                folders = DirectChildFolders(ledger, folderId).Select(DescribeFolder).ToArray();
                break;
            case "tag":
                if (request.TagId is not { } tagId) throw Invalid("请选择标签");
                if (!ledger.Tags.TryGetValue(Key(tagId), out tag) || tag.DeletedAt is not null)
                    throw new DomainException(40401, "标签不存在");
                break;
            case "favorites":
                break;
            default:
                throw Invalid("请选择目录、标签、收藏或搜索范围");
        }

        var notes = new List<LibraryHead>();
        foreach (var (noteKey, versionId) in ledger.Heads)
        {
            if (!Guid.TryParseExact(noteKey, "D", out var noteId) || noteId == Guid.Empty ||
                !ledger.Versions.TryGetValue(Key(versionId), out var version) ||
                version.NoteId != noteId || version.Phase != "Uploaded" ||
                IsRecycled(ledger, noteId) || IsInDeletedFolder(ledger, noteId)) continue;
            var actual = NoteFolderId(ledger, noteId);
            var matches = request.Scope switch
            {
                "directory" => actual == folderId || actual is { } parent && descendants.Contains(parent),
                "tag" => ledger.NoteTags.TryGetValue(noteKey, out var tags) && tags.Contains(tag!.TagId),
                _ => ledger.FavoriteNotes.Contains(noteId)
            };
            if (matches) notes.Add(new(noteId, versionId, actual));
        }
        return new(folder, tag, folders, notes);
    }

    private async Task<(NativeNoteDirectoryPageDto Page, NativeNoteTagDto? Tag)> ListLibraryAsync(
        Guid userId, NativeNoteBulkScopeRequest request, int offset, int limit,
        NativeNoteSort sort, string? cursor,
        Func<Guid, Guid, Guid, CancellationToken, Task<NativeNoteProcessingSummaryDto>> processing,
        CancellationToken ct)
    {
        if (offset < 0 || offset > _options.MaxVersionsPerUser || limit is < 1 or > 50)
            throw Invalid("笔记分页范围无效，单页最多50篇且起始位置不得超过账号版本上限");
        LibrarySelection scope;
        NativeNoteTagDto? tag;
        IReadOnlyList<NativeNoteFolderPathSegmentDto> path;
        string? nextCursor;
        var page = new List<(NativeNoteListEntry Entry, NativeNoteOrganizationDto Organization,
            IReadOnlyList<NativeNoteTagSummaryDto> Tags)>();
        await using (var lease = await LockAsync(userId, ct))
        {
            var ledger = await LoadLedgerAsync(userId, ct);
            await PruneAsync(userId, ledger, ct);
            scope = LibraryScope(ledger, request);
            var changed = false;
            foreach (var head in scope.Notes)
            {
                if (ledger.Versions[Key(head.VersionId)].ContentClockResolved) continue;
                await ResolveContentClockAsync(userId, ledger, head.VersionId, ct);
                changed = true;
            }

            var order = sort == NativeNoteSort.RecentCreated
                ? NoteListPaging.RecentCreated : NoteListPaging.RecentEdited;
            var rows = scope.Notes.Select(head =>
            {
                var entry = ledger.Versions[Key(head.VersionId)];
                var key = NoteListPaging.KeyFor(order, NoteCreationKey(entry),
                    entry.ContentSavedAtMillis, head.NoteId);
                return (Value: head, Key: key with { IsPinned = ledger.PinnedNotes.Contains(head.NoteId) });
            });
            var fingerprint = NoteListPaging.Fingerprint(
                scope.Notes.Select(head => (head.NoteId, head.VersionId)), ledger.PinnedNotes);
            var window = NoteListPaging.Read(order, userId, fingerprint, rows, offset, limit, cursor);
            nextCursor = window.NextCursor;
            var conflicts = ledger.Versions.Values
                .Where(version => version.Phase == "Conflict" || version.HasConflict)
                .Select(version => version.NoteId).ToHashSet();
            foreach (var head in window.Items)
            {
                var material = await RequestAsync(userId, head.VersionId, ct);
                _ = NoteMaterialManifestValidator.Validate(material, ReadLimits);
                if (scope.Tag is null) changed |= ApplyGeneratedTags(ledger, head.NoteId, material.InputJson);
                var metadata = ReadMetadata(material.InputJson);
                var saved = ledger.Versions[Key(head.VersionId)].ContentSavedAtMillis;
                page.Add((new NativeNoteListEntry(head.NoteId, CurrentTitle(ledger, head.NoteId, metadata.Title), head.VersionId,
                    conflicts.Contains(head.NoteId), metadata.CreatedAt,
                    saved.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(saved.Value) : null,
                    metadata.Audio), Organization(ledger, head.NoteId), TagSummaries(ledger, head.NoteId)));
            }
            if (changed) await SaveLedgerAsync(userId, ledger, ct);
            path = FolderPath(ledger, scope.Folder?.FolderId);
            tag = scope.Tag is null ? null : DescribeTag(ledger, scope.Tag);
        }

        var items = new List<NativeNoteDirectoryItemDto>(page.Count);
        foreach (var (note, organization, tags) in page)
        {
            var status = await processing(userId, note.NoteId, note.VersionId, ct);
            items.Add(new(note.NoteId, note.Title, note.VersionId, note.HasConflict,
                note.CreatedAt, note.LastModifiedAt, note.Audio, status, organization.FolderId,
                organization.FolderPath, tags, organization.IsPinned, organization.IsFavorite));
        }
        var folder = scope.Folder is null ? null : DescribeFolder(scope.Folder);
        return (new(folder, path, scope.Folders, scope.Notes.Count, offset, items, nextCursor), tag);
    }
}
