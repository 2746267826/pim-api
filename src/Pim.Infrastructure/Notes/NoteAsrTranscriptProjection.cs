using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai.Asr.Mimo;

namespace Pim.Infrastructure.Notes;

internal sealed class NoteAsrTranscriptSentence
{
    public string Id { get; set; } = "";
    public int Ordinal { get; set; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public string Text { get; set; } = "";
    public string? ModelSpeaker { get; set; }
    public Guid? SpeakerId { get; set; }
    public bool HasSpeakerOverride { get; set; }
    public Guid? SourceRequestId { get; set; }
}

internal sealed class NoteAsrSpeaker
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid? MergedIntoSpeakerId { get; set; }
}

internal sealed class NoteAsrTranscriptSnapshot
{
    public string? DisplayedTranscript { get; set; }
    public Guid? DisplayedEvidenceId { get; set; }
    public Guid? DisplayedLogId { get; set; }
    public string? DisplayedReceiptKind { get; set; }
    public string? DisplayedProviderHandle { get; set; }
    public string? DisplayedCoverageJson { get; set; }
    public bool TranscriptManuallyModified { get; set; }
    public bool SpeakerManuallyModified { get; set; }
    public string? PendingTranscript { get; set; }
    public string? PendingTranscriptCoverageJson { get; set; }
    public List<NoteAsrTranscriptSentence> PendingTranscriptSentences { get; set; } = [];
    public string? PendingTranscriptSentenceIssue { get; set; }
    public Guid? PendingTranscriptResultId { get; set; }
    public Guid? PendingTranscriptSourceRequestId { get; set; }
    public Guid? PendingTranscriptEvidenceId { get; set; }
    public Guid? PendingTranscriptLogId { get; set; }
    public string? PendingTranscriptReceiptKind { get; set; }
    public string? PendingTranscriptProviderHandle { get; set; }
    public string? MachineTranscript { get; set; }
    public List<NoteAsrTranscriptSentence> TranscriptSentences { get; set; } = [];
    public List<NoteAsrTranscriptSentence> MachineTranscriptSentences { get; set; } = [];
    public string? SentenceTimelineIssue { get; set; }
    public bool SentenceTimelineHasGaps { get; set; }
    public bool SentenceTimelineHasOverlaps { get; set; }
    public Guid? TranscriptSentenceResultId { get; set; }
    public Guid? TranscriptSentenceSourceRequestId { get; set; }
    public bool TranscriptManuallyCleared { get; set; }
}

internal sealed class NoteAsrTranscriptEditValue
{
    public string? DisplayedTranscript { get; set; }
    public List<NoteAsrTranscriptSentence> TranscriptSentences { get; set; } = [];
    public string? SentenceTimelineIssue { get; set; }
    public bool SentenceTimelineHasGaps { get; set; }
    public bool SentenceTimelineHasOverlaps { get; set; }
    public bool TranscriptManuallyModified { get; set; }
    public bool TranscriptManuallyCleared { get; set; }
}

internal static class NoteAsrTranscriptProjection
{
    internal static NoteAsrTranscriptEditValue CaptureEditValue(NoteAsrStep step)
    {
        EnsureCurrent(step);
        return new()
        {
            DisplayedTranscript = step.DisplayedTranscript,
            TranscriptSentences = Clone(step.TranscriptSentences),
            SentenceTimelineIssue = step.SentenceTimelineIssue,
            SentenceTimelineHasGaps = step.SentenceTimelineHasGaps,
            SentenceTimelineHasOverlaps = step.SentenceTimelineHasOverlaps,
            TranscriptManuallyModified = step.TranscriptManuallyModified,
            TranscriptManuallyCleared = step.TranscriptManuallyCleared
        };
    }

    internal static void RestoreEditValue(NoteAsrStep step, NoteAsrTranscriptEditValue value)
    {
        var currentById = step.TranscriptSentences.ToDictionary(sentence => sentence.Id);
        step.DisplayedTranscript = value.DisplayedTranscript;
        step.TranscriptSentences = Clone(value.TranscriptSentences);
        foreach (var sentence in step.TranscriptSentences)
        {
            if (!currentById.TryGetValue(sentence.Id, out var current)) continue;
            sentence.SpeakerId = current.SpeakerId;
            sentence.HasSpeakerOverride = current.HasSpeakerOverride;
        }
        step.SentenceTimelineIssue = value.SentenceTimelineIssue;
        step.SentenceTimelineHasGaps = value.SentenceTimelineHasGaps;
        step.SentenceTimelineHasOverlaps = value.SentenceTimelineHasOverlaps;
        step.TranscriptManuallyModified = value.TranscriptManuallyModified;
        step.TranscriptManuallyCleared = value.TranscriptManuallyCleared;
    }

