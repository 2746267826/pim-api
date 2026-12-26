using Pim.Core.Exceptions;
using Pim.Core.Notes;
using System.Text.Json;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    private const int MaxRecordingMarkerTextCharacters = 2_000;

    public async Task<NativeNoteRecordingLeaseDto> SetRecordingLeaseAsync(Guid userId, Guid noteId,
        SetNativeNoteRecordingLeaseRequest request, CancellationToken ct = default)
    {
        if (request.SessionId == Guid.Empty)
            throw Invalid("录音会话标识无效");
        var deviceName = NormalizeDeviceName(request.DeviceName);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (ledger.RecordingLeases.TryGetValue(request.SessionId, out var existing))
        {
            if (existing.NoteId != noteId) throw Conflict("该录音会话已绑定其他笔记");
            if (existing.DeviceName is null || request.Active)
                return new(noteId, request.SessionId, existing.DeviceName is not null, existing.DeviceName);
        }

        RequireNote(ledger, noteId);
        if (request.Active)
        {
            RequireActive(ledger, noteId, "开始录音");
            if (IsInDeletedFolder(ledger, noteId)) throw Conflict("笔记所在文件夹正在回收");
        }

        var activeDevice = request.Active ? deviceName ?? "其他设备" : null;
        ledger.RecordingLeases[request.SessionId] = new StoredRecordingLease(noteId, activeDevice);
        await SaveLedgerAsync(userId, ledger, ct);
        return new(noteId, request.SessionId, request.Active, activeDevice);
    }

    private static string? RecordingDevice(Ledger ledger, Guid noteId) =>
        ledger.RecordingLeases.Values.FirstOrDefault(session =>
            session.NoteId == noteId && session.DeviceName is not null)?.DeviceName;

    private static void RequireRecordingStopped(Ledger ledger, Guid noteId)
    {
        if (RecordingDevice(ledger, noteId) is { } device)
            throw Conflict($"“{device}”正在录音，请在录音设备上停止并保存后再回收");
    }

    public async Task<NativeNoteRecordingMarkersDto> GetRecordingMarkersAsync(Guid userId,
        Guid noteId, Guid recordingId, CancellationToken ct = default)
    {
        if (recordingId == Guid.Empty) throw Invalid("录音标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireActive(ledger, noteId, "读取录音标记");
        var state = await LoadRecordingStateAsync(userId, ct);
        await ImportRecordingMarkersFromCurrentMaterialAsync(userId, ledger, noteId, recordingId,
            state, ct);
        return DescribeMarkers(noteId, recordingId, MarkersFor(state, noteId, recordingId));
    }

    public async Task<IReadOnlyList<NativeNoteRecordingMarkerDto>> ListRecordingMarkersAsync(
        Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireActive(ledger, noteId, "读取录音标记");
        var state = await LoadRecordingStateAsync(userId, ct);
        return state.Markers.Values.Where(marker => marker.NoteId == noteId)
            .OrderBy(marker => marker.OffsetSamples)
            .ThenBy(marker => marker.CreatedAt)
            .ThenBy(marker => marker.Id)
            .Select(Describe)
            .ToArray();
    }

    private async Task SynchronizeRecordingMarkersFromMaterialAsync(Guid userId, Ledger ledger,
        Guid noteId, string inputJson, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(inputJson);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings) ||
            recordings.ValueKind != JsonValueKind.Array)
            return;

        var state = await LoadRecordingStateAsync(userId, ct);
        var changed = false;
        foreach (var recording in recordings.EnumerateArray())
        {
            if (!recording.TryGetProperty("id", out var recordingIdElement) ||
                !Guid.TryParseExact(recordingIdElement.GetString(), "D", out var recordingId) ||
                !recording.TryGetProperty("chunks", out var chunks) || chunks.ValueKind != JsonValueKind.Array)
                continue;
            long totalSamples = 0;
            foreach (var chunk in chunks.EnumerateArray())
                totalSamples = checked(totalSamples + chunk.GetProperty("samples").GetInt64());

            var recordingKey = KnownRecordingKey(noteId, recordingId);
            await ImportRecordingMarkersFromCurrentMaterialAsync(userId, ledger, noteId, recordingId,
                state, ct);
            var existing = MarkersFor(state, noteId, recordingId);
            if (existing.Any(marker => marker.OffsetSamples > totalSamples))
                throw Conflict("录音标记位置超过已保存录音的有效样本总数，请在客户端修正后重试");
            if (!recording.TryGetProperty("markers", out var markers) ||
                markers.ValueKind == JsonValueKind.Null)
            {
                if (state.KnownRecordings.Add(recordingKey)) changed = true;
                continue;
            }
            if (markers.ValueKind != JsonValueKind.Array) throw Invalid("录音标记列表格式无效");
            var wasKnown = state.KnownRecordings.Contains(recordingKey);

            var materialMarkers = new Dictionary<string, StoredRecordingMarker>(StringComparer.Ordinal);
            foreach (var marker in markers.EnumerateArray())
            {
                var markerId = Guid.ParseExact(marker.GetProperty("id").GetString()!, "D");
                var key = MarkerKey(markerId);
                var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(marker.GetProperty("createdAtMillis").GetInt64());
                var updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(marker.GetProperty("updatedAtMillis").GetInt64());
                materialMarkers.Add(key, new StoredRecordingMarker(markerId, noteId, recordingId,
                    marker.GetProperty("offsetSamples").GetInt64(),
                    NormalizeMarkerText(marker.GetProperty("text").GetString()), createdAt, updatedAt));
            }

            if ((wasKnown || existing.Count > 0) && (existing.Count != materialMarkers.Count ||
                existing.Any(marker => !materialMarkers.TryGetValue(MarkerKey(marker.Id), out var materialMarker) ||
                    marker.OffsetSamples != materialMarker.OffsetSamples ||
                    !string.Equals(marker.Text, materialMarker.Text, StringComparison.Ordinal) ||
                    marker.CreatedAt.ToUnixTimeMilliseconds() != materialMarker.CreatedAt.ToUnixTimeMilliseconds() ||
                    marker.UpdatedAt.ToUnixTimeMilliseconds() != materialMarker.UpdatedAt.ToUnixTimeMilliseconds())))
                throw Conflict("材料中的录音标记与服务器记录不一致，请刷新录音标记后重试");

            if (state.KnownRecordings.Add(recordingKey)) changed = true;
            if (wasKnown || existing.Count > 0) continue;

            foreach (var materialMarker in materialMarkers)
            {
                if (state.Markers.TryGetValue(materialMarker.Key, out var current))
                {
                    if (current != materialMarker.Value)
                        throw Conflict("录音标记标识已用于其他内容，请刷新后重试");
                    continue;
                }
                state.Markers.Add(materialMarker.Key, materialMarker.Value);
                changed = true;
            }
        }

        if (changed) await SaveRecordingStateAsync(userId, state, ct);
    }

    private async Task<long?> TryGetFinalizedRecordingSamplesAsync(Guid userId, Ledger ledger,
        Guid noteId, Guid recordingId, CancellationToken ct)
    {
        var currentVersionId = Current(ledger, noteId);
        if (currentVersionId is not { } versionId) return null;
        var request = await RequestAsync(userId, versionId, ct);
        using var document = JsonDocument.Parse(request.InputJson);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings) ||
            recordings.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var recording in recordings.EnumerateArray())
        {
            if (!recording.TryGetProperty("id", out var id) ||
                !Guid.TryParseExact(id.GetString(), "D", out var candidate) || candidate != recordingId ||
                !recording.TryGetProperty("chunks", out var chunks) || chunks.ValueKind != JsonValueKind.Array)
                continue;
            long total = 0;
            foreach (var chunk in chunks.EnumerateArray())
                total = checked(total + chunk.GetProperty("samples").GetInt64());
            return total;
        }
        return null;
    }

    private async Task ImportRecordingMarkersFromCurrentMaterialAsync(Guid userId, Ledger ledger,
        Guid noteId, Guid recordingId, RecordingState state, CancellationToken ct)
    {
        var recordingKey = KnownRecordingKey(noteId, recordingId);
        if (state.KnownRecordings.Contains(recordingKey)) return;
        var currentVersionId = Current(ledger, noteId);
        if (currentVersionId is not { } versionId) return;
        var request = await RequestAsync(userId, versionId, ct);
        using var document = JsonDocument.Parse(request.InputJson);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings) ||
            recordings.ValueKind != JsonValueKind.Array)
            return;

        foreach (var recording in recordings.EnumerateArray())
        {
            if (!recording.TryGetProperty("id", out var id) ||
                !Guid.TryParseExact(id.GetString(), "D", out var candidate) || candidate != recordingId)
                continue;
            state.KnownRecordings.Add(recordingKey);
            if (recording.TryGetProperty("markers", out var markers) && markers.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in markers.EnumerateArray())
                {
                    var markerId = Guid.ParseExact(item.GetProperty("id").GetString()!, "D");
                    var marker = new StoredRecordingMarker(markerId, noteId, recordingId,
                        item.GetProperty("offsetSamples").GetInt64(),
                        NormalizeMarkerText(item.GetProperty("text").GetString()),
                        DateTimeOffset.FromUnixTimeMilliseconds(item.GetProperty("createdAtMillis").GetInt64()),
                        DateTimeOffset.FromUnixTimeMilliseconds(item.GetProperty("updatedAtMillis").GetInt64()));
                    var markerKey = MarkerKey(markerId);
                    if (state.Markers.TryGetValue(markerKey, out var existing) && existing != marker)
                        throw Conflict("录音标记标识已用于其他内容，请刷新后重试");
                    state.Markers.TryAdd(markerKey, marker);
                }
            }
            await SaveRecordingStateAsync(userId, state, ct);
            return;
        }
    }

    public async Task<NativeNoteRecordingMarkerDto> CreateRecordingMarkerAsync(Guid userId,
        Guid noteId, Guid recordingId, CreateNativeNoteRecordingMarkerRequest request,
        CancellationToken ct = default)
    {
        if (recordingId == Guid.Empty || request.SessionId == Guid.Empty ||
            request.SessionId != recordingId || request.OffsetSamples < 0)
            throw Invalid("录音会话或标记样本位置无效");
        var text = NormalizeMarkerText(request.Text);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireActive(ledger, noteId, "创建录音标记");
        var state = await LoadRecordingStateAsync(userId, ct);
        if (!ledger.RecordingLeases.TryGetValue(request.SessionId, out var active) ||
            active.NoteId != noteId || active.DeviceName is null)
            throw Conflict("录音会话已失效，请恢复连接后重试");
        var finalizedSamples = await TryGetFinalizedRecordingSamplesAsync(userId, ledger, noteId,
            recordingId, ct);
        if (finalizedSamples is { } samples && request.OffsetSamples > samples)
            throw Conflict("标记位置超过已保存录音的有效样本总数");
        var now = UtcNowMilliseconds();
        var marker = new StoredRecordingMarker(Guid.NewGuid(), noteId, recordingId,
            request.OffsetSamples, text, now, now);
        state.Markers[MarkerKey(marker.Id)] = marker;
        state.KnownRecordings.Add(KnownRecordingKey(noteId, recordingId));
        await SaveRecordingStateAsync(userId, state, ct);
        return Describe(marker);
    }

    public async Task<NativeNoteRecordingMarkerDto> UpdateRecordingMarkerAsync(Guid userId,
        Guid noteId, Guid recordingId, Guid markerId, UpdateNativeNoteRecordingMarkerRequest request,
        CancellationToken ct = default)
    {
        if (recordingId == Guid.Empty || markerId == Guid.Empty)
            throw Invalid("录音或标记标识无效");
        var text = NormalizeMarkerText(request.Text);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireActive(ledger, noteId, "修改录音标记");
        var state = await LoadRecordingStateAsync(userId, ct);
        var key = MarkerKey(markerId);
        if (!state.Markers.TryGetValue(key, out var marker) ||
            marker.NoteId != noteId || marker.RecordingId != recordingId)
            throw new DomainException(40401, "录音标记不存在");
        if (!string.Equals(marker.Text, text, StringComparison.Ordinal))
        {
            state.Markers[key] = marker with { Text = text, UpdatedAt = UtcNowMilliseconds() };
            await SaveRecordingStateAsync(userId, state, ct);
        }
        return Describe(state.Markers[key]);
    }

    public async Task<NativeNoteRecordingMarkerDto> DeleteRecordingMarkerAsync(Guid userId,
        Guid noteId, Guid recordingId, Guid markerId, CancellationToken ct = default)
    {
        if (recordingId == Guid.Empty || markerId == Guid.Empty)
            throw Invalid("录音或标记标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireActive(ledger, noteId, "删除录音标记");
        var state = await LoadRecordingStateAsync(userId, ct);
        var key = MarkerKey(markerId);
        if (!state.Markers.TryGetValue(key, out var marker) ||
            marker.NoteId != noteId || marker.RecordingId != recordingId)
            throw new DomainException(40401, "录音标记不存在");
        state.Markers.Remove(key);
        await SaveRecordingStateAsync(userId, state, ct);
        return Describe(marker);
    }

    private async Task<RecordingState> LoadRecordingStateAsync(Guid userId, CancellationToken ct)
    {
        var path = RecordingStatePath(userId);
        return File.Exists(path) ? await ReadAsync<RecordingState>(path, ct) : new RecordingState();
    }

    private Task SaveRecordingStateAsync(Guid userId, RecordingState state, CancellationToken ct) =>
        WriteAsync(RecordingStatePath(userId), state, ct);

    private string RecordingStatePath(Guid userId) =>
        Path.Combine(UserFolder(userId), "recording-state.json");

    private static IReadOnlyList<StoredRecordingMarker> MarkersFor(RecordingState state,
        Guid noteId, Guid recordingId) => state.Markers.Values
        .Where(marker => marker.NoteId == noteId && marker.RecordingId == recordingId)
        .OrderBy(marker => marker.OffsetSamples)
        .ThenBy(marker => marker.CreatedAt)
        .ThenBy(marker => marker.Id)
        .ToArray();

    private static NativeNoteRecordingMarkersDto DescribeMarkers(Guid noteId, Guid recordingId,
        IReadOnlyList<StoredRecordingMarker> markers) => new(noteId, recordingId,
            NoteAsrPlan.SampleRate, markers.Select(Describe).ToArray());

    private static NativeNoteRecordingMarkerDto Describe(StoredRecordingMarker marker) =>
        new(marker.Id, marker.NoteId, marker.RecordingId, marker.OffsetSamples, marker.Text,
            marker.CreatedAt.ToUnixTimeMilliseconds(), marker.UpdatedAt.ToUnixTimeMilliseconds());

    private DateTimeOffset UtcNowMilliseconds() =>
        DateTimeOffset.FromUnixTimeMilliseconds(_clock.GetUtcNow().ToUnixTimeMilliseconds());

    private static string NormalizeMarkerText(string? value)
    {
        var text = value ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxRecordingMarkerTextCharacters ||
            text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
            throw Invalid("标记文字不能为空，且不能超过2,000个字符");
        return text;
    }

    private static string? NormalizeDeviceName(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        if (name.Length > 128 || name.Any(char.IsControl)) throw Invalid("设备名称无效");
        return name;
    }

    private static string MarkerKey(Guid id) => Key(id);

    private static string KnownRecordingKey(Guid noteId, Guid recordingId) =>
        Key(noteId) + ":" + Key(recordingId);

    private sealed record RecordingState
    {
        public Dictionary<string, StoredRecordingMarker> Markers { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> KnownRecordings { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed record StoredRecordingLease(Guid NoteId, string? DeviceName);

    private sealed record StoredRecordingMarker(Guid Id, Guid NoteId, Guid RecordingId,
        long OffsetSamples, string Text, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
}
