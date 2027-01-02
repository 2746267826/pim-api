namespace Pim.Infrastructure.Ai;

internal readonly record struct AiAudioTokenEstimateInput(
    long SizeBytes, long Samples, int SampleRateHz);

/// <summary>Executes versioned approximate audio estimators and synthetic test estimators.</summary>
internal static class AiModelAudioTokenEstimator
{
    internal const string MimoDurationVersion =
        AiModelInputCapabilityCatalog.MimoAudioTokenEstimatorId;
    internal const string SyntheticKilobyteCountVersion =
        "synthetic-test-" + "audio-kibibyte-count-v1";

    internal static bool TryEstimate(string? estimatorId, IReadOnlyList<long> audioByteCounts,
        out long tokens)
    {
        tokens = 0;
        if (estimatorId != SyntheticKilobyteCountVersion ||
            audioByteCounts.Any(byteCount => byteCount < 0))
            return false;

        try
        {
            foreach (var byteCount in audioByteCounts)
            {
                var estimated = byteCount / 1024 + (byteCount % 1024 == 0 ? 0 : 1);
                tokens = checked(tokens + estimated);
            }
            return true;
        }
        catch (OverflowException)
        {
            tokens = 0;
            return false;
        }
    }

    internal static bool TryEstimate(string? estimatorId,
        IReadOnlyList<AiAudioTokenEstimateInput> audioInputs, out long tokens)
    {
        tokens = 0;
        if (estimatorId == SyntheticKilobyteCountVersion)
            return TryEstimate(estimatorId, audioInputs.Select(input => input.SizeBytes).ToArray(),
                out tokens);
        if (estimatorId != MimoDurationVersion ||
            audioInputs.Any(input => input.SizeBytes < 0 || input.Samples < 0 ||
                input.SampleRateHz <= 0))
            return false;

        try
        {
            decimal estimatedTokens = 0;
            foreach (var input in audioInputs)
                estimatedTokens += (decimal)input.Samples / input.SampleRateHz * 6.25m;
            if (estimatedTokens > long.MaxValue) return false;
            tokens = (long)decimal.Ceiling(estimatedTokens);
            return true;
        }
        catch (OverflowException)
        {
            tokens = 0;
            return false;
        }
    }
}