    internal static string ResultIdentity(NoteAsrStep step)
    {
        var identity = string.Join("\n",
            step.TranscriptSentenceResultId?.ToString("N") ?? "",
            step.TranscriptSentenceSourceRequestId?.ToString("N") ?? "",
            step.DisplayedEvidenceId?.ToString("N") ?? "",
            step.DisplayedLogId?.ToString("N") ?? "",
            step.DisplayedReceiptKind ?? "",
            step.MachineTranscript ?? "",
            string.Join("\n", step.MachineTranscriptSentences.Select(sentence => sentence.Id)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static bool SameEditValue(NoteAsrTranscriptEditValue left, NoteAsrTranscriptEditValue right) =>
        string.Equals(left.DisplayedTranscript, right.DisplayedTranscript, StringComparison.Ordinal) &&
        string.Equals(left.SentenceTimelineIssue, right.SentenceTimelineIssue, StringComparison.Ordinal) &&
        left.SentenceTimelineHasGaps == right.SentenceTimelineHasGaps &&
        left.SentenceTimelineHasOverlaps == right.SentenceTimelineHasOverlaps &&
        left.TranscriptManuallyModified == right.TranscriptManuallyModified &&
        left.TranscriptManuallyCleared == right.TranscriptManuallyCleared &&
        left.TranscriptSentences.Count == right.TranscriptSentences.Count &&
        left.TranscriptSentences.Zip(right.TranscriptSentences).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.Ordinal == pair.Second.Ordinal &&
            pair.First.StartSeconds == pair.Second.StartSeconds && pair.First.EndSeconds == pair.Second.EndSeconds &&
            string.Equals(pair.First.Text, pair.Second.Text, StringComparison.Ordinal) &&
            pair.First.ModelSpeaker == pair.Second.ModelSpeaker &&
            pair.First.SourceRequestId == pair.Second.SourceRequestId);

    internal static IReadOnlyList<NoteAsrTranscriptSentence> Build(
        NoteAsrStep step, string? transcript, string? coverageJson, Guid? resultIdentity,
        Guid? sourceRequestId, out string? issue, out bool hasGaps, out bool hasOverlaps,
        bool requireAdaptiveCoverage = false)
    {
        issue = null;
        hasGaps = false;
        hasOverlaps = false;
        if (string.IsNullOrWhiteSpace(transcript)) return [];

        var parsed = MimoTranscriptParser.ParseCoverage(coverageJson, transcript,
            step.Samples / (double)NoteAsrPlan.SampleRate);
        hasGaps = parsed.HasGaps;
        hasOverlaps = parsed.HasOverlaps;
        if (!parsed.FormatDetected || parsed.TimestampFallback || parsed.Segments.Count == 0)
        {
            issue = parsed.Issues.FirstOrDefault() ?? "句级时间不可用，已回退到片段定位";
            return [];
        }
        if (requireAdaptiveCoverage && !HasAdaptiveCoverage(coverageJson))
        {
            issue = "自适应子请求覆盖缺失或无效，已回退到片段定位";
            return [];
        }

        // Evidence and log identities may become available at different times while a
        // legacy result is hydrated. The frozen provider request is stable across both.
        var identity = sourceRequestId?.ToString("N") ?? resultIdentity?.ToString("N") ?? "legacy";
        var requestIds = AdaptiveRequestIds(coverageJson, parsed.Segments, step.Samples,
            requireAdaptiveCoverage, out var invalidAdaptiveCoverage);
        if (invalidAdaptiveCoverage)
        {
            issue = "自适应子请求范围无法与全部句子对应，已回退到片段定位";
            return [];
        }
        return parsed.Segments.Select((segment, index) => new NoteAsrTranscriptSentence
        {
            Id = identity + ":" + index.ToString(CultureInfo.InvariantCulture),
            Ordinal = index,
            StartSeconds = segment.StartSeconds,
            EndSeconds = segment.EndSeconds,
            Text = segment.Text,
            ModelSpeaker = string.IsNullOrWhiteSpace(segment.Speaker) ? null : segment.Speaker,
            SourceRequestId = requestIds[index] ?? sourceRequestId
        }).ToList();
    }

    internal static void Adopt(NoteAsrStep step, string text, string? coverageJson,
        Guid? resultIdentity = null, Guid? sourceRequestId = null, Guid? evidenceId = null,
        Guid? logId = null, string? receiptKind = null, string? providerHandle = null)
    {
        var sentences = Build(step, text, coverageJson, resultIdentity, sourceRequestId, out var issue,
            out var hasGaps, out var hasOverlaps, receiptKind == "adaptive");
        step.MachineTranscript = text;
        step.DisplayedTranscript = text;
        step.DisplayedCoverageJson = coverageJson;
        if (HasResultIdentity(resultIdentity, evidenceId, logId, receiptKind, providerHandle))
        {
            step.DisplayedEvidenceId = evidenceId;
            step.DisplayedLogId = logId;
            step.DisplayedReceiptKind = receiptKind;
            step.DisplayedProviderHandle = providerHandle;
        }
        step.MachineTranscriptSentences = Clone(sentences);
        step.TranscriptSentences = Clone(sentences);
        step.SentenceTimelineIssue = issue;
        step.SentenceTimelineHasGaps = hasGaps;
        step.SentenceTimelineHasOverlaps = hasOverlaps;
        step.TranscriptSentenceResultId = resultIdentity;
        step.TranscriptSentenceSourceRequestId = sourceRequestId;
        step.TranscriptManuallyModified = false;
        step.TranscriptManuallyCleared = false;
        step.SpeakerManuallyModified = false;
        step.TranscriptEditSessionId = null;
        step.TranscriptEditSessionExpiresAt = null;
        ClearPendingTranscript(step);
    }

    internal static void ClearPendingTranscript(NoteAsrStep step)
    {
        step.PendingTranscript = null;
        step.PendingTranscriptCoverageJson = null;
        step.PendingTranscriptSentences = [];
        step.PendingTranscriptSentenceIssue = null;
        step.PendingTranscriptResultId = null;
        step.PendingTranscriptSourceRequestId = null;
        step.PendingTranscriptEvidenceId = null;
        step.PendingTranscriptLogId = null;
        step.PendingTranscriptReceiptKind = null;
        step.PendingTranscriptProviderHandle = null;
    }

    internal static void Receive(NoteAsrStep step, string text, string? coverageJson,
        Guid? resultIdentity = null, Guid? sourceRequestId = null, Guid? evidenceId = null,
        Guid? logId = null, string? receiptKind = null, string? providerHandle = null)
    {
        EnsureCurrent(step);
        var editInProgress = step.TranscriptEditSessionId is not null &&
            step.TranscriptEditSessionExpiresAt > DateTimeOffset.UtcNow;
        if (!editInProgress)
        {
            step.TranscriptEditSessionId = null;
            step.TranscriptEditSessionExpiresAt = null;
        }
        if (step.TranscriptManuallyModified || step.TranscriptManuallyCleared ||
            step.SpeakerManuallyModified || editInProgress)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                ClearPendingTranscript(step);
                return;
            }

            step.PendingTranscript = text;
            step.PendingTranscriptCoverageJson = coverageJson;
            step.PendingTranscriptSentences = Clone(Build(step, text, coverageJson, resultIdentity,
                sourceRequestId, out var pendingIssue, out _, out _, receiptKind == "adaptive"));
            step.PendingTranscriptSentenceIssue = pendingIssue;
            step.PendingTranscriptResultId = resultIdentity;
            step.PendingTranscriptSourceRequestId = sourceRequestId;
            step.PendingTranscriptEvidenceId = evidenceId;
            step.PendingTranscriptLogId = logId;
            step.PendingTranscriptReceiptKind = receiptKind;
            step.PendingTranscriptProviderHandle = providerHandle;
            return;
        }

        Adopt(step, text, coverageJson, resultIdentity, sourceRequestId,
            evidenceId, logId, receiptKind, providerHandle);
    }

