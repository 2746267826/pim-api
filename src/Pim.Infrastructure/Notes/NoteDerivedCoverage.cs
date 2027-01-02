using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteDerivedActualImage(
    Guid LogId,
    int Index,
    string Name,
    string ContentType,
    long SizeBytes,
    string Sha256,
    bool Stored,
    Guid ImageId = default);

internal static class NoteDerivedCoverage
{
    internal static NoteDerivedCoverageDto Reconcile(
        NoteDerivedInputSnapshot input,
        IReadOnlyDictionary<string, NoteDerivedPlanStep> plannedSteps,
        IReadOnlyDictionary<string, NoteDerivedStepState> stepStates,
        IReadOnlyList<NoteDerivedActualImage> actualImages,
        IReadOnlySet<Guid> completedTranscriptLogIds,
        IReadOnlyList<NoteDerivedIssueDto> issues,
        string? successfulStepKey = null, Guid? successfulLogId = null)
    {
        var batchKeys = plannedSteps.Values
            .Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence ||
                x.Kind == NoteDerivedStepKind.RecordSynthesis && x.Images.Count > 0)
            .Select(x => x.Key)
            .ToArray();
        var completedViewIds = new HashSet<(int Ordinal, string ViewId)>();
        var completedBatchKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in batchKeys)
        {
            if (!stepStates.TryGetValue(key, out var step) ||
                step.Current.Status != "Succeeded" && key != successfulStepKey) continue;
            var logId = step.Current.LogId ??
                (key == successfulStepKey ? successfulLogId : null);
            if (logId is null) continue;
            var planned = plannedSteps[key];
            var rows = actualImages.Where(image => image.LogId == logId)
                .OrderBy(image => image.Index).ToArray();
            var expected = planned.Images.OrderBy(image => image.Ordinal).ToArray();
            var rowsByIndex = rows.GroupBy(image => image.Index)
                .ToDictionary(group => group.Key, group => group.First());
            // Verified images count individually; the batch is complete only when every row matches exactly.
            var exact = rows.Length == expected.Length &&
                rowsByIndex.Count == rows.Length;
            for (var index = 0; index < expected.Length; index++)
            {
                var image = expected[index];
                var view = image.View;
                if (!rowsByIndex.TryGetValue(index, out var row) || !row.Stored ||
                    row.Name != NoteDerivedPrompts.ImageName(image) ||
                    row.Sha256 != (view?.Sha256 ?? image.Sha256) ||
                    row.SizeBytes != (view?.SizeBytes ?? image.SizeBytes) ||
                    row.ContentType != (view?.ContentType ?? image.ContentType))
                {
                    exact = false;
                    continue;
                }
                completedViewIds.Add((image.Ordinal, view?.ViewId ?? "source"));
            }
            if (exact) completedBatchKeys.Add(key);
        }

        var completedSources = input.Images.Where(image => image.Views.Count == 0
                ? completedViewIds.Contains((image.Ordinal, "source"))
                : image.Views.All(view => completedViewIds.Contains((image.Ordinal, view.ViewId))))
            .ToArray();
        var completedPhotos = completedSources.Count(image => image.Kind == "Photo");
        var completedInk = completedSources.Count(image => image.Kind == "InkPreview");
        var completedTranscripts = input.Transcripts.Count(x =>
            x.LogId is { } logId && completedTranscriptLogIds.Contains(logId) ||
            x.EvidenceId is { } evidenceId && completedTranscriptLogIds.Contains(evidenceId));
        var completedBatches = completedBatchKeys.Count;

        var cleanIssues = DistinctIssues(issues);
        var complete = cleanIssues.Count == 0 &&
            completedTranscripts == input.Transcripts.Count &&
            completedPhotos == input.Images.Count(x => x.Kind == "Photo") &&
            completedInk == input.Images.Count(x => x.Kind == "InkPreview") &&
            completedBatches == batchKeys.Length;

        return new(
            input.TextBlocks.Count,
            input.Transcripts.Count,
            completedTranscripts,
            input.Images.Count(x => x.Kind == "Photo"),
            completedPhotos,
            input.Images.Count(x => x.Kind == "InkPreview"),
            completedInk,
            batchKeys.Length,
            completedBatches,
            complete,
            cleanIssues);
    }

    internal static List<NoteDerivedIssueDto> DistinctIssues(IEnumerable<NoteDerivedIssueDto> issues) =>
        issues.DistinctBy(x => (x.Code, x.Message, x.SourcePath, x.BlockId, x.StepKey)).ToList();
}
