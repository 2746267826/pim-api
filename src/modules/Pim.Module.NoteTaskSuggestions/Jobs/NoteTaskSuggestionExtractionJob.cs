using System.Globalization;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.Services;

namespace Pim.Module.NoteTaskSuggestions.Jobs;

internal sealed class NoteTaskSuggestionExtractionJob(
    PimDbContext db,
    CalendarService calendar,
    INoteTaskSuggestionModelClient model,
    INoteTaskSuggestionSourceReader sourceReader,
    TimeProvider timeProvider,
    ILogger<NoteTaskSuggestionExtractionJob> logger,
    NoteMaterialUploadStore materials)
{
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(5);

    private IQueryable<NoteTaskSuggestionExtractionEntity> PendingExtractions(DateTimeOffset staleBefore) =>
        db.Set<NoteTaskSuggestionExtractionEntity>()
            .Where(x => x.Status == NoteTaskSuggestionExtractionStatuses.Queued ||
                (x.Status == NoteTaskSuggestionExtractionStatuses.Running && x.UpdatedAt < staleBefore));

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(Guid owner, Guid extractionId, CancellationToken ct)
    {
        var staleBefore = timeProvider.GetUtcNow() - ClaimLifetime;
        var pending = await PendingExtractions(staleBefore).AsNoTracking()
            .Where(x => x.Id == extractionId && x.UserId == owner)
            .Select(x => new { x.NoteId, x.Revision })
            .SingleOrDefaultAsync(ct);
        if (pending is null) return;
        var revision = pending.Revision;
        Guid? logId = null;
        try
        {
            var extraction = await TryClaimAsync(owner, extractionId, pending.NoteId, revision, staleBefore, ct);
            if (extraction is null) return;
            revision = extraction.Revision;
            var source = await sourceReader.ReadAsync(
                extraction.ArtifactId, extraction.ArtifactVersionId, ct);
            if (source.NoteId != extraction.NoteId ||
                source.ArtifactId != extraction.ArtifactId ||
                source.ArtifactVersionId != extraction.ArtifactVersionId ||
                !string.Equals(source.ContentSha256, extraction.SourceContentSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new DomainException(40901, "固定总结/概览来源已变化，请重新核对");
            IReadOnlyList<NoteTaskSuggestionDraft> drafts;
            if (extraction.SourceKind == NoteTaskSuggestionSourceKinds.DerivedRecommendations)
            {
                if (source.Recommendations is null)
                    throw new DomainException(40901, "固定派生版本未保存结构化 recommendations");
                drafts = source.Recommendations.Select((recommendation, index) =>
                    FromDerivedRecommendation(recommendation, index)).ToArray();
            }
            else
            {
                var result = await model.ExtractAsync(owner, extraction, ct);
                logId = result.LogId;
                if (result.Status == AiRequestStatus.Running)
                    return;
                if (result.Status != AiRequestStatus.Succeeded || string.IsNullOrWhiteSpace(result.ResponseText))
                {
                    await FailAsync(owner, extractionId, extraction.NoteId, result.LogId,
                        "ai_" + result.Status.ToString().ToLowerInvariant(),
                        result.ErrorMessage ?? "文本模型未返回可用的任务建议；不会自动重发",
                        extraction.Revision, ct);
                    return;
                }
                try
                {
                    drafts = NoteTaskSuggestionPrompt.Parse(result.ResponseText);
                }
                catch (InvalidDataException error)
                {
                    await FailAsync(owner, extractionId, extraction.NoteId, result.LogId,
                        "model_output_invalid",
                        error.Message, extraction.Revision, ct);
                    return;
                }
            }

            await PersistSuccessAsync(
                owner, extractionId, extraction.NoteId, extraction.Revision,
                logId, drafts, source.SourceReferenceCorpus, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DomainException error)
        {
            await FailAsync(owner, extractionId, pending.NoteId, logId,
                error.ErrorCode == 40901 ? "destination_changed" : "extraction_blocked",
                error.Message, revision, ct);
        }
        catch (Exception error) when (
            error is DbUpdateException or IOException or InvalidDataException or
                System.Text.Json.JsonException)
        {
            logger.LogWarning(error,
                "Task suggestion extraction {ExtractionId} failed at a durable checkpoint", extractionId);
            await FailAsync(owner, extractionId, pending.NoteId, logId, "checkpoint_failed",
                "任务建议提取检查点写入失败；不会自动重发，请核对后新建请求",
                revision, ct);
        }
    }

    private Task<NoteTaskSuggestionExtractionEntity?> TryClaimAsync(Guid owner, Guid extractionId,
        Guid noteId, Guid revision, DateTimeOffset staleBefore, CancellationToken ct) =>
        AdvisoryLock.RunAsync<NoteTaskSuggestionExtractionEntity?>(db,
            NoteTaskSuggestionService.NoteKey(noteId), async () =>
        {
            var row = await PendingExtractions(staleBefore)
                .SingleOrDefaultAsync(x => x.UserId == owner && x.NoteId == noteId &&
                    x.Id == extractionId && x.Revision == revision, ct);
            if (row is null) return null;

            // A stale running worker can reconcile the original request by its immutable id.
            // Preserve its revision so a slow, still-live worker can deliver the same reply.
            var replay = row.Status == NoteTaskSuggestionExtractionStatuses.Running &&
                await db.AiRequestLogs.AsNoTracking().AnyAsync(log =>
                    log.UserId == owner && log.ClientRequestId == extractionId, ct);
            var stopped = row.ErrorCode == NoteTaskSuggestionPurgeContributor.RecycledCode;
            await using var lifecycle = replay || stopped
                ? await TryLockResultWriteAsync(owner, noteId, ct)
                : await materials.LockActiveNoteAsync(owner, noteId, ct);
            if (lifecycle is null) return null;

            var now = timeProvider.GetUtcNow();
            if (stopped && !replay)
            {
                NoteTaskSuggestionPurgeContributor.MarkStopped(row, now);
                await db.SaveChangesAsync(ct);
                return null;
            }

            row.Status = NoteTaskSuggestionExtractionStatuses.Running;
            row.AttemptCount++;
            row.StartedAt ??= now;
            row.UpdatedAt = now;
            if (!replay) row.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            // Treat the claim as a snapshot. Recycle can update the durable stop marker
            // through a different context before this worker settles the receipt.
            db.Entry(row).State = EntityState.Detached;
            return row;
        }, ct);

    [AutomaticRetry(Attempts = 0)]
    public async Task RunQueuedAsync(CancellationToken ct)
    {
        var staleBefore = timeProvider.GetUtcNow() - ClaimLifetime;
        var pending = await PendingExtractions(staleBefore).AsNoTracking()
            .OrderBy(x => x.CreatedAt)
            .Take(20)
            .Select(x => new { x.UserId, x.Id })
            .ToListAsync(ct);
        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await RunAsync(item.UserId, item.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                logger.LogWarning(error,
                    "Queued task suggestion extraction {ExtractionId} failed; later rows continue",
                    item.Id);
            }
        }
    }

    private async Task PersistSuccessAsync(
        Guid owner,
        Guid extractionId,
        Guid noteId,
        Guid expectedRevision,
        Guid? logId,
        IReadOnlyList<NoteTaskSuggestionDraft> drafts,
        string sourceReferenceCorpus,
        CancellationToken ct)
    {
        await AdvisoryLock.RunAsync(db, NoteTaskSuggestionService.NoteKey(noteId), async () =>
        {
            await using var lifecycle = await TryLockResultWriteAsync(owner, noteId, ct);
            if (lifecycle is null) return 0;
            var extraction = await db.Set<NoteTaskSuggestionExtractionEntity>()
                .SingleOrDefaultAsync(x => x.Id == extractionId && x.UserId == owner &&
                    x.NoteId == noteId, ct);
            if (extraction is null || extraction.Status != NoteTaskSuggestionExtractionStatuses.Running ||
                extraction.Revision != expectedRevision)
                return 0;

            var existing = await db.Set<NoteTaskSuggestionEntity>()
                .Where(x => x.ExtractionId == extractionId && x.UserId == owner)
                .OrderBy(x => x.Ordinal)
                .ToListAsync(ct);
            if (existing.Count > 0)
            {
                extraction.SuggestionCount = existing.Count;
                extraction.Status = NoteTaskSuggestionExtractionStatuses.Succeeded;
                extraction.AiCallLogId = logId == Guid.Empty ? null : logId;
                extraction.ErrorCode = null;
                extraction.ErrorMessage = null;
                extraction.FinishedAt = timeProvider.GetUtcNow();
                extraction.UpdatedAt = extraction.FinishedAt.Value;
                extraction.Revision = Guid.NewGuid();
                await db.SaveChangesAsync(ct);
                return existing.Count;
            }

            var now = timeProvider.GetUtcNow();
            var existingItems = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
                .Where(x => x.UserId == owner && x.NoteId == extraction.NoteId &&
                    x.ArtifactVersionId == extraction.ArtifactVersionId &&
                    (x.Status == NoteTaskSuggestionStatuses.Draft ||
                     x.Status == NoteTaskSuggestionStatuses.Confirmed ||
                     x.Status == NoteTaskSuggestionStatuses.Dismissed))
                .ToListAsync(ct);
            var existingRecommendationIndexes = existingItems
                .Where(x => x.RecommendationIndex.HasValue)
                .Select(x => x.RecommendationIndex!.Value)
                .ToHashSet();
            var eventCalendarId = existingItems.Any(x => x.Kind == NoteTaskSuggestionKinds.Event) ||
                drafts.Any(x => x.Kind == NoteTaskSuggestionKindDto.Event)
                    ? await calendar.GetOrCreateDefaultEventCalendarIdAsync(owner, ct)
                    : (Guid?)null;
            var priorItems = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
                .Where(x => x.UserId == owner && x.NoteId == extraction.NoteId &&
                    x.StableItemKey != null)
                .OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.Ordinal)
                .ThenBy(x => x.Id)
                .ToListAsync(ct);
            var knownItems = priorItems.Concat(existingItems).ToArray();
            var activeTaskIds = await ExistingTaskIdsAsync(owner, knownItems, ct);
            var activeEventIds = await ExistingEventIdsAsync(owner, knownItems, ct);
            var seenFingerprints = new HashSet<string>(StringComparer.Ordinal);
            var seenStableKeys = new HashSet<string>(StringComparer.Ordinal);
            var stableKeyCounts = drafts
                .Select(draft => HasUniqueActionIdentity(sourceReferenceCorpus, draft,
                    out var sourceReference, out var actionReference)
                    ? NoteTaskSuggestionService.StableItemKeyFor(
                        extraction.NoteId, draft.Kind.ToString(), sourceReference, actionReference)
                    : null)
                .Where(key => key is not null)
                .GroupBy(key => key!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            foreach (var item in existingItems)
            {
                if (item.Status is NoteTaskSuggestionStatuses.Draft or
                    NoteTaskSuggestionStatuses.Dismissed)
                {
                    seenFingerprints.Add(NoteTaskSuggestionService.ItemFingerprint(
                        item, NoteTaskSuggestionService.FingerprintCalendarId(item, eventCalendarId)));
                    continue;
                }
                if (item.Status != NoteTaskSuggestionStatuses.Confirmed)
                    continue;

                var active = item.Kind == NoteTaskSuggestionKinds.Event
                    ? item.EventId is { } eventId && activeEventIds.Contains(eventId)
                    : item.TaskId is { } taskId && activeTaskIds.Contains(taskId);
                if (!active)
                    continue;

                seenFingerprints.Add(NoteTaskSuggestionService.ItemFingerprint(
                    item, NoteTaskSuggestionService.FingerprintCalendarId(item, eventCalendarId)));
                if (item.ItemFingerprint is { } storedFingerprint)
                    seenFingerprints.Add(storedFingerprint);
            }
            var ordinal = 0;
            var added = 0;
            foreach (var draft in drafts)
            {
                if (draft.RecommendationIndex is { } recommendationIndex &&
                    existingRecommendationIndexes.Contains(recommendationIndex))
                    continue;
                var entity = new NoteTaskSuggestionEntity
                {
                    UserId = owner,
                    ExtractionId = extraction.Id,
                    Ordinal = ordinal++,
                    NoteId = extraction.NoteId,
                    ArtifactId = extraction.ArtifactId,
                    ArtifactVersionId = extraction.ArtifactVersionId,
                    SourceContentSha256 = extraction.SourceContentSha256,
                    SourceInputSha256 = extraction.SourceInputSha256,
                    SourceManifestSha256 = extraction.SourceManifestSha256,
                    SourceGenerationTaskId = extraction.SourceGenerationTaskId,
                    Title = draft.Title,
                    Kind = draft.Kind.ToString(),
                    Description = draft.Description,
                    Priority = draft.Priority,
                    Due = draft.Due,
                    StartAt = draft.Start,
                    EndAt = draft.End,
                    TimeZoneId = draft.TimeZoneId,
                    SourceReference = draft.SourceReference,
                    ActionReference = draft.ActionReference,
                    RecommendationIndex = draft.RecommendationIndex,
                    Status = NoteTaskSuggestionStatuses.Draft,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                if (HasUniqueActionIdentity(sourceReferenceCorpus, draft,
                        out var sourceReference, out var actionReference))
                {
                    entity.ActionReference = actionReference;
                    var candidateKey = NoteTaskSuggestionService.StableItemKeyFor(
                        entity.NoteId, entity.Kind, sourceReference, actionReference);
                    if (stableKeyCounts[candidateKey] == 1)
                        entity.StableItemKey = candidateKey;
                }

                NoteTaskSuggestionEntity? prior = null;
                if (entity.StableItemKey is { } stableKey)
                {
                    if (!seenStableKeys.Add(stableKey))
                        continue;
                    prior = priorItems.LastOrDefault(x => x.StableItemKey == stableKey);
                    if (prior?.ArtifactVersionId == extraction.ArtifactVersionId)
                        continue;
                    if (prior?.Status == NoteTaskSuggestionStatuses.Dismissed)
                    {
                        entity.Status = NoteTaskSuggestionStatuses.Dismissed;
                        entity.DismissedAt = now;
                    }
                    else if (prior is { Status: NoteTaskSuggestionStatuses.Confirmed } &&
                        ImportantFieldsMatch(prior, entity) && HasExistingTarget(
                            prior, activeTaskIds, activeEventIds))
                    {
                        entity.Status = NoteTaskSuggestionStatuses.Confirmed;
                        entity.TaskId = prior.TaskId;
                        entity.EventId = prior.EventId;
                        entity.CalendarId = prior.CalendarId;
                        entity.TaskBookId = prior.TaskBookId;
                        entity.Resolution = prior.Resolution ?? "Created";
                        entity.ConfirmedAt = prior.ConfirmedAt;
                    }
                }

                var fingerprint = NoteTaskSuggestionService.ItemFingerprint(
                    entity, NoteTaskSuggestionService.FingerprintCalendarId(entity, eventCalendarId));
                if (prior is null && entity.StableItemKey is null &&
                    draft.RecommendationIndex is null && !seenFingerprints.Add(fingerprint))
                    continue;
                db.Set<NoteTaskSuggestionEntity>().Add(entity);
                if (entity.Status == NoteTaskSuggestionStatuses.Confirmed &&
                    CurrentTargetId(entity) is { } targetId)
                    await PreserveCurrentLinkAcrossVersionsAsync(
                        owner, entity, targetId, entity.Resolution ?? "Created", now, ct);
                added++;
            }

            extraction.SuggestionCount = added;
            extraction.Status = NoteTaskSuggestionExtractionStatuses.Succeeded;
            extraction.AiCallLogId = logId == Guid.Empty ? null : logId;
            extraction.ErrorCode = null;
            extraction.ErrorMessage = null;
            extraction.FinishedAt = now;
            extraction.UpdatedAt = now;
            extraction.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            return added;
        }, ct);
    }

    private static NoteTaskSuggestionDraft FromDerivedRecommendation(
        NoteDerivedTaskSuggestionDraft recommendation, int index)
    {
        if (!Enum.TryParse<NoteTaskSuggestionKindDto>(recommendation.Kind, out var kind) ||
            !Enum.IsDefined(kind))
            throw new InvalidDataException("固定派生版本包含不支持的 recommendation kind");

        DateTimeOffset? due = null;
        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        if (kind == NoteTaskSuggestionKindDto.Task && recommendation.Due is { } dueText)
        {
            if (!DateTimeOffset.TryParse(dueText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDue))
                throw new InvalidDataException("固定派生版本包含不可解析的任务截止时间");
            due = parsedDue;
        }
        else if (kind == NoteTaskSuggestionKindDto.Event && recommendation.Start is { } startText &&
            recommendation.End is { } endText)
        {
            if (!NoteTaskSuggestionTimeZone.TryConvertToUtc(startText, recommendation.TimeZoneId,
                    out var parsedStart, out _) ||
                !NoteTaskSuggestionTimeZone.TryConvertToUtc(endText, recommendation.TimeZoneId,
                    out var parsedEnd, out _) || parsedEnd <= parsedStart)
                throw new InvalidDataException("固定派生版本包含不可核对的日程时间或时区");
            start = parsedStart;
            end = parsedEnd;
        }

        return new(kind, recommendation.Title, recommendation.Description, recommendation.Priority,
            due, start, end, recommendation.TimeZoneId, recommendation.SourceReference,
            recommendation.ActionReference, index);
    }

    private static bool HasUniqueActionIdentity(
        string sourceReferenceCorpus,
        NoteTaskSuggestionDraft draft,
        out string sourceReference,
        out string actionReference)
    {
        sourceReference = draft.SourceReference ?? string.Empty;
        actionReference = draft.ActionReference ?? string.Empty;
        if (sourceReference.Length == 0 || actionReference.Length == 0 ||
            !NoteTaskSuggestionService.HasUniqueSourceReference(
                sourceReferenceCorpus, sourceReference, out var uniqueSource) || !uniqueSource ||
            !NoteTaskSuggestionService.HasUniqueSourceReference(
                sourceReference, actionReference, out var uniqueAction) || !uniqueAction)
            return false;
        return true;
    }

    private async Task<HashSet<Guid>> ExistingTaskIdsAsync(
        Guid owner,
        IReadOnlyList<NoteTaskSuggestionEntity> items,
        CancellationToken ct)
    {
        var ids = items
            .Where(x => x.Kind == NoteTaskSuggestionKinds.Task && x.TaskId.HasValue)
            .Select(x => x.TaskId!.Value)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
            return [];

        return (await db.Set<TaskEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.UserId == owner && x.DeletedAt == null && ids.Contains(x.Id))
            .Select(x => x.Id)
            .ToListAsync(ct)).ToHashSet();
    }

    private async Task PreserveCurrentLinkAcrossVersionsAsync(
        Guid owner,
        NoteTaskSuggestionEntity entity,
        Guid targetId,
        string resolution,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (entity.StableItemKey is not { } stableItemKey)
            return;

        var suggestionIds = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == entity.NoteId &&
                x.StableItemKey == stableItemKey)
            .Select(x => x.Id)
            .ToListAsync(ct);
        suggestionIds.Add(entity.Id);
        var links = await db.Set<NoteTaskSuggestionLinkEntity>()
            .Where(x => x.UserId == owner && suggestionIds.Contains(x.SuggestionId) && x.IsCurrent)
            .ToListAsync(ct);
        var preserved = links
            .Where(x => x.Kind == entity.Kind && x.TargetId == targetId)
            .OrderByDescending(x => x.LinkedAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefault();
        foreach (var link in links)
        {
            if (preserved?.Id == link.Id)
                continue;
            link.IsCurrent = false;
            link.ReplacedAt = now;
        }

        if (preserved is null)
            db.Set<NoteTaskSuggestionLinkEntity>().Add(new()
            {
                UserId = owner,
                NoteId = entity.NoteId,
                Suggestion = entity,
                Kind = entity.Kind,
                TargetId = targetId,
                Resolution = resolution,
                IsCurrent = true,
                LinkedAt = now
            });
    }

    private static Guid? CurrentTargetId(NoteTaskSuggestionEntity entity) =>
        entity.Kind == NoteTaskSuggestionKinds.Task ? entity.TaskId : entity.EventId;

    private static bool HasExistingTarget(
        NoteTaskSuggestionEntity entity,
        IReadOnlySet<Guid> taskIds,
        IReadOnlySet<Guid> eventIds) =>
        entity.Kind == NoteTaskSuggestionKinds.Task
            ? entity.TaskId is { } taskId && taskIds.Contains(taskId)
            : entity.EventId is { } eventId && eventIds.Contains(eventId);

    private static bool ImportantFieldsMatch(
        NoteTaskSuggestionEntity previous, NoteTaskSuggestionEntity current) =>
        previous.Kind == NoteTaskSuggestionKinds.Event
            ? SamePostgresInstant(previous.StartAt, current.StartAt) &&
                SamePostgresInstant(previous.EndAt, current.EndAt)
            : previous.Due == current.Due;

    private static bool SamePostgresInstant(DateTimeOffset? left, DateTimeOffset? right) =>
        TruncateToPostgresPrecision(left) == TruncateToPostgresPrecision(right);

    private static DateTimeOffset? TruncateToPostgresPrecision(DateTimeOffset? value) =>
        value is { } timestamp
            ? new DateTimeOffset(
                timestamp.UtcDateTime.Ticks / TimeSpan.TicksPerMicrosecond *
                TimeSpan.TicksPerMicrosecond,
                TimeSpan.Zero)
            : null;

    private async Task<HashSet<Guid>> ExistingEventIdsAsync(
        Guid owner,
        IReadOnlyList<NoteTaskSuggestionEntity> items,
        CancellationToken ct)
    {
        var ids = items
            .Where(x => x.Kind == NoteTaskSuggestionKinds.Event && x.EventId.HasValue)
            .Select(x => x.EventId!.Value)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
            return [];

        return (await db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.DeletedAt == null && ids.Contains(x.Id) && x.Calendar.UserId == owner)
            .Select(x => x.Id)
            .ToListAsync(ct)).ToHashSet();
    }

    private Task FailAsync(
        Guid owner,
        Guid extractionId,
        Guid noteId,
        Guid? logId,
        string code,
        string message,
        Guid expectedRevision,
        CancellationToken ct)
        => AdvisoryLock.RunAsync(db, NoteTaskSuggestionService.NoteKey(noteId), async () =>
        {
            // The ledger changes before the queue transaction commits. Conversely, a fast
            // restore can make the ledger active again while the stop marker still applies.
            var sendBlocked = code is "ai_cancelled" or "destination_changed";
            var recycled = sendBlocked && await materials.GetMcpNoteStatusAsync(owner, noteId, ct) == "Recycled";
            await using var lifecycle = await TryLockResultWriteAsync(owner, noteId, ct);
            if (lifecycle is null) return false;
            var extraction = await db.Set<NoteTaskSuggestionExtractionEntity>()
                .SingleOrDefaultAsync(x => x.Id == extractionId && x.UserId == owner &&
                    x.NoteId == noteId, ct);
            if (extraction is null ||
                extraction.Status is NoteTaskSuggestionExtractionStatuses.Succeeded or
                    NoteTaskSuggestionExtractionStatuses.Failed ||
                extraction.Revision != expectedRevision)
                return false;

            var now = timeProvider.GetUtcNow();
            extraction.AiCallLogId = logId is { } id && id != Guid.Empty ? id : extraction.AiCallLogId;
            if (sendBlocked && (recycled || extraction.ErrorCode == NoteTaskSuggestionPurgeContributor.RecycledCode))
            {
                NoteTaskSuggestionPurgeContributor.MarkStopped(extraction, now);
            }
            else
            {
                extraction.Status = NoteTaskSuggestionExtractionStatuses.Failed;
                extraction.ErrorCode = Trim(code, 80);
                extraction.ErrorMessage = Trim(message, 2000);
                extraction.FinishedAt = now;
                extraction.UpdatedAt = now;
                extraction.Revision = Guid.NewGuid();
            }
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private async Task<IAsyncDisposable?> TryLockResultWriteAsync(Guid owner, Guid noteId, CancellationToken ct)
    {
        try
        {
            return await materials.LockResultWriteAsync(owner, noteId, ct);
        }
        catch (DomainException error) when (error.ErrorCode is 40401 or 40901)
        {
            // Once permanent cleanup owns the note, even a failure checkpoint is a late write.
            return null;
        }
    }
}