    internal static NoteAsrTranscriptSnapshot Capture(NoteAsrStep step)
    {
        EnsureCurrent(step);
        return new()
        {
            DisplayedTranscript = step.DisplayedTranscript,
            DisplayedEvidenceId = step.DisplayedEvidenceId,
            DisplayedLogId = step.DisplayedLogId,
            DisplayedReceiptKind = step.DisplayedReceiptKind,
            DisplayedProviderHandle = step.DisplayedProviderHandle,
            DisplayedCoverageJson = step.DisplayedCoverageJson,
            TranscriptManuallyModified = step.TranscriptManuallyModified,
            SpeakerManuallyModified = step.SpeakerManuallyModified,
            PendingTranscript = step.PendingTranscript,
            PendingTranscriptCoverageJson = step.PendingTranscriptCoverageJson,
            PendingTranscriptSentences = Clone(step.PendingTranscriptSentences),
            PendingTranscriptSentenceIssue = step.PendingTranscriptSentenceIssue,
            PendingTranscriptResultId = step.PendingTranscriptResultId,
            PendingTranscriptSourceRequestId = step.PendingTranscriptSourceRequestId,
            PendingTranscriptEvidenceId = step.PendingTranscriptEvidenceId,
            PendingTranscriptLogId = step.PendingTranscriptLogId,
            PendingTranscriptReceiptKind = step.PendingTranscriptReceiptKind,
            PendingTranscriptProviderHandle = step.PendingTranscriptProviderHandle,
            MachineTranscript = step.MachineTranscript,
            TranscriptSentences = Clone(step.TranscriptSentences),
            MachineTranscriptSentences = Clone(step.MachineTranscriptSentences),
            SentenceTimelineIssue = step.SentenceTimelineIssue,
            SentenceTimelineHasGaps = step.SentenceTimelineHasGaps,
            SentenceTimelineHasOverlaps = step.SentenceTimelineHasOverlaps,
            TranscriptSentenceResultId = step.TranscriptSentenceResultId,
            TranscriptSentenceSourceRequestId = step.TranscriptSentenceSourceRequestId,
            TranscriptManuallyCleared = step.TranscriptManuallyCleared
        };
    }

