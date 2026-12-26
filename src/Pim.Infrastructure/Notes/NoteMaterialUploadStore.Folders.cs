using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    private const int MaxFolderNameLength = 200;

    public async Task<IReadOnlyList<NativeNoteFolderDto>> ListFoldersAsync(Guid userId,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        return ledger.Folders.Values
            .Select(DescribeFolder)
            .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(folder => folder.FolderId)
            .ToArray();
    }

    public async Task<NativeNoteFolderDto> CreateFolderAsync(Guid userId,
        CreateNativeNoteFolderRequest request, CancellationToken ct = default)
    {
        var name = NormalizeFolderName(request.Name);
        var parentFolderId = NormalizeParent(request.ParentFolderId);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireParent(ledger, parentFolderId);

        if (request.FolderId is { } requestedId && requestedId != Guid.Empty)
        {
            if (ledger.Folders.TryGetValue(Key(requestedId), out var existing))
            {
                if (NormalizeParent(existing.ParentFolderId) == parentFolderId &&
                    string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
                    return DescribeFolder(existing);
                throw Conflict("同一目录标识已经用于其他目录");
            }
            if (FolderIdIsRecycled(ledger, requestedId))
                throw Conflict("该目录标识仍保留在回收站中，不能用于新目录");
            if (ledger.PurgedFolderIds.Contains(requestedId))
                throw Conflict("该目录标识已彻底删除，不能重新用于其他目录");
            if (FolderNameTaken(ledger, parentFolderId, name))
                throw Conflict("同一层已有同名目录");
            var now = _clock.GetUtcNow();
            var replaySafe = new StoredFolder(requestedId, parentFolderId, name, now, now);
            ledger.Folders.Add(Key(replaySafe.FolderId), replaySafe);
            await SaveLedgerAsync(userId, ledger, ct);
            return DescribeFolder(replaySafe);
        }

        if (FolderNameTaken(ledger, parentFolderId, name))
            throw Conflict("同一层已有同名目录");
        var folderId = Guid.NewGuid();
        while (ledger.Folders.ContainsKey(Key(folderId))) folderId = Guid.NewGuid();
        var createdAt = _clock.GetUtcNow();
        var folder = new StoredFolder(folderId, parentFolderId, name, createdAt, createdAt);
        ledger.Folders.Add(Key(folder.FolderId), folder);
        await SaveLedgerAsync(userId, ledger, ct);
        return DescribeFolder(folder);
    }

    public async Task<NativeNoteFolderDto> RenameFolderAsync(Guid userId, Guid folderId,
        RenameNativeNoteFolderRequest request, CancellationToken ct = default,
        DateTimeOffset? expectedUpdatedAt = null)
    {
        var name = NormalizeFolderName(request.Name);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (!ledger.Folders.TryGetValue(Key(folderId), out var folder))
            throw new DomainException(40401, "目录不存在");
        if (expectedUpdatedAt is { } expected && folder.UpdatedAt != expected)
            throw Conflict("目录已变化，请刷新目录后重试");
        if (string.Equals(folder.Name, name, StringComparison.Ordinal))
            return DescribeFolder(folder);
        var parentFolderId = NormalizeParent(folder.ParentFolderId);
        if (FolderNameTaken(ledger, parentFolderId, name, folderId))
            throw Conflict("同一层已有同名目录");
        var renamed = folder with { Name = name, UpdatedAt = NextFolderUpdateAt(folder.UpdatedAt) };
        ledger.Folders[Key(folderId)] = renamed;
        await SaveLedgerAsync(userId, ledger, ct);
        return DescribeFolder(renamed);
    }

    public async Task<NativeNoteFolderDto> MoveFolderAsync(Guid userId, Guid folderId,
        MoveNativeNoteFolderRequest request, CancellationToken ct = default,
        DateTimeOffset? expectedUpdatedAt = null)
    {
        var parentFolderId = NormalizeParent(request.ParentFolderId);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (!ledger.Folders.TryGetValue(Key(folderId), out var folder))
            throw new DomainException(40401, "目录不存在");
        if (expectedUpdatedAt is { } expected && folder.UpdatedAt != expected)
            throw Conflict("目录已变化，请刷新目录后重试");
        if (parentFolderId == folderId)
            throw Invalid("不能把目录移动到自身");
        RequireParent(ledger, parentFolderId);
        RejectDescendantTarget(ledger, folderId, parentFolderId);
        if (NormalizeParent(folder.ParentFolderId) == parentFolderId)
            return DescribeFolder(folder);
        if (FolderNameTaken(ledger, parentFolderId, folder.Name, folderId))
            throw Conflict("目标层已有同名目录");
        var moved = folder with
        {
            ParentFolderId = parentFolderId,
            UpdatedAt = NextFolderUpdateAt(folder.UpdatedAt)
        };
        ledger.Folders[Key(folderId)] = moved;
        await SaveLedgerAsync(userId, ledger, ct);
        return DescribeFolder(moved);
    }

    public async Task<NativeNoteFolderAssignmentDto> MoveNoteToFolderAsync(Guid userId,
        Guid noteId, MoveNativeNoteToFolderRequest request, CancellationToken ct = default,
        Guid? expectedRevision = null)
    {
        var folderId = NormalizeParent(request.FolderId);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "移动笔记");
        if (expectedRevision is { } expected && RevisionOf(ledger, noteId) != expected)
            throw Conflict("笔记目录归属已变化，请刷新笔记后重试");
        if (IsInDeletedFolder(ledger, noteId))
            throw Conflict("笔记所在文件夹正在回收，请刷新后重试");
        var currentVersionId = Current(ledger, noteId);
        if (currentVersionId is null ||
            !ledger.Versions.TryGetValue(Key(currentVersionId.Value), out var currentVersion) ||
            currentVersion.Phase != "Uploaded")
            throw new DomainException(40401, "笔记不存在或尚未完整保存");
        RequireParent(ledger, folderId);
        var currentFolderId = NoteFolderId(ledger, noteId);
        if (currentFolderId != folderId)
        {
            ledger.NoteFolders[Key(noteId)] = folderId ?? Guid.Empty;
            await SaveLedgerAsync(userId, ledger, ct);
        }
        return new NativeNoteFolderAssignmentDto(noteId, NoteFolderId(ledger, noteId),
            FolderPath(ledger, NoteFolderId(ledger, noteId)));
    }

    public async Task<NativeNoteDirectoryPageDto> ListDirectoryAsync(Guid userId,
        Guid? folderId,
        bool includeDescendants,
        int offset,
        int limit,
        NativeNoteSort sort,
        string? cursor,
        Func<Guid, Guid, Guid, CancellationToken, Task<NativeNoteProcessingSummaryDto>> processing,
        CancellationToken ct = default)
    {
        if (offset < 0 || offset > _options.MaxVersionsPerUser || limit is < 1 or > 50)
            throw Invalid("笔记分页范围无效，单页最多50篇且起始位置不得超过账号版本上限");
        NativeNoteFolderDto? currentFolder = null;
        IReadOnlyList<NativeNoteFolderPathSegmentDto> path = [];
        IReadOnlyList<NativeNoteFolderDto> folders = [];
        var page = new List<(Guid NoteId, string Title, Guid VersionId, bool HasConflict,
            DateTimeOffset CreatedAt, DateTimeOffset? LastModifiedAt,
            NativeNoteRecordingSummaryDto Audio, Guid? FolderId,
            IReadOnlyList<NativeNoteFolderPathSegmentDto> FolderPath,
            IReadOnlyList<NativeNoteTagSummaryDto> Tags)>();
        var total = 0;
        string? nextCursor = null;
        await using (var lease = await LockAsync(userId, ct))
        {
            var ledger = await LoadLedgerAsync(userId, ct);
            await PruneAsync(userId, ledger, ct);
            var currentFolderId = NormalizeParent(folderId);
            StoredFolder? storedFolder = null;
            if (currentFolderId is { } id)
            {
                if (!ledger.Folders.TryGetValue(Key(id), out storedFolder))
                    throw new DomainException(40401, "目录不存在");
            }
            HashSet<Guid> scope;
            if (currentFolderId is { } scopedFolderId)
                scope = includeDescendants
                    ? DescendantFolderIds(ledger, scopedFolderId)
                    : new HashSet<Guid> { scopedFolderId };
            else
                scope = new HashSet<Guid>();

            var conflicts = ledger.Versions.Values
                .Where(item => item.Phase == "Conflict" || item.HasConflict)
                .Select(item => item.NoteId)
                .ToHashSet();
            var candidates = ledger.Heads
                .Select(head =>
                    (Head: head, Parsed: Guid.TryParseExact(head.Key, "D", out var noteId) ? noteId : Guid.Empty))
                .Where(item => item.Parsed != Guid.Empty &&
                    ledger.Versions.TryGetValue(Key(item.Head.Value), out var version) &&
                    version.NoteId == item.Parsed && version.Phase == "Uploaded" &&
                    !IsRecycled(ledger, item.Parsed) &&
                    !IsInDeletedFolder(ledger, item.Parsed))
                .Select(item => (NoteId: item.Parsed, VersionId: item.Head.Value,
                    Entry: ledger.Versions[Key(item.Head.Value)], HasConflict: conflicts.Contains(item.Parsed),
                    FolderId: NoteFolderId(ledger, item.Parsed)))
                .Where(item => currentFolderId is null
                    ? item.FolderId is null
                    : item.FolderId is { } actual && scope.Contains(actual))
                .ToArray();
            var ledgerChanged = false;
            foreach (var item in candidates)
            {
                if (item.Entry.ContentClockResolved) continue;
                await ResolveContentClockAsync(userId, ledger, item.VersionId, ct);
                ledgerChanged = true;
            }
            if (ledgerChanged) await SaveLedgerAsync(userId, ledger, ct);

            var order = sort == NativeNoteSort.RecentCreated
                ? NoteListPaging.RecentCreated
                : NoteListPaging.RecentEdited;
            var rows = candidates
                .Select(item =>
                {
                    var entry = ledger.Versions[Key(item.VersionId)];
                    return (Value: (item.NoteId, item.VersionId, Entry: entry,
                            item.HasConflict, item.FolderId),
                        Key: NoteListPaging.KeyFor(order, NoteCreationKey(entry),
                            entry.ContentSavedAtMillis, item.NoteId));
                })
                .ToArray();
            // 续读游标绑定当前目录范围内的可见集合（笔记身份 + 当前版本），
            // 页间增删、目录移动或当前版本变化都要求从第一页重开。
            var fingerprint = NoteListPaging.Fingerprint(
                candidates.Select(item => (item.NoteId, item.VersionId)));
            var window = NoteListPaging.Read(order, userId, fingerprint, rows, offset, limit, cursor);
            total = window.Total;
            nextCursor = window.NextCursor;
            var tagsChanged = false;
            foreach (var item in window.Items)
            {
                var request = await RequestAsync(userId, item.VersionId, ct);
                _ = NoteMaterialManifestValidator.Validate(request, ReadLimits);
                tagsChanged |= ApplyGeneratedTags(ledger, item.NoteId, request.InputJson);
                var value = ReadMetadata(request.InputJson);
                page.Add((item.NoteId, value.Title, item.VersionId, item.HasConflict,
                    value.CreatedAt,
                    item.Entry.ContentSavedAtMillis is { } millis
                        ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                        : null,
                    value.Audio, item.FolderId,
                    FolderPath(ledger, item.FolderId), TagSummaries(ledger, item.NoteId)));
            }
            if (tagsChanged) await SaveLedgerAsync(userId, ledger, ct);
            currentFolder = storedFolder is null ? null : DescribeFolder(storedFolder);
            path = FolderPath(ledger, currentFolderId);
            folders = DirectChildFolders(ledger, currentFolderId).Select(DescribeFolder).ToArray();
        }

        var items = new List<NativeNoteDirectoryItemDto>(page.Count);
        foreach (var item in page)
        {
            var status = await processing(userId, item.NoteId, item.VersionId, ct);
            items.Add(new NativeNoteDirectoryItemDto(item.NoteId, item.Title, item.VersionId,
                item.HasConflict, item.CreatedAt, item.LastModifiedAt, item.Audio, status,
                item.FolderId, item.FolderPath, item.Tags));
        }
        return new NativeNoteDirectoryPageDto(currentFolder, path, folders, total, offset, items,
            nextCursor);
    }

    private void AssignInitialNoteFolder(Ledger ledger, Guid noteId, Guid? requestedFolderId)
    {
        var noteKey = Key(noteId);
        if (ledger.NoteFolders.ContainsKey(noteKey)) return;
        var folderId = requestedFolderId is { } requested && requested != Guid.Empty
            ? requested
            : Guid.Empty;
        if (folderId != Guid.Empty && !ledger.Folders.ContainsKey(Key(folderId)))
            throw Conflict("新笔记的目标目录已删除或正在回收，请重新选择目录后上传");
        ledger.NoteFolders[noteKey] = folderId;
    }

    private static bool HasNoteFolder(Ledger ledger, Guid noteId) =>
        ledger.NoteFolders.ContainsKey(Key(noteId));

    private static NativeNoteFolderDto DescribeFolder(StoredFolder folder) =>
        new(folder.FolderId, NormalizeParent(folder.ParentFolderId), folder.Name,
            folder.CreatedAt, folder.UpdatedAt);

    private static Guid? NoteFolderId(Ledger ledger, Guid noteId)
    {
        if (!ledger.NoteFolders.TryGetValue(Key(noteId), out var folderId) || folderId == Guid.Empty)
            return null;
        return ledger.Folders.ContainsKey(Key(folderId)) ? folderId : null;
    }

    private static IReadOnlyList<NativeNoteFolderPathSegmentDto> FolderPath(Ledger ledger,
        Guid? folderId)
    {
        if (folderId is not { } current || current == Guid.Empty) return [];
        var path = new List<NativeNoteFolderPathSegmentDto>();
        var visited = new HashSet<Guid>();
        while (current != Guid.Empty)
        {
            if (!visited.Add(current) || !ledger.Folders.TryGetValue(Key(current), out var folder))
                break;
            path.Add(new NativeNoteFolderPathSegmentDto(folder.FolderId, folder.Name));
            current = NormalizeParent(folder.ParentFolderId) ?? Guid.Empty;
        }
        path.Reverse();
        return path;
    }

    private static IReadOnlyList<StoredFolder> DirectChildFolders(Ledger ledger, Guid? parentFolderId) =>
        ledger.Folders.Values
            .Where(folder => NormalizeParent(folder.ParentFolderId) == parentFolderId)
            .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(folder => folder.FolderId)
            .ToArray();

    private static HashSet<Guid> DescendantFolderIds(Ledger ledger, Guid folderId)
    {
        var result = new HashSet<Guid> { folderId };
        var pending = new Queue<Guid>();
        pending.Enqueue(folderId);
        while (pending.Count > 0)
        {
            var parent = pending.Dequeue();
            foreach (var child in ledger.Folders.Values.Where(folder =>
                         NormalizeParent(folder.ParentFolderId) == parent))
            {
                if (result.Add(child.FolderId)) pending.Enqueue(child.FolderId);
            }
        }
        return result;
    }

    private static void RequireParent(Ledger ledger, Guid? parentFolderId)
    {
        if (parentFolderId is { } parent && !ledger.Folders.ContainsKey(Key(parent)))
            throw new DomainException(40401, "上级目录不存在");
    }

    private static void RejectDescendantTarget(Ledger ledger, Guid folderId, Guid? parentFolderId)
    {
        var visited = new HashSet<Guid>();
        var current = parentFolderId;
        while (current is { } currentId)
        {
            if (currentId == folderId)
                throw Invalid("不能把目录移动到自己的子目录");
            if (!visited.Add(currentId) || !ledger.Folders.TryGetValue(Key(currentId), out var folder))
                break;
            current = NormalizeParent(folder.ParentFolderId);
        }
    }

    private static bool FolderNameTaken(Ledger ledger, Guid? parentFolderId, string name,
        Guid? exceptFolderId = null) =>
        ledger.Folders.Values.Any(folder =>
            folder.FolderId != exceptFolderId &&
            NormalizeParent(folder.ParentFolderId) == parentFolderId &&
            string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeFolderName(string? value)
    {
        var name = (value ?? string.Empty).Trim();
        if (name.Length == 0) throw Invalid("目录名称不能为空");
        if (name.Length > MaxFolderNameLength)
            throw Invalid($"目录名称不能超过{MaxFolderNameLength}个字符");
        return name;
    }

    private static Guid? NormalizeParent(Guid? parentFolderId) =>
        parentFolderId is null || parentFolderId == Guid.Empty ? null : parentFolderId;

    private DateTimeOffset NextFolderUpdateAt(DateTimeOffset previous)
    {
        var now = _clock.GetUtcNow();
        return now > previous ? now : previous.AddTicks(1);
    }
}
