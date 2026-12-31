namespace Pim.Infrastructure.Ai;

/// <summary>Executes only explicitly synthetic audio estimators used by regression profiles.</summary>
internal static class AiModelAudioTokenEstimator
{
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
}