    internal static NoteAsrTranscriptSnapshot CloneSnapshot(NoteAsrTranscriptSnapshot source) => new()
    {
        DisplayedTranscript = source.DisplayedTranscript,
        DisplayedEvidenceId = source.DisplayedEvidenceId,
        DisplayedLogId = source.DisplayedLogId,
        DisplayedReceiptKind = source.DisplayedReceiptKind,
        DisplayedProviderHandle = source.DisplayedProviderHandle,
        DisplayedCoverageJson = source.DisplayedCoverageJson,
        TranscriptManuallyModified = source.TranscriptManuallyModified,
        SpeakerManuallyModified = source.SpeakerManuallyModified,
        PendingTranscript = source.PendingTranscript,
        PendingTranscriptCoverageJson = source.PendingTranscriptCoverageJson,
        PendingTranscriptSentences = Clone(source.PendingTranscriptSentences),
        PendingTranscriptSentenceIssue = source.PendingTranscriptSentenceIssue,
        PendingTranscriptResultId = source.PendingTranscriptResultId,
        PendingTranscriptSourceRequestId = source.PendingTranscriptSourceRequestId,
        PendingTranscriptEvidenceId = source.PendingTranscriptEvidenceId,
        PendingTranscriptLogId = source.PendingTranscriptLogId,
        PendingTranscriptReceiptKind = source.PendingTranscriptReceiptKind,
        PendingTranscriptProviderHandle = source.PendingTranscriptProviderHandle,
        MachineTranscript = source.MachineTranscript,
        TranscriptSentences = Clone(source.TranscriptSentences),
        MachineTranscriptSentences = Clone(source.MachineTranscriptSentences),
        SentenceTimelineIssue = source.SentenceTimelineIssue,
        SentenceTimelineHasGaps = source.SentenceTimelineHasGaps,
        SentenceTimelineHasOverlaps = source.SentenceTimelineHasOverlaps,
        TranscriptSentenceResultId = source.TranscriptSentenceResultId,
        TranscriptSentenceSourceRequestId = source.TranscriptSentenceSourceRequestId,
        TranscriptManuallyCleared = source.TranscriptManuallyCleared
    };

