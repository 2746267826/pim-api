using System.Security.Cryptography;
using System.Text;
using Pim.Infrastructure.Ai;

namespace Pim.Infrastructure.Notes;

internal static class NoteDerivedAudioContext
{
    // Base64 payload expansion is 4/3. Reserve the PIM request-body ceiling as a raw-media
    // resource bound, then check the exact serialized body, profile cap, and token budget
    // independently before dispatch. The envelope makes the exact admissible media total lower.
    internal const int MaxRawBatchBytes =
        (int)(AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes * 3 / 4);
    internal const int MaxSlices = 5_000;
    // Context slices are one minute; this is the per-call read budget, not a wider ASR budget.
    internal const int MaxSamplesPerSlice = NoteAsrPlan.SamplesPerCall;

    internal static long ByteSize(long samples) => checked(44 + samples * 2);

    internal static string Name(NoteDerivedAudioInput audio) =>
        Name(audio.RecordingId, audio.RecordingSegment, audio.ChunkIndex,
            audio.SourceOffsetSamples, audio.Samples);

    internal static string Name(Guid recordingId, int recordingSegment, int chunkIndex,
        long sourceOffsetSamples, long samples) =>
        $"recording-{recordingId:D}-s{recordingSegment:D4}-c{chunkIndex:D6}" +
        $"-o{sourceOffsetSamples:D012}-n{samples}.wav";

    internal static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static void AppendPrompt(StringBuilder text, IReadOnlyList<NoteDerivedAudioInput> audio)
    {
        if (audio.Count == 0) return;
        text.AppendLine();
        text.AppendLine("## 服务端固定原始录音上下文");
        text.AppendLine("以下录音会作为同一请求的音频内容发送；路径只在服务端用于读取，不能由客户端指定。");
        foreach (var item in audio.OrderBy(x => x.Ordinal))
        {
            if (item.SourceSpans is not { Count: > 0 })
            {
                text.AppendLine($"- {item.Name} | recording={item.RecordingId:D} | " +
                    $"segment={item.RecordingSegment} | chunk={item.ChunkIndex} | " +
                    $"sourceOffsetSamples={item.SourceOffsetSamples} | samples={item.Samples} | " +
                    $"sourceSha256={item.SourceSha256} | contentType=audio/wav");
                continue;
            }

            var sourceSpans = item.SourceSpans!;
            text.AppendLine($"- {item.Name} | recording={item.RecordingId:D} | " +
                $"segment={item.RecordingSegment} | chunk={item.ChunkIndex} | " +
                $"recordingOffsetSamples={item.RecordingOffsetSamples} | " +
                $"timelineOffsetSamples={item.TimelineOffsetSamples} | samples={item.Samples} | " +
                $"firstSourceOffsetSamples={item.SourceOffsetSamples} | " +
                $"sourceSpans={item.SourceSpans?.Count ?? 1} | contentType=audio/wav");
            foreach (var source in sourceSpans)
                text.AppendLine($"  source={source.SourcePath} | offsetSamples={source.SourceOffsetSamples} | " +
                    $"stepOffsetSamples={source.StepOffsetSamples} | samples={source.Samples} | " +
                    $"format={source.SourceFormat} | sha256={source.SourceSha256} | " +
                    $"preSkip48kSamples={source.PreSkip48kSamples} | " +
                    $"granulePosition48kSamples={source.GranulePosition48kSamples} | " +
                    $"tailPadding48kSamples={source.TailPadding48kSamples}");
        }
    }
}
