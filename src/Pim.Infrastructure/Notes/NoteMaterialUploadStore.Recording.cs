using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    // A network outage is not a stop. Keep each session active until its exact release arrives.
    // Closed entries are tombstones, so a delayed active=true cannot revive a released session.
    private sealed record StoredRecordingLease(Guid NoteId, string? DeviceName);

    public async Task<NativeNoteRecordingLeaseDto> SetRecordingLeaseAsync(Guid userId, Guid noteId,
        SetNativeNoteRecordingLeaseRequest request, CancellationToken ct = default)
    {
        if (request.SessionId == Guid.Empty) throw Invalid("录音会话标识无效");
        var device = request.DeviceName?.Trim();
        if (device is { Length: > 100 } || device?.Any(char.IsControl) == true)
            throw Invalid("录音设备名称无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (ledger.RecordingLeases.TryGetValue(request.SessionId, out var existing))
        {
            if (existing.NoteId != noteId) throw Conflict("该录音会话已绑定其他笔记");
            if (existing.DeviceName is null || request.Active)
                return new(noteId, request.SessionId, existing.DeviceName is not null);
        }
        RequireNote(ledger, noteId);
        if (request.Active)
        {
            RequireActive(ledger, noteId, "开始录音");
            if (IsInDeletedFolder(ledger, noteId)) throw Conflict("笔记所在文件夹正在回收");
        }
        var name = string.IsNullOrEmpty(device) ? "其他设备" : device;
        ledger.RecordingLeases[request.SessionId] = new(noteId, request.Active ? name : null);
        await SaveLedgerAsync(userId, ledger, ct);
        return new(noteId, request.SessionId, request.Active);
    }

    private static string? RecordingDevice(Ledger ledger, Guid noteId) =>
        ledger.RecordingLeases.Values.FirstOrDefault(session =>
            session.NoteId == noteId && session.DeviceName is not null)?.DeviceName;

    private static void RequireRecordingStopped(Ledger ledger, Guid noteId)
    {
        if (RecordingDevice(ledger, noteId) is { } device)
            throw Conflict($"“{device}”正在录音，请在录音设备上停止并保存后再回收");
    }
}
