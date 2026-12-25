using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal static class NoteAsrPlan
{
    internal const int SampleRate = 16_000;
    internal const string ProviderAudioFormat = "wav";
    // New ASR plans use one-minute logical ranges. Samples, not rounded milliseconds, define coverage.
    internal const int SamplesPerCall = SampleRate * 60;
    // Legacy task files may retain their original wider range, but every read remains bounded.
    internal const int MaxSamplesPerSlice = SampleRate * 10 * 60;
    // Tasks persisted before the budget existed have no SamplesPerCall; their plan used one-minute steps.
    internal static int BudgetOrDefault(int samplesPerCall) =>
        samplesPerCall > 0 ? samplesPerCall : SamplesPerCall;
    internal static List<NoteAsrStep> Build(NoteMaterialVersionDto version, int samplesPerCall = SamplesPerCall)
    {
        if (version.Upload.Phase == "Uploading") throw new DomainException(40901, "请先上传完整固定材料，再开始转写");
        if (samplesPerCall is <= 0 or > MaxSamplesPerSlice)
            throw new DomainException(40001, "ASR单次音频预算无效");
        using var doc = JsonDocument.Parse(version.InputJson);
        var files = version.Upload.Files.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var steps = new List<NoteAsrStep>();
        long timeline = 0;
        foreach (var recording in doc.RootElement.GetProperty("recordings").EnumerateArray())
        {
            var recordingId = recording.GetProperty("id").GetGuid();
            var recordingSchemaVersion = recording.TryGetProperty("schemaVersion", out var schemaVersion)
                ? schemaVersion.GetInt32()
                : 1;
            long position = 0;
            long pendingSamples = 0;
            var pendingSources = new List<NoteAsrSourceSlice>();
            foreach (var chunk in recording.GetProperty("chunks").EnumerateArray())
            {
                var segment = chunk.GetProperty("segment").GetInt32();
                var index = chunk.GetProperty("index").GetInt32();
                var count = chunk.GetProperty("samples").GetInt64();
                var format = NoteAudioFormats.Parse(chunk);
                var requiresSourceAudit = recordingSchemaVersion == 2 && format == NoteAudioFormat.Opus;
                var file = files[NoteAudioFormats.Path(recordingId, segment, index, format)];
                long sourceOffset = 0;
                while (sourceOffset < count)
                {
                    var take = Math.Min(samplesPerCall - pendingSamples, count - sourceOffset);
                    pendingSources.Add(new(file.Index, file.Path, file.Sha256, format, segment, index,
                        sourceOffset, pendingSamples, position + sourceOffset,
                        timeline + position + sourceOffset, take, ReadAudioMetadata(chunk),
                        requiresSourceAudit));
                    sourceOffset = checked(sourceOffset + take);
                    pendingSamples = checked(pendingSamples + take);
                    if (pendingSamples == samplesPerCall) CommitStep();
                }
                position = checked(position + count);
            }
            if (pendingSamples > 0) CommitStep();
            timeline = checked(timeline + position);

            void CommitStep()
            {
                if (steps.Count >= 5_000)
                    throw new DomainException(41301, "本次转写超过5000片，请按材料版本分批处理；原录音保留");
                var first = pendingSources[0];
                steps.Add(new()
                {
                    Index = steps.Count,
                    ExecutionEpoch = Guid.NewGuid(),
                    RecordingId = recordingId,
                    RecordingSegment = first.RecordingSegment,
                    ChunkIndex = first.ChunkIndex,
                    FileIndex = first.FileIndex,
                    Path = first.Path,
                    Sha256 = first.Sha256,
                    SourceOffset = first.SourceOffset,
                    RecordingOffset = first.RecordingOffset,
                    TimelineOffset = first.TimelineOffset,
                    Samples = pendingSamples,
                    Sources = pendingSources.ToList(),
                    Attempts = [new()]
                });
                pendingSources.Clear();
                pendingSamples = 0;
            }
        }
        if (steps.Count == 0) throw new DomainException(40001, "本版本没有可转写的录音");
        return steps;
    }

    internal static List<NoteAsrStep> BuildLegacyPerPhysicalFile(NoteMaterialVersionDto version,
        int samplesPerCall)
    {
        if (version.Upload.Phase == "Uploading")
            throw new DomainException(40901, "请先上传完整固定材料，再开始转写");
        if (samplesPerCall is <= 0 or > MaxSamplesPerSlice)
            throw new DomainException(40001, "ASR单次音频预算无效");
        using var doc = JsonDocument.Parse(version.InputJson);
        var files = version.Upload.Files.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var steps = new List<NoteAsrStep>();
        long timeline = 0;
        foreach (var recording in doc.RootElement.GetProperty("recordings").EnumerateArray())
        {
            var recordingId = recording.GetProperty("id").GetGuid();
            long position = 0;
            foreach (var chunk in recording.GetProperty("chunks").EnumerateArray())
            {
                var segment = chunk.GetProperty("segment").GetInt32();
                var index = chunk.GetProperty("index").GetInt32();
                var count = chunk.GetProperty("samples").GetInt64();
                var format = NoteAudioFormats.Parse(chunk);
                var file = files[NoteAudioFormats.Path(recordingId, segment, index, format)];
                for (long offset = 0; offset < count; offset += samplesPerCall)
                {
                    if (steps.Count >= 5_000)
                        throw new DomainException(41301,
                            "本次转写超过5000片，请按材料版本分批处理；原录音保留");
                    steps.Add(new()
                    {
                        Index = steps.Count,
                        ExecutionEpoch = Guid.NewGuid(),
                        RecordingId = recordingId,
                        RecordingSegment = segment,
                        ChunkIndex = index,
                        FileIndex = file.Index,
                        Path = file.Path,
                        Sha256 = file.Sha256,
                        SourceOffset = offset,
                        RecordingOffset = checked(position + offset),
                        TimelineOffset = checked(timeline + position + offset),
                        Samples = Math.Min(samplesPerCall, count - offset),
                        Attempts = [new()]
                    });
                }
                position = checked(position + count);
            }
            timeline = checked(timeline + position);
        }
        if (steps.Count == 0) throw new DomainException(40001, "本版本没有可转写的录音");
        return steps;
    }

    internal static List<NoteAsrStep> BuildPersistedPlan(NoteMaterialVersionDto version,
        NoteAsrState state)
    {
        var samplesPerCall = BudgetOrDefault(state.SamplesPerCall);
        return state.Steps.Count > 0 && state.Steps.All(step => step.Sources.Count == 0)
            ? BuildLegacyPerPhysicalFile(version, samplesPerCall)
            : Build(version, samplesPerCall);
    }

    internal static IReadOnlyList<NoteAsrSourceSlice> SourcesOrLegacy(NoteAsrStep step) =>
        step.Sources.Count > 0
            ? step.Sources
            : [new(step.FileIndex, step.Path, step.Sha256, LegacyFormat(step.Path),
                step.RecordingSegment, step.ChunkIndex, step.SourceOffset, 0,
                step.RecordingOffset, step.TimelineOffset, step.Samples, null)];

    internal static bool RequiresSourceAudit(NoteAsrStep step) =>
        step.Sources.Any(source => source.RequiresSourceAudit ||
            source.Format == NoteAudioFormat.Opus && source.AudioMetadata is not null);

    internal static bool HasCompleteSourceAuditMetadata(NoteAsrStep step) =>
        step.Sources.All(source => !source.RequiresSourceAudit ||
            source.Format == NoteAudioFormat.Opus && source.AudioMetadata is not null);

    internal static bool SameSources(NoteAsrStep left, NoteAsrStep right) =>
        SourcesOrLegacy(left).SequenceEqual(SourcesOrLegacy(right));

    internal static IReadOnlyList<NoteAsrSourceSlice> SourceSlicesFor(
        IReadOnlyList<NoteAsrSourceSpanDto> sourceSpans) => sourceSpans.Select(span =>
    {
        var format = span.SourceFormat switch
        {
            "opus" => NoteAudioFormat.Opus,
            "wav" => NoteAudioFormat.Wav,
            _ => throw new DomainException(40001, "ASR 来源音频格式无效")
        };
        NoteRecordingAudioMetadata? metadata = null;
        if (span.Codec is { } codec && span.Container is { } container &&
            span.SampleRateHz is { } sampleRate && span.Channels is { } channels &&
            span.BitrateBps is { } bitrate && span.EncoderVersion is { } encoderVersion &&
            span.PreSkip48kSamples is { } preSkip &&
            span.GranulePosition48kSamples is { } granule &&
            span.TailPadding48kSamples is { } tailPadding)
            metadata = new(codec, container, sampleRate, channels, bitrate, encoderVersion,
                checked(span.RecordingOffsetSamples - span.SourceOffsetSamples), preSkip, granule,
                tailPadding, span.SourceSha256);
        return new NoteAsrSourceSlice(span.SourceFileIndex, span.SourcePath, span.SourceSha256,
            format, span.RecordingSegment, span.ChunkIndex, span.SourceOffsetSamples,
            span.StepOffsetSamples, span.RecordingOffsetSamples, span.TimelineOffsetSamples,
            span.Samples, metadata);
    }).ToArray();

    internal static IReadOnlyList<NoteAsrSourceSpanDto> ToSourceSpans(NoteAsrStep step) =>
        ToSourceSpans(step, 0, step.Samples);

    internal static IReadOnlyList<NoteAsrSourceSpanDto> ToSourceSpans(NoteAsrStep step,
        long offsetSamples, long samples)
    {
        if (offsetSamples < 0 || samples <= 0 || offsetSamples > step.Samples ||
            samples > step.Samples - offsetSamples)
            throw new DomainException(40001, "ASR逻辑分片的来源范围无效");
        var endSamples = checked(offsetSamples + samples);
        return SourcesOrLegacy(step).Select(source =>
        {
            var start = Math.Max(offsetSamples, source.StepOffset);
            var end = Math.Min(endSamples, checked(source.StepOffset + source.Samples));
            var take = end - start;
            return take <= 0 ? null : new NoteAsrSourceSpanDto(
            source.RecordingSegment, source.ChunkIndex, source.FileIndex, source.Path, source.Sha256,
            source.Format == NoteAudioFormat.Opus ? "opus" : "wav",
            checked(source.SourceOffset + start - source.StepOffset), start - offsetSamples,
            checked(source.RecordingOffset + start - source.StepOffset),
            checked(source.TimelineOffset + start - source.StepOffset), take,
            source.AudioMetadata?.Codec, source.AudioMetadata?.Container,
            source.AudioMetadata?.SampleRateHz, source.AudioMetadata?.Channels,
            source.AudioMetadata?.BitrateBps, source.AudioMetadata?.EncoderVersion,
            source.AudioMetadata?.PreSkip48kSamples, source.AudioMetadata?.GranulePosition48kSamples,
            source.AudioMetadata?.TailPadding48kSamples);
        }).Where(source => source is not null).Cast<NoteAsrSourceSpanDto>().ToArray();
    }

    internal static string DecoderVersionFor(IReadOnlyList<NoteAsrSourceSlice> sources) =>
        sources.Any(source => source.Format == NoteAudioFormat.Opus)
            ? NoteAudioDecoder.DecoderVersion
            : "wav-pcm-slice-v1";

    internal static string DecoderVersionFor(IReadOnlyList<NoteAsrSourceSpanDto> sources) =>
        sources.Any(source => source.SourceFormat == "opus")
            ? NoteAudioDecoder.DecoderVersion
            : "wav-pcm-slice-v1";

    private static NoteAudioFormat LegacyFormat(string path) =>
        System.IO.Path.GetExtension(path).Equals(".opus", StringComparison.OrdinalIgnoreCase)
            ? NoteAudioFormat.Opus
            : NoteAudioFormat.Wav;

    private static NoteRecordingAudioMetadata? ReadAudioMetadata(JsonElement chunk)
    {
        if (!chunk.TryGetProperty("codec", out var codec)) return null;
        return new(codec.GetString() ?? "", chunk.GetProperty("container").GetString() ?? "",
            chunk.GetProperty("sampleRateHz").GetInt32(), chunk.GetProperty("channels").GetInt32(),
            chunk.GetProperty("bitrateBps").GetInt32(),
            chunk.GetProperty("encoderVersion").GetString() ?? "",
            chunk.GetProperty("sampleOffsetSamples").GetInt64(),
            chunk.GetProperty("preSkip48kSamples").GetInt32(),
            chunk.GetProperty("granulePosition48kSamples").GetInt64(),
            chunk.GetProperty("tailPadding48kSamples").GetInt32(),
            chunk.GetProperty("sha256").GetString() ?? "");
    }
}

