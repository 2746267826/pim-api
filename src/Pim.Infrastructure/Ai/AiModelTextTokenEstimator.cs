using System.Text;

namespace Pim.Infrastructure.Ai;

/// <summary>
/// Executes only estimator identifiers with an implementation in this server. The UTF-8 byte
/// counter is reserved for synthetic regression profiles and is never catalogued for hosted APIs.
/// </summary>
internal static class AiModelTextTokenEstimator
{
    internal const string SyntheticUtf8ByteCountVersion =
        "synthetic-test-utf8-byte-count-v1";

    internal static bool TryEstimate(string? estimatorId, string text, out long tokens)
    {
        if (estimatorId != SyntheticUtf8ByteCountVersion)
        {
            tokens = 0;
            return false;
        }

        tokens = Encoding.UTF8.GetByteCount(text);
        return true;
    }
}
