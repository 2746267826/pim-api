using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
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
            IReadOnlyList<NoteTaskSuggestionDraft> drafts;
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

            await PersistSuccessAsync(
                owner, extractionId, extraction.NoteId, extraction.Revision,
                result.LogId, drafts, ct);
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
        Guid logId,
        IReadOnlyList<NoteTaskSuggestionDraft> drafts,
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
                     x.Status == NoteTaskSuggestionStatuses.Confirmed))
                .ToListAsync(ct);
            var eventCalendarId = existingItems.Any(x => x.Kind == NoteTaskSuggestionKinds.Event) ||
                drafts.Any(x => x.Kind == NoteTaskSuggestionKindDto.Event)
                    ? await calendar.GetOrCreateDefaultEventCalendarIdAsync(owner, ct)
                    : (Guid?)null;
            var activeTaskIds = await ActiveTaskIdsAsync(owner, existingItems, ct);
            var activeEventIds = await ActiveEventIdsAsync(owner, existingItems, ct);
            var seenFingerprints = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in existingItems)
            {
                if (item.Status == NoteTaskSuggestionStatuses.Draft)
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
                    AllDay = draft.AllDay,
                    AllDayStartDate = draft.AllDayStartDate,
                    AllDayEndDateExclusive = draft.AllDayEndDateExclusive,
                    IsReminderOn = draft.IsReminderOn,
                    ReminderMinutesBeforeStart = draft.ReminderMinutesBeforeStart,
                    Status = NoteTaskSuggestionStatuses.Draft,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                var fingerprint = NoteTaskSuggestionService.ItemFingerprint(
                    entity, NoteTaskSuggestionService.FingerprintCalendarId(entity, eventCalendarId));
                if (!seenFingerprints.Add(fingerprint))
                    continue;
                db.Set<NoteTaskSuggestionEntity>().Add(entity);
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

    private async Task<HashSet<Guid>> ActiveTaskIdsAsync(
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

        return (await db.Set<TaskEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && ids.Contains(x.Id))
            .Select(x => x.Id)
            .ToListAsync(ct)).ToHashSet();
    }

    private async Task<HashSet<Guid>> ActiveEventIdsAsync(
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

        return (await db.Set<EventEntity>().AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.Calendar.UserId == owner)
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
