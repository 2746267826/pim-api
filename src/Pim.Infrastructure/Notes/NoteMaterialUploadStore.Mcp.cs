using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal sealed record NativeNoteMcpPublication(
    Guid? ExpectedRevision,
    Guid? ExpectedCurrentVersionId,
    bool SetFolder,
    Guid? FolderId,
    bool SetTags,
    IReadOnlyList<string>? Tags);

public sealed partial class NoteMaterialUploadStore
{
    internal Task<NoteMaterialUploadDto> CompleteMcpPackageAsync(Guid userId, Guid versionId,
        Guid? expectedRevision, Guid? expectedCurrentVersionId, CancellationToken ct)
        => CompleteCoreAsync(userId, versionId, makeCurrent: true,
            new NativeNoteMcpPublication(expectedRevision, expectedCurrentVersionId,
                SetFolder: false, FolderId: null, SetTags: false, Tags: null), ct);

    public async Task<NativeNoteFolderAssignmentDto> GetNoteFolderAsync(Guid userId,
        Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireNote(ledger, noteId);
        var folderId = NoteFolderId(ledger, noteId);
        return new NativeNoteFolderAssignmentDto(noteId, folderId,
            FolderPath(ledger, folderId));
    }

    public async Task<bool> DiscardConflictCandidateAsync(Guid userId, Guid noteId,
        Guid versionId, Guid expectedRevision, Guid expectedCurrentVersionId,
        CancellationToken ct = default)
    {
        if (expectedRevision == Guid.Empty || expectedCurrentVersionId == Guid.Empty)
            throw new DomainException(40001, "冲突清理需要笔记 revision 和当前版本基线");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "清理冲突候选");
        if (RevisionOf(ledger, noteId) != expectedRevision ||
            Current(ledger, noteId) != expectedCurrentVersionId)
            throw new DomainException(40901, "笔记或当前版本已变化，请刷新冲突列表后重试");
        if (!ledger.Versions.TryGetValue(Key(versionId), out var entry) ||
            entry.NoteId != noteId)
            throw new DomainException(40401, "冲突候选不存在或不属于当前笔记");
        if (Current(ledger, noteId) == versionId)
            throw new DomainException(40901, "当前材料版本不能作为冲突候选清理");
        if (entry.Phase != "Conflict" && !entry.HasConflict)
            throw new DomainException(40901, "只能清理明确标记的冲突候选");

        ledger.Versions.Remove(Key(versionId));
        ledger.Deletions.Add(Key(versionId));
        await SaveLedgerAsync(userId, ledger, ct);
        await PurgeAsync(userId, ledger, ct);
        return true;
    }

    private bool CanPublishMcpEdit(Ledger ledger, Guid noteId, Guid versionId,
        NativeNoteMcpPublication publication)
    {
        var currentVersionId = Current(ledger, noteId);
        if (currentVersionId != publication.ExpectedCurrentVersionId)
            return false;

        var hasOtherVersion = ledger.Versions.Any(item => item.Value.NoteId == noteId &&
            item.Key != Key(versionId) && item.Value.Phase is "Uploaded" or "Conflict");
        if (publication.ExpectedRevision is null)
            return currentVersionId is null && !hasOtherVersion && !ledger.Notes.ContainsKey(Key(noteId));

        return currentVersionId is not null &&
            RevisionOf(ledger, noteId, versionId) == publication.ExpectedRevision;
    }

    private void ApplyMcpEdit(Ledger ledger, BeginNoteMaterialUploadRequest request,
        NativeNoteMcpPublication publication)
    {
        if (publication.SetFolder)
        {
            if (publication.FolderId is { } folderId && !ledger.Folders.ContainsKey(Key(folderId)))
                throw new DomainException(40401, "目标目录不存在");
            ledger.NoteFolders[Key(request.NoteId)] = publication.FolderId ?? Guid.Empty;
        }

        if (!publication.SetTags)
        {
            ApplyGeneratedTags(ledger, request.NoteId, request.InputJson);
            return;
        }

        var names = (publication.Tags ?? [])
            .Select(name => (name ?? string.Empty).Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (names.Length > 50 || names.Any(name => name.Length > 100))
            throw new DomainException(40001, "标签最多50个，每个名称不能超过100个字符");

        var now = _clock.GetUtcNow();
        var tagIds = names.Select(name =>
        {
            var existing = FindActiveTag(ledger, name);
            if (existing is not null) return existing.TagId;
            var created = CreateTag(ledger, name, now);
            ledger.Tags.Add(Key(created.TagId), created);
            return created.TagId;
        }).ToArray();
        ReplaceNoteTags(ledger, request.NoteId, tagIds);

        var noteKey = Key(request.NoteId);
        ledger.ManualTagAssignments.Add(noteKey);
        ledger.ManualTagAssignmentFingerprints[noteKey] = ReadMetadata(request.InputJson).ContentFingerprint;
    }
}
