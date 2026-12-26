using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    public async Task<NoteOrganizationPreferencesDto> GetOrganizationPreferencesAsync(
        Guid userId, Guid noteId, CancellationToken ct = default)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "读取整理方式");
        _ = Current(ledger, noteId)
            ?? throw new DomainException(40401, "当前完整笔记不存在");
        return ledger.OrganizationPreferences.TryGetValue(Key(noteId), out var stored)
            ? new(stored.Revision, stored.Mode, stored.Instruction)
            : new(Guid.Empty, NoteOrganizationMode.Auto, string.Empty);
    }

    public async Task<NoteOrganizationPreferencesDto> SaveOrganizationPreferencesAsync(
        Guid userId, Guid noteId, SaveNoteOrganizationPreferencesRequest request,
        CancellationToken ct = default)
    {
        if (noteId == Guid.Empty || !Enum.IsDefined(request.Mode) ||
            request.Instruction is null || request.Instruction.Length > 20000 ||
            request.Instruction.Any(value => char.IsControl(value) &&
                value != (char)13 && value != (char)10 && value != (char)9))
            throw new DomainException(40001, "整理方式或补充要求无效");

        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "保存整理方式");
        _ = Current(ledger, noteId)
            ?? throw new DomainException(40401, "当前完整笔记不存在");
        if (IsInDeletedFolder(ledger, noteId))
            throw new DomainException(40901, "笔记所在文件夹正在回收，请稍后再保存整理方式");
        var noteKey = Key(noteId);
        var current = ledger.OrganizationPreferences.GetValueOrDefault(noteKey);
        if ((current?.Revision ?? Guid.Empty) != request.ExpectedRevision)
            throw new DomainException(40901, "整理方式已在另一端更新，请刷新后重试");

        var updated = new StoredOrganizationPreferences(
            Guid.NewGuid(), request.Mode, request.Instruction);
        ledger.OrganizationPreferences[noteKey] = updated;
        await SaveLedgerAsync(userId, ledger, ct);
        return new(updated.Revision, updated.Mode, updated.Instruction);
    }

    private sealed record StoredOrganizationPreferences(
        Guid Revision, NoteOrganizationMode Mode, string Instruction);
}
