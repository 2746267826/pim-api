using System.Text.Json;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    public async Task<NativeNoteBulkPreviewDto> PreviewBulkAsync(Guid userId,
        NativeNoteBulkPreviewRequest request, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        return await BuildBulkPreviewAsync(userId, ledger, request, ct);
    }

    private static NativeNoteBulkItem[] NormalizeBulkItems(NativeNoteBulkPreviewRequest request)
    {
        if (request.Action is not ("selection" or "move" or "recycle"))
            throw Invalid("请选择要执行的批量操作");
        if (request.Items is null || request.Items.Count == 0) throw Invalid("请先选择笔记或文件夹");
        if (request.TargetFolderId is not null && request.Action != "move")
            throw Invalid("只有移动操作可以指定目标目录");
        var unique = new Dictionary<(string Kind, Guid Id), NativeNoteBulkItem>();
        foreach (var item in request.Items)
        {
            if (item is null || item.Kind is not ("note" or "folder") || item.Id == Guid.Empty)
                throw Invalid("选择的项目标识无效");
            if (item.NewName is not null && (item.Kind != "folder" || request.Action != "move"))
                throw Invalid("只有要移动的文件夹可以改名");
            var key = (item.Kind, item.Id);
            var normalized = item with { NewName = item.NewName?.Trim() };
            if (!unique.TryAdd(key, normalized) && unique[key] != normalized)
                throw Invalid("同一项目指定了不同名称");
        }
        return unique.Values.OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Id).ToArray();
    }

    private async Task<NativeNoteBulkPreviewDto> BuildBulkPreviewAsync(Guid userId, Ledger ledger,
        NativeNoteBulkPreviewRequest request, CancellationToken ct)
    {
        var requested = NormalizeBulkItems(request);
        var target = NormalizeParent(request.TargetFolderId);
        var targetPath = FolderPath(ledger, target);
        string? message = null;
        if (target is { } targetId && !ledger.Folders.ContainsKey(Key(targetId)))
            message = "目标目录已删除或回收，请重新选择";
        var selectedFolders = requested.Where(item => item.Kind == "folder")
            .Select(item => item.Id).ToHashSet();
        if (targetPath.Any(segment => selectedFolders.Contains(segment.FolderId)))
            message = "不能移动到已选文件夹或它的子目录中";

        var roots = new List<NativeNoteBulkPreviewItemDto>();
        foreach (var item in requested)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Kind == "folder")
            {
                if (!ledger.Folders.TryGetValue(Key(item.Id), out var folder))
                {
                    roots.Add(Unavailable(item, "文件夹已回收或不可用"));
                    continue;
                }
                var parentPath = FolderPath(ledger, folder.ParentFolderId);
                if (parentPath.Any(segment => selectedFolders.Contains(segment.FolderId))) continue;
                roots.Add(await PreviewFolderAsync(userId, ledger, folder, parentPath,
                    item.NewName, request.Action, target, ct));
                continue;
            }

            if (!IsLibraryHead(ledger, item.Id))
            {
                roots.Add(Unavailable(item, IsRecycled(ledger, item.Id)
                    ? "笔记已回收，请移出本次选择" : "笔记不可用，请移出本次选择"));
                continue;
            }
            var folderId = NoteFolderId(ledger, item.Id);
            var path = FolderPath(ledger, folderId);
            if (path.Any(segment => selectedFolders.Contains(segment.FolderId))) continue;
            var note = await BulkNoteAsync(userId, ledger, item.Id, ct);
            var status = request.Action == "move" && folderId == target
                ? NativeNoteBulkPreviewStatus.unchanged : NativeNoteBulkPreviewStatus.ready;
            var device = request.Action == "recycle" ? RecordingDevice(ledger, item.Id) : null;
            roots.Add(new("note", item.Id, note.Name, path, 0, 1, [],
                device is null ? status : NativeNoteBulkPreviewStatus.recording,
                device is null ? null : $"“{device}”正在录音，请先停止并保存"));
        }

        if (request.Action == "move") ValidateMovingNames(ledger, target, roots);
        if (roots.Count == 0) throw Invalid("请先选择笔记或文件夹");
        if (roots.All(item => item.Status == NativeNoteBulkPreviewStatus.unchanged))
            message = "所选项目都已在目标目录";
        var canSubmit = request.Action != "selection" && message is null &&
            roots.All(item => item.Status is NativeNoteBulkPreviewStatus.ready or
                NativeNoteBulkPreviewStatus.unchanged or NativeNoteBulkPreviewStatus.recording) &&
            roots.Any(item => item.Status == NativeNoteBulkPreviewStatus.ready);
        // Only confirmed identities and paths participate. Unrelated notes entering the original
        // search or tag result cannot extend a selection. A recording is checked at execution too.
        var identity = new
        {
            userId,
            request.Action,
            target,
            targetPath,
            message,
            roots = roots.Select(item => item with
            {
                Status = item.Status == NativeNoteBulkPreviewStatus.recording
                    ? NativeNoteBulkPreviewStatus.ready : item.Status,
                Message = null
            })
        };
        var token = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(identity, Json));
        return new(token, roots, roots.Sum(item => item.FolderCount), roots.Sum(item => item.NoteCount),
            targetPath, canSubmit, message);
    }

    private static NativeNoteBulkPreviewItemDto Unavailable(NativeNoteBulkItem item, string message) =>
        new(item.Kind, item.Id, item.Kind == "folder" ? "不可用的文件夹" : "不可用的笔记",
            [], 0, 0, [], NativeNoteBulkPreviewStatus.unavailable, message);

    private static bool IsLibraryHead(Ledger ledger, Guid noteId) =>
        !IsRecycled(ledger, noteId) && !IsInDeletedFolder(ledger, noteId) &&
        Current(ledger, noteId) is { } versionId &&
        ledger.Versions.TryGetValue(Key(versionId), out var version) &&
        version.NoteId == noteId && version.Phase == "Uploaded";

    private async Task<NativeNoteBulkMemberDto> BulkNoteAsync(Guid userId, Ledger ledger, Guid noteId,
        CancellationToken ct)
    {
        var version = ledger.Heads[Key(noteId)];
        var request = await RequestAsync(userId, version, ct);
        if (request.NoteId != noteId || request.VersionId != version)
            throw new InvalidDataException("Native note material identity is inconsistent.");
        return new("note", noteId, ReadTitle(request.InputJson), FolderPath(ledger, NoteFolderId(ledger, noteId)));
    }

    private async Task<NativeNoteBulkPreviewItemDto> PreviewFolderAsync(Guid userId, Ledger ledger,
        StoredFolder folder, IReadOnlyList<NativeNoteFolderPathSegmentDto> path, string? newName,
        string action, Guid? target, CancellationToken ct)
    {
        var ids = DescendantFolderIds(ledger, folder.FolderId);
        var members = ids.Where(id => id != folder.FolderId).Order()
            .Select(id => ledger.Folders[Key(id)])
            .Select(child => new NativeNoteBulkMemberDto("folder", child.FolderId, child.Name,
                FolderPath(ledger, child.ParentFolderId))).ToList();
        var notes = ledger.NoteFolders.Where(pair => ids.Contains(pair.Value))
            .Select(pair => Guid.ParseExact(pair.Key, "D"))
            .Where(id => IsLibraryHead(ledger, id)).Order().ToArray();
        string? device = null;
        foreach (var id in notes)
        {
            members.Add(await BulkNoteAsync(userId, ledger, id, ct));
            if (action == "recycle") device ??= RecordingDevice(ledger, id);
        }
        var unchanged = action == "move" && NormalizeParent(folder.ParentFolderId) == target;
        var status = unchanged
            ? NativeNoteBulkPreviewStatus.unchanged : NativeNoteBulkPreviewStatus.ready;
        return new("folder", folder.FolderId, folder.Name, path, ids.Count, notes.Length, members,
            device is null ? status : NativeNoteBulkPreviewStatus.recording,
            device is null ? null : $"“{device}”正在录音，整个文件夹将保留原状",
            unchanged ? null : newName);
    }

    private static void ValidateMovingNames(Ledger ledger, Guid? target,
        List<NativeNoteBulkPreviewItemDto> roots)
    {
        var names = roots.Where(item => item.Kind == "folder" &&
                item.Status == NativeNoteBulkPreviewStatus.ready)
            .GroupBy(item => item.NewName ?? item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < roots.Count; index++)
        {
            var item = roots[index];
            if (item.Kind != "folder" || item.Status != NativeNoteBulkPreviewStatus.ready) continue;
            var name = item.NewName ?? item.Name;
            string? reason = null;
            if (name.Length == 0) reason = "请填写移入后的文件夹名称";
            else if (name.Length > MaxFolderNameLength) reason = $"目录名称不能超过{MaxFolderNameLength}个字符";
            else if (names[name] > 1 || FolderNameTaken(ledger, target, name, item.Id))
                reason = "移入后有同名文件夹，请调整名称";
            if (reason is not null) roots[index] = item with
            { Status = NativeNoteBulkPreviewStatus.rename, Message = reason };
        }
    }
}