internal sealed record NoteAsrAudioCallProvenance(Guid VersionId, string InputSha256, int SegmentIndex,
    long RecordingOffsetSamples, long TimelineOffsetSamples, long SourceOffsetSamples, long Samples,
    string ProviderAudioFormat, string ProviderAudioSha256, string DecoderVersion,
    IReadOnlyList<NoteAsrSourceSpanDto> SourceSpans);

internal sealed record NoteAsrSourceSlice(int FileIndex, string Path, string Sha256,
    NoteAudioFormat Format, int RecordingSegment, int ChunkIndex, long SourceOffset, long StepOffset,
    long RecordingOffset, long TimelineOffset, long Samples,
    NoteRecordingAudioMetadata? AudioMetadata, bool RequiresSourceAudit = false);

internal sealed class NoteAsrState
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Owner { get; set; }
    public required StartNoteAsrRequest Request { get; set; }
    public required string Fingerprint { get; set; }
    public Guid NoteId { get; set; }
    public required string InputSha256 { get; set; }
    public required string ManifestSha256 { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool StopRequested { get; set; }
    public Dictionary<Guid, string> Retries { get; set; } = [];
    // The intent freezes the exact pre-mutation attempt epoch. Recovery can clear an old stop,
    // but can never erase a stop that landed after this intent was committed to the task file.
    public Dictionary<Guid, NoteAsrRetryIntent> RetryIntents { get; set; } = [];
    public List<NoteAsrStep> Steps { get; set; } = [];
    // Null is the legacy dedicated cloud-ASR pipeline. New tasks persist the resolved route before an attempt exists.
    public string? Route { get; set; }
    public Guid? AttemptId { get; set; }
    public Guid RouteConfigRevision { get; set; }
    public string RouteConsentVersion { get; set; } = "";
    public string? ExecutionMode { get; set; }
    public Guid? ParentTaskId { get; set; }
    public string? ReprocessReason { get; set; }
    public bool CompletionAcknowledged { get; set; }
    public int SamplesPerCall { get; set; }
}

