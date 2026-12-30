using Pim.Core.Exceptions;
using Pim.Infrastructure.Ai.Asr.Mimo;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteAsrProviderAudio(string Format, byte[] Bytes, string DecoderVersion);

/// <summary>
/// Reads the exact immutable bytes sent to a cloud ASR provider. Complete single-file Opus
/// remains in its original Ogg container. Any range that would require rewriting Opus is
/// rejected so ordinary, Adaptive and Batch calls cannot silently receive different audio.
/// </summary>
internal static class NoteAsrProviderAudioReader
{
    internal static async Task<NoteAsrProviderAudio> ReadAsync(Guid owner, Guid versionId,
        NoteAsrStep step, NoteMaterialUploadStore materials, long maxSamplesPerCall,
        CancellationToken ct, long offsetSamples = 0, long? requestedSamples = null,
        bool preserveOriginalOgg = true)
    {
        var samples = requestedSamples ?? step.Samples;
        if (maxSamplesPerCall <= 0 || maxSamplesPerCall > NoteAsrPlan.MaxSamplesPerSlice ||
            samples <= 0 || samples > maxSamplesPerCall)
            throw new DomainException(40001, "ASR Provider 音频预算无效");
        var sources = NoteAsrPlan.SourcesOrLegacy(step);
        var sourceSpans = NoteAsrPlan.ToSourceSpans(step, offsetSamples, samples);

        if (preserveOriginalOgg && offsetSamples == 0 && samples == step.Samples &&
            IsCompleteOriginalOgg(step, sources))
        {
            var source = sources[0];
            var bytes = await materials.ReadAudioFileAsync(owner, versionId, source.FileIndex,
                source.Path, source.Sha256, source.Format, source.Samples,
                MimoAudioFormats.MaxDecodedBytes, ct);
            try
            {
                NoteOggOpus.Validate(bytes, source.Samples, source.RequiresSourceAudit);
            }
            catch (DomainException error)
            {
                throw new DomainException(40901,
                    $"固定 Ogg/Opus 材料校验失败，ASR 未发送: {error.Message}");
            }
            return new("ogg", bytes, NoteAsrPlan.OriginalOggProviderAudioDecoderVersion);
        }

        if (preserveOriginalOgg && sources.Any(source => source.Format == NoteAudioFormat.Opus))
            throw new DomainException(40901,
                "ASR 不能把部分、跨文件或混合来源的固定 Ogg/Opus 分片改写为 WAV，未发送；请按完整录音分片重试");

        var wav = await materials.ReadAudioRangeAsync(owner, versionId, sources, offsetSamples, samples,
            ct, maxSamplesPerCall);
        return new("wav", wav, NoteAsrPlan.DecoderVersionFor(sourceSpans));
    }

    internal static string FileName(string prefix, string format) =>
        $"{prefix}.{format}";

    internal static string? FormatForRange(NoteAsrStep step, long offsetSamples, long samples)
    {
        var sources = NoteAsrPlan.SourcesOrLegacy(step);
        return sources.Any(source => source.Format == NoteAudioFormat.Opus)
            ? offsetSamples == 0 && samples == step.Samples && IsCompleteOriginalOgg(step, sources)
                ? "ogg" : null
            : "wav";
    }

    internal static string? DecoderVersionForRange(NoteAsrStep step, long offsetSamples, long samples) =>
        FormatForRange(step, offsetSamples, samples) switch
        {
            "ogg" => NoteAsrPlan.OriginalOggProviderAudioDecoderVersion,
            "wav" => "wav-pcm-slice-v1",
            _ => null
        };

    internal static bool MatchesPersistedAdaptiveProviderAudio(NoteAsrStep step,
        long offsetSamples, long samples, string? format, string? decoderVersion)
    {
        var expectedFormat = FormatForRange(step, offsetSamples, samples);
        var expectedDecoder = DecoderVersionForRange(step, offsetSamples, samples);
        if (format == expectedFormat && decoderVersion == expectedDecoder &&
            expectedFormat is not null && expectedDecoder is not null)
            return true;

        // Adaptive receipts created before original Ogg passthrough used WAV for every cloud
        // range. This branch validates those persisted fingerprints only. ReadAsync continues to
        // reject new partial or cross-file Opus requests instead of recreating that WAV payload.
        return format == NoteAsrPlan.ProviderAudioFormat && decoderVersion ==
            NoteAsrPlan.DecoderVersionFor(NoteAsrPlan.ToSourceSpans(step, offsetSamples, samples));
    }

    internal static async Task<byte[]> ReadPersistedAsync(Guid owner, Guid versionId,
        NoteAsrStep step, NoteMaterialUploadStore materials, long maxSamplesPerCall,
        CancellationToken ct)
    {
        return step.ProviderAudioFormat switch
        {
            "ogg" => (await ReadAsync(owner, versionId, step, materials, maxSamplesPerCall, ct)).Bytes,
            "wav" or null => await materials.ReadAudioRangeAsync(owner, versionId,
                NoteAsrPlan.SourcesOrLegacy(step), 0, step.Samples, ct, maxSamplesPerCall),
            _ => throw new DomainException(40901, "ASR 历史 Provider 音频格式无效，无法核对")
        };
    }

    internal static void EnsureLocalWavRangeIsSafe(NoteAsrStep step, long offsetSamples,
        long samples)
    {
        var sources = NoteAsrPlan.SourcesOrLegacy(step);
        if (sources.Any(source => source.Format == NoteAudioFormat.Opus) &&
            FormatForRange(step, offsetSamples, samples) is null)
            throw new DomainException(40901,
                "本机 ASR 不能把部分、跨文件或混合来源的固定 Ogg/Opus 分片改写为 WAV，未发送；请按完整录音分片重试");
    }

    private static bool IsCompleteOriginalOgg(NoteAsrStep step,
        IReadOnlyList<NoteAsrSourceSlice> sources) =>
        sources.Count == 1 && sources[0].Format == NoteAudioFormat.Opus &&
        sources[0].StepOffset == 0 && sources[0].SourceOffset == 0 &&
        sources[0].Samples == step.Samples;
}
