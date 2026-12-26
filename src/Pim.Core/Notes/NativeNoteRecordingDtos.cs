using System.Text.Json.Serialization;

namespace Pim.Core.Notes;

public sealed record SetNativeNoteRecordingLeaseRequest(
    Guid SessionId,
    [property: JsonRequired] bool Active,
    string? DeviceName = null);

public sealed record NativeNoteRecordingLeaseDto(
    Guid NoteId,
    Guid SessionId,
    bool Active,
    string? DeviceName = null);

public sealed record CreateNativeNoteRecordingMarkerRequest(
    Guid SessionId,
    long OffsetSamples,
    string Text);

public sealed record UpdateNativeNoteRecordingMarkerRequest(string Text);

public sealed record NativeNoteRecordingMarkerDto(
    Guid Id,
    Guid NoteId,
    Guid RecordingId,
    long OffsetSamples,
    string Text,
    long CreatedAtMillis,
    long UpdatedAtMillis);

public sealed record NativeNoteRecordingMarkersDto(
    Guid NoteId,
    Guid RecordingId,
    int SampleRateHz,
    IReadOnlyList<NativeNoteRecordingMarkerDto> Items);
