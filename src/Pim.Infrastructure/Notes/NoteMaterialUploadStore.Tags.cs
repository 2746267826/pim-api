using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    private const int MaxNoteTags = 50;
    private const int MaxTagNameLength = 100;

    public async Task<IReadOnlyList<NativeNoteTagDto>> ListTagsAsync(
        Guid userId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (await SynchronizeGeneratedTagsAsync(userId, ledger, ct))
            await SaveLedgerAsync(userId, ledger, ct);
        return ledger.Tags.Values
            .Where(tag => tag.DeletedAt is null)
            .Select(tag => DescribeTag(ledger, tag))
            .OrderBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tag => tag.TagId)
            .ToArray();
    }

    public async Task<NativeNoteTagAssignmentDto> GetNoteTagsAsync(
        Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (await SynchronizeGeneratedTagsAsync(userId, ledger, noteId, ct))
            await SaveLedgerAsync(userId, ledger, ct);
        RequireNote(ledger, noteId);
        return new NativeNoteTagAssignmentDto(noteId, TagSummaries(ledger, noteId));
    }

    public async Task<NativeNoteTagAssignmentDto> SetNoteTagsAsync(
        Guid userId, Guid noteId, SetNativeNoteTagsRequest request,
        CancellationToken ct = default, Guid? expectedRevision = null)
    {
        if (request.Names is null || request.Names.Count > MaxNoteTags)
            throw Invalid($"每篇笔记最多可添加{MaxNoteTags}个标签");

        var names = request.Names.Select(NormalizeTagName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (await SynchronizeGeneratedTagsAsync(userId, ledger, noteId, ct))
            await SaveLedgerAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "编辑笔记标签");
        if (expectedRevision is { } expected && RevisionOf(ledger, noteId) != expected)
            throw Conflict("笔记标签已变化，请刷新后重试");
        if (IsInDeletedFolder(ledger, noteId))
            throw Conflict("笔记所在文件夹正在回收，请等待完成后再编辑标签");
        var currentVersionId = Current(ledger, noteId);
        if (currentVersionId is null ||
            !ledger.Versions.TryGetValue(Key(currentVersionId.Value), out var version) ||
            version.Phase != "Uploaded")
            throw new DomainException(40401, "笔记不存在或尚未完整保存");

        var now = _clock.GetUtcNow();
        var tagIds = new List<Guid>(names.Length);
        foreach (var name in names)
        {
            var tag = FindActiveTag(ledger, name);
            if (tag is null)
            {
                tag = CreateTag(ledger, name, now);
                ledger.Tags.Add(Key(tag.TagId), tag);
            }
            tagIds.Add(tag.TagId);
        }

        var noteKey = Key(noteId);
        var existingTagIds = ledger.NoteTags.GetValueOrDefault(noteKey, []);
        if (!existingTagIds.ToHashSet().SetEquals(tagIds))
        {
            ReplaceNoteTags(ledger, noteId, tagIds);
            await ProtectManualTagAssignmentAsync(userId, ledger, noteId, ct);
        }
        await SaveLedgerAsync(userId, ledger, ct);
        return new NativeNoteTagAssignmentDto(noteId, TagSummaries(ledger, noteId));
    }

    public async Task<NativeNoteTagDto> RenameTagAsync(
        Guid userId, Guid tagId, RenameNativeNoteTagRequest request,
        CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null)
    {
        var name = NormalizeTagName(request.Name);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (!ledger.Tags.TryGetValue(Key(tagId), out var source) || source.DeletedAt is not null)
        {
            var mergedTarget = ResolveActiveTagAlias(ledger, tagId);
            if (mergedTarget is not null && string.Equals(mergedTarget.Name, name,
                    StringComparison.OrdinalIgnoreCase))
                return DescribeTag(ledger, mergedTarget);
            throw new DomainException(40401, "标签不存在");
        }
        if (expectedUpdatedAt is { } expected && source.UpdatedAt != expected)
            throw Conflict("标签已变化，请刷新后重试");
        if (string.Equals(source.Name, name, StringComparison.Ordinal))
            return DescribeTag(ledger, source);

        var target = FindActiveTag(ledger, name);
        if (target?.TagId == source.TagId) target = null;
        if (target is not null)
        {
            if (!request.MergeExisting)
                throw Conflict("已有同名标签。确认合并后将保留目标标签并去重全部关联");
            if (request.ExpectedTargetTagId != target.TagId
                || string.IsNullOrWhiteSpace(request.ExpectedPreviewToken)
                || !string.Equals(request.ExpectedPreviewToken,
                    TagMergePreviewToken(ledger, source, target), StringComparison.Ordinal))
                throw Conflict("标签身份或关联已变化，请重新核对合并影响");

            foreach (var (noteKey, currentIds) in ledger.NoteTags.ToArray())
            {
                if (!currentIds.Contains(source.TagId)) continue;
                var merged = currentIds.Where(id => id != source.TagId).Append(target.TagId)
                    .Distinct().ToArray();
                ledger.NoteTags[noteKey] = merged;
                await ProtectManualTagAssignmentAsync(userId, ledger,
                    Guid.ParseExact(noteKey, "D"), ct);
            }
            ledger.Tags.Remove(Key(source.TagId));
            ledger.TagAliases[Key(source.TagId)] = new StoredTagAlias(
                target.TagId, null, NoteCount(ledger, target.TagId));
            await SaveLedgerAsync(userId, ledger, ct);
            return DescribeTag(ledger, target);
        }
        if (request.MergeExisting || request.ExpectedTargetTagId is not null
            || request.ExpectedPreviewToken is not null)
            throw Conflict("目标标签已变化，请重新核对改名操作");

        var renamed = source with { Name = name, UpdatedAt = _clock.GetUtcNow() };
        ledger.Tags[Key(tagId)] = renamed;
        foreach (var (noteKey, currentIds) in ledger.NoteTags)
            if (currentIds.Contains(tagId))
                await ProtectManualTagAssignmentAsync(userId, ledger,
                    Guid.ParseExact(noteKey, "D"), ct);
        await SaveLedgerAsync(userId, ledger, ct);
        return DescribeTag(ledger, renamed);
    }

    public async Task<NativeNoteTagRenamePreviewDto> GetTagRenamePreviewAsync(
        Guid userId, Guid tagId, string requestedName, CancellationToken ct = default)
    {
        var name = NormalizeTagName(requestedName);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        if (!ledger.Tags.TryGetValue(Key(tagId), out var source) || source.DeletedAt is not null)
            throw new DomainException(40401, "标签不存在");

        var target = FindActiveTag(ledger, name);
        if (target?.TagId == source.TagId) target = null;
        return new NativeNoteTagRenamePreviewDto(
            source.TagId, source.Name, target?.TagId, target?.Name,
            NoteCount(ledger, source.TagId), RecycledNoteCount(ledger, source.TagId),
            target is null ? 0 : NoteCount(ledger, target.TagId),
            target is null ? 0 : RecycledNoteCount(ledger, target.TagId),
            target is not null,
            target is null ? string.Empty : TagMergePreviewToken(ledger, source, target));
    }

    public async Task<NativeNoteTagRecycleDto> DeleteTagAsync(
        Guid userId, Guid tagId, CancellationToken ct = default,
        DateTimeOffset? expectedUpdatedAt = null)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var key = Key(tagId);
        if (ledger.DeletedTags.TryGetValue(key, out var previous) &&
            ledger.Tags.TryGetValue(key, out var recycled) && recycled.DeletedAt == previous.DeletedAt)
            return new NativeNoteTagRecycleDto(tagId, recycled.Name, previous.DeletedAt,
                previous.NoteIds.Length, false);
        if (!ledger.Tags.TryGetValue(key, out var tag) || tag.DeletedAt is not null)
            throw new DomainException(40401, "标签不存在");
        if (expectedUpdatedAt is { } expected && tag.UpdatedAt != expected)
            throw new DomainException(40901, "标签已变化，请刷新后重试");

        var noteIds = ledger.NoteTags
            .Where(pair => pair.Value.Contains(tagId))
            .Select(pair => Guid.ParseExact(pair.Key, "D"))
            .Distinct()
            .ToArray();
        foreach (var noteId in noteIds)
        {
            RemoveNoteTag(ledger, noteId, tagId);
            await ProtectManualTagAssignmentAsync(userId, ledger, noteId, ct);
        }

        var deletedAt = _clock.GetUtcNow();
        ledger.Tags[key] = tag with { UpdatedAt = deletedAt, DeletedAt = deletedAt };
        ledger.DeletedTags[key] = new StoredDeletedTag(tagId, deletedAt, noteIds);
        await SaveLedgerAsync(userId, ledger, ct);
        return new NativeNoteTagRecycleDto(tagId, tag.Name, deletedAt, noteIds.Length, true);
    }

    public async Task<NativeNoteTagRestorePreviewDto> GetTagRestorePreviewAsync(
        Guid userId, Guid tagId, DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedTags.TryGetValue(Key(tagId), out var deleted) ||
            !ledger.Tags.TryGetValue(Key(tagId), out var source) || source.DeletedAt is null)
        {
            if (ledger.Tags.TryGetValue(Key(tagId), out var active) && active.DeletedAt is null)
                return new NativeNoteTagRestorePreviewDto(tagId, active.Name,
                    NoteCount(ledger, tagId), NoteCount(ledger, tagId),
                    RecycledNoteCount(ledger, tagId), 0, tagId, active.Name, false);
            if (ledger.TagAliases.TryGetValue(Key(tagId), out var alias) &&
                alias.SourceDeletedAt is { } sourceDeletedAt)
            {
                EnsureTagGeneration(sourceDeletedAt, expectedDeletedAt);
                var aliasTarget = ResolveActiveTagAlias(ledger, tagId)
                    ?? throw Conflict("标签合并目标已变化，请刷新回收站后重试");
                return new NativeNoteTagRestorePreviewDto(tagId, aliasTarget.Name,
                    alias.AssociatedNoteCount, alias.AssociatedNoteCount,
                    RecycledNoteCount(ledger, aliasTarget.TagId), 0,
                    aliasTarget.TagId, aliasTarget.Name, false);
            }
            throw new DomainException(40401, "回收的标签不存在或已彻底删除");
        }
        EnsureTagGeneration(deleted.DeletedAt, expectedDeletedAt);

        var target = FindActiveTag(ledger, source.Name);
        var currentNotes = deleted.NoteIds.Distinct().Where(noteId => NoteExists(ledger, noteId)).ToArray();
        var targetNoteIds = target is null
            ? []
            : ledger.NoteTags.GetValueOrDefault(Key(target.TagId), []).ToHashSet();
        var additionalCount = currentNotes.Count(noteId => !targetNoteIds.Contains(noteId));
        var recycledCount = currentNotes.Count(noteId => IsRecycled(ledger, noteId)
            || IsInDeletedFolder(ledger, noteId));
        return new NativeNoteTagRestorePreviewDto(tagId, source.Name,
            deleted.NoteIds.Length, currentNotes.Length, recycledCount, additionalCount,
            target?.TagId, target?.Name, target is not null);
    }

    public async Task<NativeNoteTagRecycleDto> RestoreTagAsync(
        Guid userId, Guid tagId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default, bool confirmExistingTag = false,
        Guid? expectedExistingTagId = null)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedTags.TryGetValue(Key(tagId), out var deleted) ||
            !ledger.Tags.TryGetValue(Key(tagId), out var source) || source.DeletedAt is null)
        {
            if (ledger.Tags.TryGetValue(Key(tagId), out var active) && active.DeletedAt is null)
                return new NativeNoteTagRecycleDto(tagId, active.Name, active.UpdatedAt,
                    NoteCount(ledger, tagId), false);
            if (ledger.TagAliases.TryGetValue(Key(tagId), out var alias) &&
                alias.SourceDeletedAt is { } sourceDeletedAt)
            {
                EnsureTagGeneration(sourceDeletedAt, expectedDeletedAt);
                var aliasTarget = ResolveActiveTagAlias(ledger, tagId)
                    ?? throw Conflict("标签合并目标已变化，请刷新回收站后重试");
                return new NativeNoteTagRecycleDto(aliasTarget.TagId, aliasTarget.Name,
                    sourceDeletedAt, alias.AssociatedNoteCount, false);
            }
            throw new DomainException(40401, "回收的标签不存在或已彻底删除");
        }
        EnsureTagGeneration(deleted.DeletedAt, expectedDeletedAt);

        var target = FindActiveTag(ledger, source.Name);
        if (target is not null && !confirmExistingTag)
            throw Conflict("已有同名标签。确认复用后将把仍存在笔记的关联去重补回");
        if (confirmExistingTag &&
            (target is null || expectedExistingTagId != target.TagId))
            throw Conflict("同名标签身份已变化，请刷新恢复预览后重试");
        if (!confirmExistingTag && expectedExistingTagId is not null)
            throw Conflict("恢复确认参数已变化，请刷新恢复预览后重试");
        var restoredTag = target ?? source with { DeletedAt = null, UpdatedAt = _clock.GetUtcNow() };
        if (target is null) ledger.Tags[Key(tagId)] = restoredTag;
        var restoredCount = 0;
        foreach (var noteId in deleted.NoteIds)
        {
            if (!NoteExists(ledger, noteId)) continue;
            var currentIds = ledger.NoteTags.GetValueOrDefault(Key(noteId), []);
            if (!currentIds.Contains(restoredTag.TagId))
            {
                ledger.NoteTags[Key(noteId)] = currentIds.Append(restoredTag.TagId).Distinct().ToArray();
                restoredCount++;
                await ProtectManualTagAssignmentAsync(userId, ledger, noteId, ct);
            }
        }
        if (target is not null)
        {
            ledger.Tags.Remove(Key(tagId));
            ledger.TagAliases[Key(tagId)] = new StoredTagAlias(
                restoredTag.TagId, deleted.DeletedAt, restoredCount);
        }
        ledger.DeletedTags.Remove(Key(tagId));
        await SaveLedgerAsync(userId, ledger, ct);
        return new NativeNoteTagRecycleDto(restoredTag.TagId, restoredTag.Name,
            deleted.DeletedAt, restoredCount, true);
    }

    public async Task<bool> PurgeTagAsync(
        Guid userId, Guid tagId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (!ledger.DeletedTags.TryGetValue(Key(tagId), out var deleted))
            return false;
        EnsureTagGeneration(deleted.DeletedAt, expectedDeletedAt);
        ledger.DeletedTags.Remove(Key(tagId));
        ledger.Tags.Remove(Key(tagId));
        ledger.TagAliases.Remove(Key(tagId));
        foreach (var aliasKey in ledger.TagAliases
                     .Where(pair => pair.Value.TargetTagId == tagId)
                     .Select(pair => pair.Key).ToArray())
            ledger.TagAliases.Remove(aliasKey);
        await SaveLedgerAsync(userId, ledger, ct);
        return true;
    }

    public async Task<IReadOnlyList<NativeNoteTagRecycleDto>> ListDeletedTagsAsync(
        Guid userId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        return ledger.DeletedTags.Values
            .Where(deleted => ledger.Tags.TryGetValue(Key(deleted.TagId), out var tag) &&
                tag.DeletedAt == deleted.DeletedAt)
            .Select(deleted => new NativeNoteTagRecycleDto(deleted.TagId,
                ledger.Tags[Key(deleted.TagId)].Name, deleted.DeletedAt,
                deleted.NoteIds.Length, false))
            .OrderByDescending(item => item.DeletedAt)
            .ThenBy(item => item.TagId)
            .ToArray();
    }

    public async Task<NativeNoteTagBrowsePageDto> ListTaggedNotesAsync(
        Guid userId,
        Guid tagId,
        int offset,
        int limit,
        NativeNoteSort sort,
        string? cursor,
        Func<Guid, Guid, Guid, CancellationToken, Task<NativeNoteProcessingSummaryDto>> processing,
        CancellationToken ct = default)
    {
        if (offset < 0 || offset > _options.MaxVersionsPerUser || limit is < 1 or > 50)
            throw Invalid("笔记分页范围无效，单页最多50篇且起始位置不得超过账号版本上限");

        var page = new List<(Guid NoteId, string Title, Guid VersionId, bool HasConflict,
            DateTimeOffset CreatedAt, DateTimeOffset? LastModifiedAt,
            NativeNoteRecordingSummaryDto Audio, Guid? FolderId,
            IReadOnlyList<NativeNoteFolderPathSegmentDto> FolderPath,
            IReadOnlyList<NativeNoteTagSummaryDto> Tags)>();
        NativeNoteTagDto tag;
        var total = 0;
        string? nextCursor = null;
        await using (var lease = await LockAsync(userId, ct))
        {
            var ledger = await LoadLedgerAsync(userId, ct);
            await PruneAsync(userId, ledger, ct);
            if (!ledger.Tags.TryGetValue(Key(tagId), out var storedTag) || storedTag.DeletedAt is not null)
                throw new DomainException(40401, "标签不存在");

            var noteIds = ledger.NoteTags
                .Where(pair => pair.Value.Contains(tagId))
                .Select(pair => Guid.ParseExact(pair.Key, "D"))
                .ToHashSet();
            var conflicts = ledger.Versions.Values
                .Where(item => item.Phase == "Conflict" || item.HasConflict)
                .Select(item => item.NoteId)
                .ToHashSet();
            var candidates = ledger.Heads
                .Select(head => (Head: head, Parsed: Guid.TryParseExact(head.Key, "D", out var id) ? id : Guid.Empty))
                .Where(item => item.Parsed != Guid.Empty && noteIds.Contains(item.Parsed) &&
                    ledger.Versions.TryGetValue(Key(item.Head.Value), out var version) &&
                    version.NoteId == item.Parsed && version.Phase == "Uploaded" &&
                    !IsRecycled(ledger, item.Parsed) &&
                    !IsInDeletedFolder(ledger, item.Parsed))
                .Select(item => (NoteId: item.Parsed, VersionId: item.Head.Value,
                    Entry: ledger.Versions[Key(item.Head.Value)], HasConflict: conflicts.Contains(item.Parsed),
                    FolderId: NoteFolderId(ledger, item.Parsed)))
                .ToArray();
            var changed = false;
            foreach (var item in candidates)
            {
                if (item.Entry.ContentClockResolved) continue;
                await ResolveContentClockAsync(userId, ledger, item.VersionId, ct);
                changed = true;
            }
            if (changed) await SaveLedgerAsync(userId, ledger, ct);

            var order = sort == NativeNoteSort.RecentCreated
                ? NoteListPaging.RecentCreated
                : NoteListPaging.RecentEdited;
            var rows = candidates.Select(item =>
            {
                var entry = ledger.Versions[Key(item.VersionId)];
                return (Value: (item.NoteId, item.VersionId, Entry: entry,
                        item.HasConflict, item.FolderId),
                    Key: NoteListPaging.KeyFor(order, NoteCreationKey(entry),
                        entry.ContentSavedAtMillis, item.NoteId));
            }).ToArray();
            var fingerprint = NoteListPaging.Fingerprint(
                candidates.Select(item => (item.NoteId, item.VersionId)));
            var window = NoteListPaging.Read(order, userId, fingerprint, rows,
                offset, limit, cursor);
            total = window.Total;
            nextCursor = window.NextCursor;
            foreach (var item in window.Items)
            {
                var request = await RequestAsync(userId, item.VersionId, ct);
                _ = NoteMaterialManifestValidator.Validate(request, ReadLimits);
                var metadata = ReadMetadata(request.InputJson);
                page.Add((item.NoteId, metadata.Title, item.VersionId, item.HasConflict,
                    metadata.CreatedAt,
                    item.Entry.ContentSavedAtMillis is { } millis
                        ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                        : null,
                    metadata.Audio, item.FolderId,
                    FolderPath(ledger, item.FolderId), TagSummaries(ledger, item.NoteId)));
            }
            tag = DescribeTag(ledger, storedTag);
        }

        var items = new List<NativeNoteDirectoryItemDto>(page.Count);
        foreach (var item in page)
        {
            var summary = await processing(userId, item.NoteId, item.VersionId, ct);
            items.Add(new NativeNoteDirectoryItemDto(item.NoteId, item.Title, item.VersionId,
                item.HasConflict, item.CreatedAt, item.LastModifiedAt, item.Audio, summary,
                item.FolderId, item.FolderPath, item.Tags));
        }
        return new NativeNoteTagBrowsePageDto(tag, total, offset, items, nextCursor);
    }

    private bool ApplyGeneratedTags(Ledger ledger, Guid noteId, string inputJson)
    {
        var noteKey = Key(noteId);
        var changed = false;
        if (ledger.ManualTagAssignments.Contains(noteKey))
        {
            if (!ledger.ManualTagAssignmentFingerprints.TryGetValue(noteKey, out var manualFingerprint))
                return false;
            var contentFingerprint = ReadMetadata(inputJson).ContentFingerprint;
            if (string.Equals(manualFingerprint, contentFingerprint, StringComparison.Ordinal))
                return false;
            ledger.ManualTagAssignments.Remove(noteKey);
            ledger.ManualTagAssignmentFingerprints.Remove(noteKey);
            changed = true;
        }

        var names = ReadTagNames(inputJson);
        var ids = new List<Guid>(names.Count);
        var now = _clock.GetUtcNow();
        foreach (var name in names)
        {
            var tag = FindActiveTag(ledger, name);
            if (tag is null)
            {
                tag = CreateTag(ledger, name, now);
                ledger.Tags.Add(Key(tag.TagId), tag);
            }
            ids.Add(tag.TagId);
        }

        var currentIds = ledger.NoteTags.GetValueOrDefault(noteKey, []);
        if (currentIds.Length != ids.Count || !currentIds.ToHashSet().SetEquals(ids))
        {
            ReplaceNoteTags(ledger, noteId, ids);
            changed = true;
        }
        return changed;
    }

    private async Task<bool> SynchronizeGeneratedTagsAsync(
        Guid userId, Ledger ledger, Guid noteId, CancellationToken ct)
    {
        if (IsRecycled(ledger, noteId) || IsInDeletedFolder(ledger, noteId))
            return false;
        var versionId = Current(ledger, noteId);
        if (versionId is not { } currentVersionId ||
            !ledger.Versions.TryGetValue(Key(currentVersionId), out var version) ||
            version.Phase != "Uploaded")
            return false;
        var request = await RequestAsync(userId, currentVersionId, ct);
        return ApplyGeneratedTags(ledger, noteId, request.InputJson);
    }

    private async Task<bool> SynchronizeGeneratedTagsAsync(
        Guid userId, Ledger ledger, CancellationToken ct)
    {
        var changed = false;
        foreach (var head in ledger.Heads)
        {
            if (!Guid.TryParseExact(head.Key, "D", out var noteId)) continue;
            changed |= await SynchronizeGeneratedTagsAsync(userId, ledger, noteId, ct);
        }
        return changed;
    }

    private async Task ProtectManualTagAssignmentAsync(
        Guid userId, Ledger ledger, Guid noteId, CancellationToken ct)
    {
        var noteKey = Key(noteId);
        ledger.ManualTagAssignments.Add(noteKey);
        var fingerprint = await CurrentContentFingerprintAsync(userId, ledger, noteId, ct);
        if (fingerprint is not null)
            ledger.ManualTagAssignmentFingerprints[noteKey] = fingerprint;
    }

    private async Task<string?> CurrentContentFingerprintAsync(
        Guid userId, Ledger ledger, Guid noteId, CancellationToken ct)
    {
        var versionId = Current(ledger, noteId);
        if (versionId is not { } current ||
            !ledger.Versions.TryGetValue(Key(current), out var version))
            return null;
        if (!string.IsNullOrWhiteSpace(version.ContentFingerprint))
            return version.ContentFingerprint;
        var request = await RequestAsync(userId, current, ct);
        return ReadMetadata(request.InputJson).ContentFingerprint;
    }

    private static int RecycledNoteCount(Ledger ledger, Guid tagId) =>
        ledger.NoteTags
            .Where(pair => pair.Value.Contains(tagId))
            .Count(pair => Guid.TryParseExact(pair.Key, "D", out var noteId) &&
                (IsRecycled(ledger, noteId) || IsInDeletedFolder(ledger, noteId)));

    private static StoredTag? ResolveActiveTagAlias(Ledger ledger, Guid tagId)
    {
        var visited = new HashSet<Guid>();
        var current = tagId;
        while (visited.Add(current))
        {
            if (ledger.Tags.TryGetValue(Key(current), out var tag))
                return tag.DeletedAt is null ? tag : null;
            if (!ledger.TagAliases.TryGetValue(Key(current), out var alias)) return null;
            current = alias.TargetTagId;
        }
        return null;
    }

    private static IReadOnlyList<NativeNoteTagSummaryDto> TagSummaries(Ledger ledger, Guid noteId)
    {
        if (!ledger.NoteTags.TryGetValue(Key(noteId), out var tagIds)) return [];
        return tagIds
            .Select(id => ledger.Tags.GetValueOrDefault(Key(id)))
            .Where(tag => tag is not null && tag.DeletedAt is null)
            .Select(tag => new NativeNoteTagSummaryDto(tag!.TagId, tag.Name))
            .OrderBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tag => tag.TagId)
            .ToArray();
    }

    private static NativeNoteTagDto DescribeTag(Ledger ledger, StoredTag tag) =>
        new(tag.TagId, tag.Name, NoteCount(ledger, tag.TagId), tag.CreatedAt, tag.UpdatedAt,
            RecycledNoteCount(ledger, tag.TagId));

    private static string TagMergePreviewToken(Ledger ledger, StoredTag source, StoredTag target)
    {
        var canonical = new StringBuilder()
            .Append(source.TagId.ToString("D")).Append('|')
            .Append(target.TagId.ToString("D")).Append('|')
            .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(source.Name))).Append('|')
            .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(target.Name))).Append('\n');
        foreach (var tagId in new[] { source.TagId, target.TagId })
        {
            canonical.Append(tagId.ToString("D")).Append(':');
            foreach (var noteId in ledger.NoteTags
                         .Where(pair => pair.Value.Contains(tagId))
                         .Select(pair => Guid.ParseExact(pair.Key, "D"))
                         .OrderBy(id => id))
            {
                canonical.Append(noteId.ToString("D")).Append(':')
                    .Append(IsRecycled(ledger, noteId)
                        || IsInDeletedFolder(ledger, noteId) ? 'R' : 'A').Append(',');
            }
            canonical.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))
            .ToLowerInvariant();
    }

    private static int NoteCount(Ledger ledger, Guid tagId) =>
        ledger.NoteTags.Values.Count(ids => ids.Contains(tagId));

    private static StoredTag? FindActiveTag(Ledger ledger, string name) =>
        ledger.Tags.Values.FirstOrDefault(tag => tag.DeletedAt is null &&
            string.Equals(tag.Name, name, StringComparison.OrdinalIgnoreCase));

    private static StoredTag CreateTag(Ledger ledger, string name, DateTimeOffset now)
    {
        var tagId = Guid.NewGuid();
        while (ledger.Tags.ContainsKey(Key(tagId))) tagId = Guid.NewGuid();
        return new StoredTag(tagId, name, now, now);
    }

    private static void ReplaceNoteTags(Ledger ledger, Guid noteId, IEnumerable<Guid> tagIds)
    {
        var distinct = tagIds.Distinct().ToArray();
        if (distinct.Length == 0) ledger.NoteTags.Remove(Key(noteId));
        else ledger.NoteTags[Key(noteId)] = distinct;
    }

    private static void RemoveNoteTag(Ledger ledger, Guid noteId, Guid tagId)
    {
        if (!ledger.NoteTags.TryGetValue(Key(noteId), out var tagIds)) return;
        var remaining = tagIds.Where(id => id != tagId).ToArray();
        if (remaining.Length == 0) ledger.NoteTags.Remove(Key(noteId));
        else ledger.NoteTags[Key(noteId)] = remaining;
    }

    private static bool NoteExists(Ledger ledger, Guid noteId) =>
        !ledger.PurgedNoteIds.Contains(noteId) &&
        ledger.Versions.Values.Any(version => version.NoteId == noteId &&
            version.Phase is "Uploaded" or "Conflict");

    private static string NormalizeTagName(string? value)
    {
        var name = (value ?? string.Empty).Trim();
        if (name.Length == 0) throw Invalid("标签名称不能为空");
        if (name.Length > MaxTagNameLength)
            throw Invalid($"标签名称不能超过{MaxTagNameLength}个字符");
        return name;
    }

    private static IReadOnlyList<string> ReadTagNames(string inputJson)
    {
        using var document = JsonDocument.Parse(inputJson);
        if (!document.RootElement.TryGetProperty("note", out var note) ||
            !note.TryGetProperty("tags", out var tags)) return [];
        var values = tags.ValueKind switch
        {
            JsonValueKind.Array => tags.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()),
            JsonValueKind.String => [tags.GetString()],
            _ => []
        };
        return values.Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0 && value.Length <= MaxTagNameLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxNoteTags)
            .ToArray();
    }

    private static void EnsureTagGeneration(DateTimeOffset actual, DateTimeOffset? expected)
    {
        if (expected is { } value && actual.ToUniversalTime() != value.ToUniversalTime())
            throw Conflict("标签状态已变化，请刷新回收站后重试");
    }
}
