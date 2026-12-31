namespace Pim.Core.Ai;

/// <summary>
/// Exact fixed-material audio slice admitted to a generation call. Identity fields are
/// server-derived from the immutable material manifest; callers never provide paths or tokens.
/// </summary>
public sealed record AiAudioContextInput(
    string Name,
    string ContentType,
    string SourceSha256,
    string Sha256,
    long SizeBytes,
    Guid OwnerId,
    Guid NoteId,
    Guid SourceVersionId,
    Guid RecordingId,
    int RecordingSegment,
    int ChunkIndex,
    int FileIndex,
    long SourceOffsetSamples,
    long Samples,
    string SourcePath,
    byte[] Bytes,
    long RecordingOffsetSamples = 0,
    long TimelineOffsetSamples = 0,
    IReadOnlyList<Pim.Core.Notes.NoteAsrSourceSpanDto>? SourceSpans = null)
{
    public string AudioFormat => ContentType switch
    {
        "audio/wav" => "wav",
        "audio/ogg" => "ogg",
        "audio/mpeg" => "mp3",
        "audio/flac" => "flac",
        "audio/mp4" => "m4a",
        _ => throw new InvalidOperationException("Audio context content type is unsupported")
    };

    public override string ToString() =>
        $"AiAudioContextInput {{ Name = {Name}, OwnerId = {OwnerId}, NoteId = {NoteId}, " +
        $"SourceVersionId = {SourceVersionId}, RecordingId = {RecordingId}, " +
        $"Samples = {Samples}, SourceSha256 = {SourceSha256}, Sha256 = {Sha256}, Data = [audio] }}";
}
