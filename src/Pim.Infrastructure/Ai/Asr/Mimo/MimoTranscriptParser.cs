using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace Pim.Infrastructure.Ai.Asr.Mimo;

public sealed record MimoTranscriptSegment(double StartSeconds, double EndSeconds, string Speaker, string Text);

/// <summary>
/// Parses the product transcript format <c>start-end | speaker: text</c>. The raw text is always
/// preserved; malformed or partial timestamps make the whole segment fall back to its original
/// text and segment start position.
/// </summary>
public sealed record MimoTranscriptParseResult(string Text, IReadOnlyList<MimoTranscriptSegment> Segments,
    bool FormatDetected, bool TimestampFallback, bool HasGaps, bool HasOverlaps,
    double? CoverageSeconds, IReadOnlyList<string> Issues)
{
    public static MimoTranscriptParseResult Empty(string text) =>
        new(text, [], false, false, false, false, null, []);
}

public static class MimoTranscriptParser
{
    private static readonly Regex SegmentPattern = new(
        @"^(?<start>\d+(?:\.\d+)?)\s*[-–—]\s*(?<end>\d+(?:\.\d+)?)\s*\|\s*(?:(?<speaker>[^:：]+?)\s*[:：]\s*)?(?<text>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static MimoTranscriptParseResult Parse(string text, double? maxSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return MimoTranscriptParseResult.Empty(text ?? "");

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        if (lines.Length == 0) return MimoTranscriptParseResult.Empty(text);

        var segments = new List<MimoTranscriptSegment>();
        var issues = new List<string>();
        var invalid = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var match = SegmentPattern.Match(lines[i]);
            if (!match.Success)
            {
                if (!LooksTimestampLike(lines[i])) continue;
                invalid++;
                issues.Add($"line {i + 1}: timestamp format not recognized");
                continue;
            }
            if (!double.TryParse(match.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var start) ||
                !double.TryParse(match.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var end) ||
                !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start ||
                maxSeconds is { } duration && (start > duration || end > duration))
            {
                invalid++;
                issues.Add(maxSeconds is { } limit &&
                           double.TryParse(match.Groups["end"].Value, NumberStyles.Float,
                               CultureInfo.InvariantCulture, out var parsedEnd) && parsedEnd > limit
                    ? $"line {i + 1}: timestamp exceeds audio range"
                    : $"line {i + 1}: invalid start/end range");
                continue;
            }
            var segmentText = match.Groups["text"].Value.Trim();
            if (segmentText.Length == 0)
            {
                invalid++;
                issues.Add($"line {i + 1}: timestamp segment has no transcript text");
                continue;
            }
            segments.Add(new(start, end, match.Groups["speaker"].Value.Trim(), segmentText));
        }

        if (segments.Count > 0 && segments.Count + invalid < lines.Length)
        {
            invalid += lines.Length - segments.Count - invalid;
            issues.Add("transcript lines do not map completely to timestamp segments");
        }

        if (segments.Count == 0 && invalid == 0)
        {
            return new(text, [], false, true, false, false, null,
                ["plain text fallback: timestamp segments unavailable"]);
        }