    internal static void Restore(NoteAsrStep step, NoteAsrTranscriptSnapshot snapshot)
    {
        step.DisplayedTranscript = snapshot.DisplayedTranscript;
        step.DisplayedEvidenceId = snapshot.DisplayedEvidenceId;
        step.DisplayedLogId = snapshot.DisplayedLogId;
        step.DisplayedReceiptKind = snapshot.DisplayedReceiptKind;
        step.DisplayedProviderHandle = snapshot.DisplayedProviderHandle;
        step.DisplayedCoverageJson = snapshot.DisplayedCoverageJson;
        step.TranscriptManuallyModified = snapshot.TranscriptManuallyModified;
        step.SpeakerManuallyModified = snapshot.SpeakerManuallyModified;
        step.PendingTranscript = snapshot.PendingTranscript;
        step.PendingTranscriptCoverageJson = snapshot.PendingTranscriptCoverageJson;
        step.PendingTranscriptSentences = Clone(snapshot.PendingTranscriptSentences);
        step.PendingTranscriptSentenceIssue = snapshot.PendingTranscriptSentenceIssue;
        step.PendingTranscriptResultId = snapshot.PendingTranscriptResultId;
        step.PendingTranscriptSourceRequestId = snapshot.PendingTranscriptSourceRequestId;
        step.PendingTranscriptEvidenceId = snapshot.PendingTranscriptEvidenceId;
        step.PendingTranscriptLogId = snapshot.PendingTranscriptLogId;
        step.PendingTranscriptReceiptKind = snapshot.PendingTranscriptReceiptKind;
        step.PendingTranscriptProviderHandle = snapshot.PendingTranscriptProviderHandle;
        step.MachineTranscript = snapshot.MachineTranscript;
        step.TranscriptSentences = Clone(snapshot.TranscriptSentences);
        step.MachineTranscriptSentences = Clone(snapshot.MachineTranscriptSentences);
        step.SentenceTimelineIssue = snapshot.SentenceTimelineIssue;
        step.SentenceTimelineHasGaps = snapshot.SentenceTimelineHasGaps;
        step.SentenceTimelineHasOverlaps = snapshot.SentenceTimelineHasOverlaps;
        step.TranscriptSentenceResultId = snapshot.TranscriptSentenceResultId;
        step.TranscriptSentenceSourceRequestId = snapshot.TranscriptSentenceSourceRequestId;
        step.TranscriptManuallyCleared = snapshot.TranscriptManuallyCleared;
    }

    private static bool HasResultIdentity(Guid? resultIdentity, Guid? evidenceId, Guid? logId,
        string? receiptKind, string? providerHandle) => resultIdentity is not null ||
        evidenceId is not null || logId is not null || receiptKind is not null || providerHandle is not null;