internal sealed class NoteAsrRetryIntent
{
    public string Fingerprint { get; set; } = "";
    public Guid AttemptId { get; set; }
    public Guid TaskId { get; set; }
    public Guid VersionId { get; set; }
    public string InputSha256 { get; set; } = "";
    public string Route { get; set; } = "";
    public string AttemptState { get; set; } = "";
    public bool AttemptStopRequested { get; set; }
    public long FencingToken { get; set; }
    public DateTimeOffset AttemptUpdatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class NoteAsrStep
{
    public int Index { get; set; }
    // Every manual retry advances this epoch, including a retry of a still-Queued step. A job
    // pass that started before the retry can therefore never write into the new attempt.
    public Guid? ExecutionEpoch { get; set; }
    public Guid RecordingId { get; set; }
    public int RecordingSegment { get; set; }
    public int ChunkIndex { get; set; }
    public int FileIndex { get; set; }
    public required string Path { get; set; }
    public required string Sha256 { get; set; }
    public long SourceOffset { get; set; }
    public long RecordingOffset { get; set; }
    public long TimelineOffset { get; set; }
    public long Samples { get; set; }
    // New plans can span several immutable files. Empty keeps pre-change task files readable.
    public List<NoteAsrSourceSlice> Sources { get; set; } = [];
    public string? ProviderAudioFormat { get; set; }
    public string? ProviderAudioSha256 { get; set; }
    public string? DecoderVersion { get; set; }
    public List<NoteAsrAttempt> Attempts { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public NoteAsrAttempt Current => Attempts[^1];
}

internal sealed class NoteAsrAttempt
{
    public Guid RequestId { get; set; } = Guid.NewGuid();
    public Guid? LogId { get; set; }
    public Guid? EvidenceId { get; set; }
    public string Status { get; set; } = "Queued";
    public string? ErrorMessage { get; set; }
    // Adaptive retries stay children of the top-level segment attempt so Current and retry
    // history keep their existing meaning.
    public long SourceOffsetSamples { get; set; }
    public long Samples { get; set; }
    public int AdaptiveDepth { get; set; }
    public string? AdaptiveBranch { get; set; }
    public string? ProviderAudioFormat { get; set; }
    public string? ProviderAudioSha256 { get; set; }
    public string? DecoderVersion { get; set; }
    public List<NoteAsrSourceSpanDto> SourceSpans { get; set; } = [];
    public List<NoteAsrAttempt> Children { get; set; } = [];
}
