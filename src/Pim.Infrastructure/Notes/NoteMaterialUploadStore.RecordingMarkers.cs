using Pim.Core.Exceptions;
using Pim.Core.Notes;
using System.Text.Json;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    private const int MaxRecordingMarkerTextCharacters = 2_000;

    public async Task<NativeNoteRecordingMarkersDto> GetRecordingMarkersAsync(Guid userId,
        Guid noteId, Guid recordingId, CancellationToken ct = default)
    {
        if (recordingId == Guid.Empty) throw Invalid("录音标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        RequireActive(ledger, noteId, "读取录音标记");
        var state = await LoadRecordingStateAsync(userId, ct);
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

    private async Task SynchronizeRecordingMarkersFromMaterialAsync(Guid userId, Guid noteId,
        string inputJson, CancellationToken ct)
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

            if (!recording.TryGetProperty("markers", out var markers) ||
                markers.ValueKind == JsonValueKind.Null)
            {
                // Older material may not carry markers. Its absence says nothing about the
                // authoritative online collection, so never clear or recreate that collection.
                continue;
            }
            if (markers.ValueKind != JsonValueKind.Array) throw Invalid("录音标记列表格式无效");

            var existing = MarkersFor(state, noteId, recordingId);
            var recordingKey = RecordingMarkerScopeKey(noteId, recordingId);
            if (existing.Any(marker => marker.OffsetSamples > totalSamples))
                throw Conflict("录音标记位置超过已保存录音的有效样本总数，请在客户端修正后重试");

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

            var recordingIsKnown = state.KnownRecordings.Contains(recordingKey) || existing.Length > 0;
            if (recordingIsKnown && (existing.Length != materialMarkers.Count ||
                existing.Any(marker => !materialMarkers.TryGetValue(MarkerKey(marker.Id), out var materialMarker) ||
                    marker.OffsetSamples != materialMarker.OffsetSamples ||
                    !string.Equals(marker.Text, materialMarker.Text, StringComparison.Ordinal) ||
                    marker.CreatedAt.ToUnixTimeMilliseconds() != materialMarker.CreatedAt.ToUnixTimeMilliseconds() ||
                    marker.UpdatedAt.ToUnixTimeMilliseconds() != materialMarker.UpdatedAt.ToUnixTimeMilliseconds())))
                throw Conflict("材料中的录音标记与服务器记录不一致，请刷新录音标记后重试");

            if (recordingIsKnown) continue;
            state.KnownRecordings.Add(recordingKey);
            changed = true;
            foreach (var materialMarker in materialMarkers)
                if (state.Markers.TryAdd(materialMarker.Key, materialMarker.Value)) changed = true;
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
        var now = _clock.GetUtcNow();
        var marker = new StoredRecordingMarker(Guid.NewGuid(), noteId, recordingId,
            request.OffsetSamples, text, now, now);
        state.KnownRecordings.Add(RecordingMarkerScopeKey(noteId, recordingId));
        state.Markers[MarkerKey(marker.Id)] = marker;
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
            state.Markers[key] = marker with { Text = text, UpdatedAt = _clock.GetUtcNow() };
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
        state.KnownRecordings.Add(RecordingMarkerScopeKey(noteId, recordingId));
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

    private static string NormalizeMarkerText(string? value)
    {
        var text = value ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxRecordingMarkerTextCharacters ||
            text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
            throw Invalid("标记文字不能为空，且不能超过2,000个字符");
        return text;
    }

    private static string MarkerKey(Guid id) => Key(id);

    private static string RecordingMarkerScopeKey(Guid noteId, Guid recordingId) =>
        $"{Key(noteId)}|{Key(recordingId)}";

    private sealed record RecordingState
    {
        public Dictionary<string, StoredRecordingMarker> Markers { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> KnownRecordings { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed record StoredRecordingMarker(Guid Id, Guid NoteId, Guid RecordingId,
        long OffsetSamples, string Text, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
}