    private static bool HasAdaptiveCoverage(string? coverageJson)
    {
        if (string.IsNullOrWhiteSpace(coverageJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(coverageJson, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("recordFormat", out var format) &&
                format.ValueKind == JsonValueKind.String &&
                format.GetString() == "adaptive-transcription-v1";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static Guid?[] AdaptiveRequestIds(string? coverageJson,
        IReadOnlyList<MimoTranscriptSegment> sentences, long expectedSamples, bool required,
        out bool invalidCoverage)
    {
        var requestIds = new Guid?[sentences.Count];
        invalidCoverage = required;
        if (string.IsNullOrWhiteSpace(coverageJson)) return requestIds;
        try
        {
            using var document = JsonDocument.Parse(coverageJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return requestIds;
            if (!root.TryGetProperty("recordFormat", out var format) ||
                format.ValueKind != JsonValueKind.String ||
                format.GetString() != "adaptive-transcription-v1") return requestIds;
            if (!root.TryGetProperty("children", out var children) ||
                children.ValueKind != JsonValueKind.Array)
            {
                invalidCoverage = true;
                return requestIds;
            }
            invalidCoverage = false;

            var childItems = children.EnumerateArray().ToArray();
            var ranges = childItems
                .Where(child => child.TryGetProperty("requestId", out var requestId) &&
                    requestId.ValueKind == JsonValueKind.String && requestId.TryGetGuid(out _) &&
                    child.TryGetProperty("offsetSamples", out var offset) &&
                    offset.ValueKind == JsonValueKind.Number && offset.TryGetInt64(out _) &&
                    child.TryGetProperty("samples", out var samples) &&
                    samples.ValueKind == JsonValueKind.Number && samples.TryGetInt64(out _))
                .Select(child => (
                    RequestId: child.GetProperty("requestId").GetGuid(),
                    OffsetSamples: child.GetProperty("offsetSamples").GetInt64(),
                    Samples: child.GetProperty("samples").GetInt64()))
                .Where(child => child.OffsetSamples >= 0 && child.Samples > 0 &&
                    child.OffsetSamples <= long.MaxValue - child.Samples)
                .OrderBy(child => child.OffsetSamples)
                .ToArray();
            if (ranges.Length == 0 || ranges.Length != childItems.Length)
            {
                invalidCoverage = true;
                return requestIds;
            }
            if (ranges.Any(child => child.RequestId == Guid.Empty) ||
                ranges.Select(child => child.RequestId).Distinct().Count() != ranges.Length)
            {
                invalidCoverage = true;
                return requestIds;
            }
            long coveredSamples = 0;
            foreach (var range in ranges)
            {
                if (range.OffsetSamples != coveredSamples || range.Samples > expectedSamples - coveredSamples)
                {
                    invalidCoverage = true;
                    return requestIds;
                }
                coveredSamples = checked(coveredSamples + range.Samples);
            }
            if (coveredSamples != expectedSamples)
            {
                invalidCoverage = true;
                return requestIds;
            }
            for (var index = 0; index < sentences.Count; index++)
            {
                var start = sentences[index].StartSeconds * NoteAsrPlan.SampleRate;
                var end = sentences[index].EndSeconds * NoteAsrPlan.SampleRate;
                var matches = ranges.Where(child => start >= child.OffsetSamples &&
                    start < child.OffsetSamples + child.Samples &&
                    end <= child.OffsetSamples + child.Samples).ToArray();
                if (matches.Length != 1)
                {
                    invalidCoverage = true;
                    return requestIds;
                }
                requestIds[index] = matches[0].RequestId;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or OverflowException)
        {
            invalidCoverage = true;
            return requestIds;
        }
        return requestIds;
    }

    internal static void EnsureCurrent(NoteAsrStep step)
    {
        if (step.TranscriptSentences.Count > 0 || step.TranscriptManuallyModified ||
            step.TranscriptManuallyCleared || string.IsNullOrWhiteSpace(step.DisplayedTranscript)) return;
        var resultIdentity = step.TranscriptSentenceResultId ?? step.DisplayedEvidenceId ?? step.DisplayedLogId;
        var sourceRequestId = step.TranscriptSentenceSourceRequestId ?? step.Current.RequestId;
        var sentences = Build(step, step.DisplayedTranscript, step.DisplayedCoverageJson,
            resultIdentity, sourceRequestId, out var issue,
            out var hasGaps, out var hasOverlaps, step.DisplayedReceiptKind == "adaptive");
        step.TranscriptSentences = Clone(sentences);
        step.MachineTranscriptSentences = Clone(sentences);
        step.SentenceTimelineIssue ??= issue;
        step.SentenceTimelineHasGaps = hasGaps;
        step.SentenceTimelineHasOverlaps = hasOverlaps;
        step.MachineTranscript ??= step.DisplayedTranscript;
        step.TranscriptSentenceResultId ??= resultIdentity;
        step.TranscriptSentenceSourceRequestId ??= sourceRequestId;
    }

    internal static void EnsureCurrentFromAcceptedResult(NoteAsrStep step, string transcript,
        string? coverageJson, Guid? resultIdentity, Guid? sourceRequestId, Guid? evidenceId = null,
        Guid? logId = null, string? receiptKind = null, string? providerHandle = null)
    {
        if (step.DisplayedTranscript is null && !step.TranscriptManuallyModified &&
            !step.TranscriptManuallyCleared && !step.SpeakerManuallyModified && !step.NoContentMarked &&
            !step.AwaitingExplicitRetranscription)
        {
            step.DisplayedTranscript = transcript;
            step.DisplayedEvidenceId = evidenceId;
            step.DisplayedLogId = logId;
            step.DisplayedReceiptKind = receiptKind;
            step.DisplayedProviderHandle = providerHandle;
            step.DisplayedCoverageJson = coverageJson;
            step.MachineTranscript = transcript;
            step.TranscriptSentences = [];
            step.MachineTranscriptSentences = [];
            step.SentenceTimelineIssue = null;
            step.SentenceTimelineHasGaps = false;
            step.SentenceTimelineHasOverlaps = false;
            step.TranscriptSentenceResultId = resultIdentity;
            step.TranscriptSentenceSourceRequestId = sourceRequestId;
        }
        EnsureCurrent(step);
    }

    internal static bool TrySetWholeText(NoteAsrStep step, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) text = "";
        EnsureCurrent(step);
        var machineTextProjection = ProjectText(step.MachineTranscriptSentences);
        if (step.MachineTranscript is not null &&
            (string.Equals(step.MachineTranscript, text, StringComparison.Ordinal) ||
             step.MachineTranscriptSentences.Count > 0 &&
             string.Equals(machineTextProjection, text, StringComparison.Ordinal)))
        {
            step.DisplayedTranscript = step.MachineTranscript;
            step.TranscriptSentences = RestoreSpeakerOverrides(step.MachineTranscriptSentences,
                step.TranscriptSentences);
            step.SentenceTimelineIssue = step.MachineTranscriptSentences.Count == 0
                ? step.SentenceTimelineIssue : null;
            step.TranscriptManuallyModified = false;
            step.TranscriptManuallyCleared = false;
            return true;
        }

        if (step.MachineTranscriptSentences.Count == 0)
        {
            step.DisplayedTranscript = text;
            step.TranscriptSentences = [];
            step.SentenceTimelineIssue = "手动修改后句子对应关系不可用，已回退到片段定位";
            step.TranscriptManuallyModified = !string.Equals(step.MachineTranscript, text,
                StringComparison.Ordinal);
            step.TranscriptManuallyCleared = text.Length == 0;
            return false;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length != step.MachineTranscriptSentences.Count)
        {
            step.DisplayedTranscript = text;
            step.TranscriptSentences = [];
            step.SentenceTimelineIssue = "手动修改后句子对应关系不可用，已回退到片段定位";
            step.TranscriptManuallyModified = true;
            step.TranscriptManuallyCleared = text.Length == 0;
            return false;
        }

        step.TranscriptSentences = RestoreSpeakerOverrides(step.MachineTranscriptSentences,
            step.TranscriptSentences);
        for (var index = 0; index < lines.Length; index++)
            step.TranscriptSentences[index].Text = lines[index];
        step.DisplayedTranscript = step.TranscriptSentences.All(x => string.IsNullOrWhiteSpace(x.Text))
            ? "" : string.Join("\n", step.TranscriptSentences.Select(x => x.Text));
        step.TranscriptManuallyModified = !SameText(step.TranscriptSentences,
            step.MachineTranscriptSentences);
        step.TranscriptManuallyCleared = step.DisplayedTranscript.Length == 0;
        step.SentenceTimelineIssue = null;
        return true;
    }

    internal static bool TrySetSentence(NoteAsrStep step, string sentenceId, string text)
    {
        EnsureCurrent(step);
        var sentence = step.TranscriptSentences.SingleOrDefault(x => x.Id == sentenceId);
        if (sentence is null || step.MachineTranscriptSentences.Count != step.TranscriptSentences.Count)
            return false;
        sentence.Text = text;
        step.DisplayedTranscript = step.TranscriptSentences.All(x => string.IsNullOrWhiteSpace(x.Text))
            ? "" : string.Join("\n", step.TranscriptSentences.Select(x => x.Text));
        step.TranscriptManuallyModified = !SameText(step.TranscriptSentences,
            step.MachineTranscriptSentences);
        step.TranscriptManuallyCleared = step.DisplayedTranscript.Length == 0;
        step.SentenceTimelineIssue = null;
        return true;
    }

    internal static bool SameText(IReadOnlyList<NoteAsrTranscriptSentence> left,
        IReadOnlyList<NoteAsrTranscriptSentence> right) => left.Count == right.Count &&
        left.Zip(right).All(pair => string.Equals(pair.First.Text, pair.Second.Text,
            StringComparison.Ordinal));

    private static List<NoteAsrTranscriptSentence> RestoreSpeakerOverrides(
        IReadOnlyList<NoteAsrTranscriptSentence> machineSentences,
        IReadOnlyList<NoteAsrTranscriptSentence> currentSentences)
    {
        var currentById = currentSentences.ToDictionary(sentence => sentence.Id);
        var restored = Clone(machineSentences);
        foreach (var sentence in restored)
        {
            if (!currentById.TryGetValue(sentence.Id, out var current)) continue;
            sentence.SpeakerId = current.SpeakerId;
            sentence.HasSpeakerOverride = current.HasSpeakerOverride;
        }
        return restored;
    }

    internal static List<NoteAsrTranscriptSentence> Clone(
        IEnumerable<NoteAsrTranscriptSentence> source) => source.Select(x => new NoteAsrTranscriptSentence
        {
            Id = x.Id, Ordinal = x.Ordinal, StartSeconds = x.StartSeconds, EndSeconds = x.EndSeconds,
            Text = x.Text, ModelSpeaker = x.ModelSpeaker, SpeakerId = x.SpeakerId,
            HasSpeakerOverride = x.HasSpeakerOverride,
            SourceRequestId = x.SourceRequestId
        }).ToList();

    internal static IReadOnlyList<NoteAsrTranscriptSentenceDto> ToDto(NoteAsrStep step,
        IReadOnlyList<NoteAsrSpeaker> speakers)
        => ToDto(step.TranscriptSentences, step, speakers);

    internal static IReadOnlyList<NoteAsrTranscriptSentenceDto> ToPendingDto(NoteAsrStep step,
        IReadOnlyList<NoteAsrSpeaker> speakers)
        => ToDto(step.PendingTranscriptSentences, step, speakers);

    private static IReadOnlyList<NoteAsrTranscriptSentenceDto> ToDto(
        IEnumerable<NoteAsrTranscriptSentence> sentences, NoteAsrStep step,
        IReadOnlyList<NoteAsrSpeaker> speakers)
    {
        var names = speakers.ToDictionary(x => x.Id, x => x.Name);
        return sentences.Select(x => new NoteAsrTranscriptSentenceDto(x.Id, x.Ordinal,
            step.RecordingOffset / (double)NoteAsrPlan.SampleRate + x.StartSeconds,
            step.RecordingOffset / (double)NoteAsrPlan.SampleRate + x.EndSeconds, x.Text,
            x.ModelSpeaker, x.SpeakerId is { } id ? ResolveSpeakerId(speakers, id) : null,
            x.SpeakerId is { } speakerId && names.TryGetValue(ResolveSpeakerId(speakers, speakerId), out var name)
                ? name : null, true, x.SourceRequestId, x.HasSpeakerOverride)).ToArray();
    }

    internal static IReadOnlyList<NoteDerivedTranscriptSentenceInput> ToDerived(
        NoteAsrStep step, IReadOnlyList<NoteAsrSpeaker> speakers)
    {
        var names = speakers.ToDictionary(x => x.Id, x => x.Name);
        var recordingOffset = step.RecordingOffset / (double)NoteAsrPlan.SampleRate;
        return step.TranscriptSentences.Select(x => new NoteDerivedTranscriptSentenceInput(
            x.Id, recordingOffset + x.StartSeconds, recordingOffset + x.EndSeconds, x.Text,
            x.ModelSpeaker, x.SpeakerId is { } id &&
                names.TryGetValue(ResolveSpeakerId(speakers, id), out var name) ? name : null,
            x.HasSpeakerOverride)).ToArray();
    }

    internal static string EffectiveText(NoteAsrStep step) => step.TranscriptSentences.Count > 0
        ? ProjectText(step.TranscriptSentences)
        : step.DisplayedTranscript ?? "";

    internal static string EffectivePendingText(NoteAsrStep step) => step.PendingTranscriptSentences.Count > 0
        ? ProjectText(step.PendingTranscriptSentences)
        : step.PendingTranscript ?? "";

    private static string ProjectText(IEnumerable<NoteAsrTranscriptSentence> sentences)
    {
        var projected = sentences.Select(sentence => sentence.Text).ToArray();
        return projected.All(string.IsNullOrWhiteSpace) ? "" : string.Join("\n", projected);
    }

    internal static IReadOnlyList<NoteAsrSpeakerDto> SpeakersFor(NoteAsrState state) =>
        SpeakersFor(state, null);

    internal static IReadOnlyList<NoteAsrSpeakerDto> SpeakersFor(NoteAsrState state,
        IReadOnlyDictionary<Guid, int>? sentenceCounts)
    {
        var currentCounts = sentenceCounts is null
            ? state.Steps.SelectMany(x => x.TranscriptSentences)
                .Where(x => x.SpeakerId is not null)
                .GroupBy(x => ResolveSpeakerId(state.Speakers, x.SpeakerId!.Value))
                .ToDictionary(x => x.Key, x => x.Count())
            : null;
        return state.Speakers.Where(x => x.MergedIntoSpeakerId is null &&
                !string.IsNullOrWhiteSpace(x.Name))
            .Select(x => new NoteAsrSpeakerDto(x.Id, x.Name,
                sentenceCounts?.GetValueOrDefault(x.Id) ?? currentCounts!.GetValueOrDefault(x.Id)))
            .OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
    }

    internal static Guid ResolveSpeakerId(IReadOnlyList<NoteAsrSpeaker> speakers, Guid speakerId)
    {
        var byId = speakers.ToDictionary(x => x.Id);
        var seen = new HashSet<Guid>();
        while (seen.Add(speakerId) && byId.TryGetValue(speakerId, out var speaker) &&
               speaker.MergedIntoSpeakerId is { } targetId)
            speakerId = targetId;
        return speakerId;
    }
}
