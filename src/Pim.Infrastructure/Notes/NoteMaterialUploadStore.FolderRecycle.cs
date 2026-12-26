using System.Security.Cryptography;
using System.Text;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    public async Task<NativeNoteFolderDeletePreviewDto> GetFolderDeletePreviewAsync(
        Guid userId, Guid folderId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.Folders.TryGetValue(Key(folderId), out var folder))
            throw new DomainException(40401, "目录不存在");
        var subtreeIds = DescendantFolderIds(ledger, folderId);
        return new NativeNoteFolderDeletePreviewDto(folderId, folder.Name,
            FolderPath(ledger, folderId), subtreeIds.Count,
            ledger.NoteFolders.Count(pair => subtreeIds.Contains(pair.Value)),
            FolderDeletePreviewToken(ledger, folderId, subtreeIds));
    }

    public async Task<NativeNoteFolderRecycleDto> DeleteFolderTreeAsync(
        Guid userId, Guid folderId, CancellationToken ct = default,
        string? expectedPreviewToken = null)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (ledger.DeletedFolders.TryGetValue(Key(folderId), out var previous))
            return DescribeDeletedFolder(previous, changed: false);
        if (!ledger.Folders.ContainsKey(Key(folderId)))
            throw new DomainException(40401, "目录不存在");

        var subtreeIds = DescendantFolderIds(ledger, folderId);
        if (expectedPreviewToken is not null &&
            !string.Equals(expectedPreviewToken,
                FolderDeletePreviewToken(ledger, folderId, subtreeIds), StringComparison.Ordinal))
            throw Conflict("目录或其中笔记在预览后发生变化，请刷新删除预览后重试");
        var noteFolders = ledger.NoteFolders
            .Where(pair => subtreeIds.Contains(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var noteKey in noteFolders.Keys)
            RequireRecordingStopped(ledger, Guid.ParseExact(noteKey, "D"));
        var deleted = StageFolderDeletion(ledger, folderId, subtreeIds, noteFolders);
        await SaveLedgerAsync(userId, ledger, ct);
        return DescribeDeletedFolder(deleted, changed: true);
    }

    private StoredDeletedFolder StageFolderDeletion(Ledger ledger, Guid folderId,
        IReadOnlySet<Guid> subtreeIds, Dictionary<string, Guid> noteFolders, bool pending = true)
    {
        var folders = ledger.Folders.Values.Where(folder => subtreeIds.Contains(folder.FolderId)).ToArray();
        var deleted = new StoredDeletedFolder(folderId, _clock.GetUtcNow(), folders, noteFolders, pending);
        foreach (var folder in folders) ledger.Folders.Remove(Key(folder.FolderId));
        ledger.DeletedFolders.Add(Key(folderId), deleted);
        return deleted;
    }

    public async Task<IReadOnlyList<Guid>> GetDeletedFolderNoteIdsAsync(
        Guid userId, Guid folderId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedFolders.TryGetValue(Key(folderId), out var deleted))
            return [];
        EnsureFolderGeneration(deleted.DeletedAt, expectedDeletedAt);
        return deleted.NoteFolders.Keys.Select(value => Guid.ParseExact(value, "D"))
            .OrderBy(value => value).ToArray();
    }

    public async Task<IReadOnlyList<Guid>> GetFolderNoteIdsAsync(
        Guid userId, Guid folderId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.Folders.ContainsKey(Key(folderId))) return [];
        var subtreeIds = DescendantFolderIds(ledger, folderId);
        return ledger.NoteFolders
            .Where(pair => subtreeIds.Contains(pair.Value))
            .Select(pair => Guid.ParseExact(pair.Key, "D"))
            .OrderBy(value => value).ToArray();
    }

    public async Task<bool> DetachRestoredNoteFromDeletedFolderAsync(
        Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var noteKey = Key(noteId);
        var containing = ledger.DeletedFolders
            .Where(pair => pair.Value.NoteFolders.ContainsKey(noteKey))
            .ToArray();
        if (containing.Length == 0) return false;
        if (containing.Any(pair => pair.Value.Pending))
            throw Conflict("文件夹回收仍在完成，请等待完成后恢复笔记");

        foreach (var (folderKey, deleted) in containing)
        {
            var remainingNotes = deleted.NoteFolders
                .Where(pair => !string.Equals(pair.Key, noteKey, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            ledger.DeletedFolders[folderKey] = deleted with { NoteFolders = remainingNotes };
        }
        ledger.NoteFolders.Remove(noteKey);
        ledger.OrganizationPreferences.Remove(noteKey);
        await SaveLedgerAsync(userId, ledger, ct);
        return true;
    }

    public async Task<NativeNoteFolderRecycleDto> CompleteFolderDeleteAsync(
        Guid userId, Guid folderId, DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedFolders.TryGetValue(Key(folderId), out var deleted))
            throw new DomainException(40401, "回收的目录不存在或已永久删除");
        EnsureFolderGeneration(deleted.DeletedAt, expectedDeletedAt);
        var changed = deleted.Pending;
        if (deleted.Pending)
        {
            deleted = deleted with { Pending = false };
            ledger.DeletedFolders[Key(folderId)] = deleted;
            await SaveLedgerAsync(userId, ledger, ct);
        }
        return DescribeDeletedFolder(deleted, changed);
    }

    public async Task<IReadOnlyList<NativeNoteFolderRecycleDto>> ListDeletedFoldersAsync(
        Guid userId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        return ledger.DeletedFolders.Values
            .Select(folder => DescribeDeletedFolder(folder, changed: false))
            .OrderByDescending(folder => folder.DeletedAt)
            .ThenBy(folder => folder.FolderId)
            .ToArray();
    }

    public async Task<NativeNoteFolderRestorePreviewDto> GetFolderRestorePreviewAsync(
        Guid userId, Guid folderId, DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedFolders.TryGetValue(Key(folderId), out var deleted))
            throw new DomainException(40401, "回收的目录不存在或已永久删除");
        EnsureFolderGeneration(deleted.DeletedAt, expectedDeletedAt);
        if (deleted.Pending)
            throw Conflict("文件夹删除仍在完成，请稍后刷新回收站再恢复");
        var root = deleted.Folders.Single(folder => folder.FolderId == folderId);
        var requestedParent = NormalizeParent(root.ParentFolderId);
        var parentMissing = requestedParent is { } parent &&
            !ledger.Folders.ContainsKey(Key(parent));
        var targetParent = parentMissing ? null : requestedParent;
        var proposedName = RestoredFolderName(ledger, targetParent, root.Name, root.FolderId);
        return new NativeNoteFolderRestorePreviewDto(folderId, root.Name, targetParent,
            FolderPath(ledger, targetParent), deleted.Folders.Length, deleted.NoteFolders.Count,
            parentMissing, !string.Equals(proposedName, root.Name, StringComparison.Ordinal),
            string.Equals(proposedName, root.Name, StringComparison.Ordinal) ? null : proposedName);
    }

    public async Task<NativeNoteFolderRecycleDto> RestoreFolderTreeAsync(
        Guid userId, Guid folderId, DateTimeOffset expectedDeletedAt,
        bool confirmRootFallback, CancellationToken ct = default,
        string? expectedRestoredName = null)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedFolders.TryGetValue(Key(folderId), out var deleted))
        {
            if (ledger.Folders.TryGetValue(Key(folderId), out var active))
                return new NativeNoteFolderRecycleDto(folderId, active.Name,
                    active.UpdatedAt, 1, 0, false);
            throw new DomainException(40401, "回收的目录不存在或已永久删除");
        }
        EnsureFolderGeneration(deleted.DeletedAt, expectedDeletedAt);
        if (deleted.Pending)
            throw Conflict("文件夹删除仍在完成，请稍后刷新回收站再恢复");
        var originalRoot = deleted.Folders.Single(folder => folder.FolderId == folderId);
        var requestedParent = NormalizeParent(originalRoot.ParentFolderId);
        var parentMissing = requestedParent is { } parent &&
            !ledger.Folders.ContainsKey(Key(parent));
        if (parentMissing && !confirmRootFallback)
            throw Conflict("原上级目录已不存在，请确认恢复到根目录");
        if (!parentMissing && confirmRootFallback)
            throw Conflict("原上级目录状态已变化，请刷新恢复预览后重试");
        var targetParent = parentMissing ? null : requestedParent;
        var restoredRootName = RestoredFolderName(ledger, targetParent,
            originalRoot.Name, originalRoot.FolderId);
        if (!string.Equals(originalRoot.Name, restoredRootName, StringComparison.Ordinal)
            && expectedRestoredName is null)
            throw Conflict("目标目录名称冲突，请确认恢复后名称");
        if (expectedRestoredName is not null &&
            !string.Equals(expectedRestoredName, restoredRootName, StringComparison.Ordinal))
            throw Conflict("目标目录名称已变化，请刷新预览后重新确认");
        var ordered = deleted.Folders.OrderBy(folder => FolderDepth(deleted.Folders, folder))
            .ThenBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(folder => folder.FolderId).ToArray();
        foreach (var folder in ordered)
        {
            var parentFolderId = folder.FolderId == folderId
                ? targetParent
                : NormalizeParent(folder.ParentFolderId);
            if (parentFolderId is { } actualParent &&
                !ledger.Folders.ContainsKey(Key(actualParent)))
                throw new InvalidDataException("Recycled folder subtree has a missing parent");
            var name = folder.FolderId == folderId
                ? restoredRootName
                : RestoredFolderName(ledger, parentFolderId, folder.Name, folder.FolderId);
            ledger.Folders[Key(folder.FolderId)] = folder with
            {
                ParentFolderId = parentFolderId,
                Name = name,
                UpdatedAt = NextFolderUpdateAt(folder.UpdatedAt)
            };
        }
        foreach (var (noteKey, previousFolderId) in deleted.NoteFolders)
            if (!ledger.PurgedNoteIds.Contains(Guid.ParseExact(noteKey, "D")))
                ledger.NoteFolders[noteKey] = previousFolderId;
        ledger.DeletedFolders.Remove(Key(folderId));
        await SaveLedgerAsync(userId, ledger, ct);
        return new NativeNoteFolderRecycleDto(folderId,
            ledger.Folders[Key(folderId)].Name, deleted.DeletedAt,
            deleted.Folders.Length, deleted.NoteFolders.Count, true);
    }

    public async Task<bool> PurgeFolderTreeAsync(
        Guid userId, Guid folderId, DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedFolders.TryGetValue(Key(folderId), out var deleted))
            return false;
        EnsureFolderGeneration(deleted.DeletedAt, expectedDeletedAt);
        if (deleted.Pending)
            throw Conflict("文件夹删除仍在完成，请稍后刷新回收站再永久删除");
        foreach (var folder in deleted.Folders)
            ledger.PurgedFolderIds.Add(folder.FolderId);
        ledger.DeletedFolders.Remove(Key(folderId));
        await SaveLedgerAsync(userId, ledger, ct);
        return true;
    }

    private static NativeNoteFolderRecycleDto DescribeDeletedFolder(
        StoredDeletedFolder deleted, bool changed) =>
        new(deleted.RootFolderId,
            deleted.Folders.First(folder => folder.FolderId == deleted.RootFolderId).Name,
            deleted.DeletedAt, deleted.Folders.Length, deleted.NoteFolders.Count,
            changed, deleted.Pending);

    private static string RestoredFolderName(
        Ledger ledger, Guid? parentFolderId, string baseName, Guid folderId)
    {
        if (!FolderNameTaken(ledger, parentFolderId, baseName, folderId))
            return baseName;
        var restored = $"{baseName}（恢复）";
        if (!FolderNameTaken(ledger, parentFolderId, restored, folderId)) return restored;
        for (var sequence = 2; ; sequence++)
        {
            restored = $"{baseName}（恢复 {sequence}）";
            if (!FolderNameTaken(ledger, parentFolderId, restored, folderId)) return restored;
        }
    }

    private static int FolderDepth(IReadOnlyList<StoredFolder> folders, StoredFolder folder)
    {
        var byId = folders.ToDictionary(item => item.FolderId);
        var depth = 0;
        var current = folder;
        var visited = new HashSet<Guid>();
        while (current.ParentFolderId is { } parentId && byId.TryGetValue(parentId, out var parent))
        {
            if (!visited.Add(parentId)) throw new InvalidDataException("Folder cycle in recycle snapshot");
            depth++;
            current = parent;
        }
        return depth;
    }

    private static bool FolderIdIsRecycled(Ledger ledger, Guid folderId) =>
        ledger.DeletedFolders.Values.Any(deleted =>
            deleted.Folders.Any(folder => folder.FolderId == folderId));

    private static bool IsInDeletedFolder(Ledger ledger, Guid noteId) =>
        ledger.DeletedFolders.Values.Any(deleted =>
            deleted.NoteFolders.ContainsKey(Key(noteId)));

    private static bool IsInPendingDeletedFolder(Ledger ledger, Guid noteId) =>
        ledger.DeletedFolders.Values.Any(deleted => deleted.Pending &&
            deleted.NoteFolders.ContainsKey(Key(noteId)));

    private static void DetachNoteFromDeletedFolder(Ledger ledger, Guid noteId)
    {
        var noteKey = Key(noteId);
        foreach (var (folderKey, deleted) in ledger.DeletedFolders.ToArray())
        {
            if (!deleted.NoteFolders.ContainsKey(noteKey)) continue;
            var remaining = deleted.NoteFolders
                .Where(pair => !string.Equals(pair.Key, noteKey, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            ledger.DeletedFolders[folderKey] = deleted with { NoteFolders = remaining };
        }
        ledger.NoteFolders.Remove(noteKey);
    }

    private static void RemovePurgedNoteOrganizationState(Ledger ledger, Guid noteId)
    {
        var noteKey = Key(noteId);
        ledger.NoteFolders.Remove(noteKey);
        ledger.NoteTags.Remove(noteKey);
        ledger.PinnedNotes.Remove(noteId);
        ledger.FavoriteNotes.Remove(noteId);
        foreach (var session in ledger.RecordingLeases.Where(pair => pair.Value.NoteId == noteId).ToArray())
            ledger.RecordingLeases.Remove(session.Key);
        ledger.ManualTagAssignments.Remove(noteKey);
        ledger.ManualTagAssignmentFingerprints.Remove(noteKey);
        ledger.Titles.Remove(noteKey);

        foreach (var (folderKey, deleted) in ledger.DeletedFolders.ToArray())
        {
            if (!deleted.NoteFolders.ContainsKey(noteKey)) continue;
            var remaining = deleted.NoteFolders
                .Where(pair => !string.Equals(pair.Key, noteKey, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            ledger.DeletedFolders[folderKey] = deleted with { NoteFolders = remaining };
        }

        foreach (var (tagKey, deleted) in ledger.DeletedTags.ToArray())
        {
            if (!deleted.NoteIds.Contains(noteId)) continue;
            ledger.DeletedTags[tagKey] = deleted with
            {
                NoteIds = deleted.NoteIds.Where(id => id != noteId).ToArray()
            };
        }
    }

    private static string FolderDeletePreviewToken(
        Ledger ledger, Guid folderId, IReadOnlySet<Guid> subtreeIds)
    {
        var canonical = new StringBuilder().Append(folderId.ToString("D")).Append('\n');
        foreach (var folder in ledger.Folders.Values
                     .Where(folder => subtreeIds.Contains(folder.FolderId))
                     .OrderBy(folder => folder.FolderId))
        {
            canonical.Append(folder.FolderId.ToString("D")).Append('|')
                .Append(NormalizeParent(folder.ParentFolderId)?.ToString("D") ?? "-")
                .Append('|')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(folder.Name)))
                .Append('|').Append(folder.UpdatedAt.UtcTicks)
                .Append('\n');
        }
        foreach (var noteFolder in ledger.NoteFolders
                     .Where(pair => subtreeIds.Contains(pair.Value))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            canonical.Append(noteFolder.Key).Append('|')
                .Append(noteFolder.Value.ToString("D")).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(canonical.ToString())))
            .ToLowerInvariant();
    }

    private static void EnsureFolderGeneration(DateTimeOffset actual, DateTimeOffset? expected)
    {
        if (expected is { } value && actual.ToUniversalTime() != value.ToUniversalTime())
            throw Conflict("目录状态已变化，请刷新回收站后重试");
    }
}