        var ordered = segments.OrderBy(x => x.StartSeconds).ToArray();
        for (var i = 1; i < segments.Count; i++)
        {
            if (segments[i].StartSeconds < segments[i - 1].StartSeconds)
            {
                invalid++;
                issues.Add("timestamp segments are out of source order");
                break;
            }
        }
        var gaps = false;
        var overlaps = false;
        var coverage = 0d;
        var maxEnd = 0d;
        if (ordered.Length > 0)
        {
            maxEnd = ordered[0].EndSeconds;
            coverage = maxEnd - ordered[0].StartSeconds;
        }
        for (var i = 1; i < ordered.Length; i++)
        {
            var segment = ordered[i];
            if (segment.StartSeconds > maxEnd + 0.05) gaps = true;
            if (segment.StartSeconds < maxEnd) overlaps = true;
            coverage += Math.Max(0, segment.EndSeconds - Math.Max(segment.StartSeconds, maxEnd));
            maxEnd = Math.Max(maxEnd, segment.EndSeconds);
        }
        return new(text, ordered, ordered.Length > 0, invalid > 0, gaps, overlaps,
            ordered.Length > 0 ? Math.Round(coverage, 3) : null, issues);
    }

    /// <summary>
    /// Reads the compact transcript envelope persisted in ASR evidence. The envelope is only an
    /// optimization for callers that already have the provider response. The plain transcript is
    /// still the authority, so a mismatched envelope falls back to the same all-or-nothing parser.
    /// </summary>
    public static MimoTranscriptParseResult ParseCoverage(string? coverageJson, string text,
        double? maxSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(coverageJson)) return Parse(text, maxSeconds);
        try
        {
            using var document = JsonDocument.Parse(coverageJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("transcript", out var transcript) ||
                transcript.ValueKind != JsonValueKind.Object ||
                !transcript.TryGetProperty("text", out var envelopeText) ||
                envelopeText.ValueKind != JsonValueKind.String ||
                !string.Equals(envelopeText.GetString(), text, StringComparison.Ordinal))
                return Parse(text, maxSeconds);

            var parsed = Parse(text, maxSeconds);
            if (!parsed.FormatDetected || parsed.TimestampFallback) return parsed;
            if (!transcript.TryGetProperty("segments", out var segments) ||
                segments.ValueKind != JsonValueKind.Array ||
                segments.GetArrayLength() != parsed.Segments.Count)
                return new(text, [], true, true, parsed.HasGaps, parsed.HasOverlaps,
                    parsed.CoverageSeconds, ["句级覆盖结构与正文不一致"]);

            for (var index = 0; index < segments.GetArrayLength(); index++)
            {
                var item = segments[index];
                if (item.ValueKind != JsonValueKind.Object ||
                    !TryReadFinite(item, "startSeconds", out var start) ||
                    !TryReadFinite(item, "endSeconds", out var end) ||
                    !item.TryGetProperty("speaker", out var speaker) ||
                    speaker.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("text", out var itemText) ||
                    itemText.ValueKind != JsonValueKind.String)
                    return new(text, [], true, true, parsed.HasGaps, parsed.HasOverlaps,
                        parsed.CoverageSeconds, ["句级覆盖结构包含无效句子"]);
                var expected = parsed.Segments[index];
                if (Math.Abs(start - expected.StartSeconds) > 0.000001 ||
                    Math.Abs(end - expected.EndSeconds) > 0.000001 ||
                    !string.Equals(speaker.GetString(), expected.Speaker, StringComparison.Ordinal) ||
                    !string.Equals(itemText.GetString(), expected.Text, StringComparison.Ordinal))
                    return new(text, [], true, true, parsed.HasGaps, parsed.HasOverlaps,
                        parsed.CoverageSeconds, ["句级覆盖结构与正文不一致"]);
            }
            return parsed;
        }
        catch (JsonException)
        {
            return Parse(text, maxSeconds);
        }
    }

    /// <summary>Creates the bounded, provider-independent part of the stored transcript coverage.</summary>
    public static string CreateCoverageJson(string text, double? maxSeconds = null)
    {
        var parsed = Parse(text, maxSeconds);
        return JsonSerializer.Serialize(new
        {
            recordFormat = "mimo-transcript-v1",
            flags = new
            {
                formatDetected = parsed.FormatDetected,
                timestampFallback = parsed.TimestampFallback,
                hasGaps = parsed.HasGaps,
                hasOverlaps = parsed.HasOverlaps
            },
            transcript = new
            {
                text,
                coverageSeconds = parsed.CoverageSeconds,
                segments = parsed.Segments.Select(segment => new
                {
                    startSeconds = segment.StartSeconds,
                    endSeconds = segment.EndSeconds,
                    speaker = segment.Speaker,
                    text = segment.Text
                }),
                issues = parsed.Issues
            }
        });
    }

    private static bool TryReadFinite(JsonElement item, string name, out double value)
    {
        value = 0;
        return item.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value) &&
            double.IsFinite(value);
    }

    private static bool LooksTimestampLike(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0) return false;
        return trimmed[0] is '[' or >= '0' and <= '9';
    }

    internal static MimoTranscriptParseResult Empty(string text) => MimoTranscriptParseResult.Empty(text);
}
