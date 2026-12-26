using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.Jobs;

namespace Pim.Module.NoteTaskSuggestions.Services;

internal sealed class NoteTaskSuggestionService(
    PimDbContext db,
    ICurrentUserService currentUser,
    INoteTaskSuggestionSourceReader sourceReader,
    CalendarService calendar,
    TimeProvider timeProvider,
    ILogger<NoteTaskSuggestionService> logger,
    NoteMaterialUploadStore materials,
    IBackgroundJobClient? jobs = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Guid Owner => currentUser.UserId ?? throw new DomainException(40101, "请先登录");

    public async Task<NoteTaskSuggestionExtractionDto> StartExtractionAsync(
        StartNoteTaskSuggestionExtractionRequest request, CancellationToken ct)
    {
        var owner = Owner;
        ValidateStartRequest(request, owner);
        var fingerprint = Fingerprint(request);
        var existing = await FindExtractionByRequestAsync(owner, request.RequestId, ct);
        await materials.EnsureNoteActiveAsync(owner, request.NoteId, ct);
        if (existing is not null)
            return ReplayExtraction(existing, fingerprint);
        if (jobs is null)
            throw new DomainException(50301,
                "任务建议后台处理未配置；本次未创建提取记录，请稍后重试");

        var source = await sourceReader.ReadAsync(request.ArtifactId, request.VersionId, ct);
        if (source.NoteId != request.NoteId || source.ArtifactId != request.ArtifactId ||
            source.ArtifactVersionId != request.VersionId)
            throw new DomainException(40901, "任务建议来源与固定笔记版本不一致");
        if (!HashEquals(source.ContentSha256, request.ExpectedContentSha256))
            throw new DomainException(40901, "笔记版本内容已变化，请刷新后重新核对来源");
        if (source.ContentMarkdown.Length > NoteTaskSuggestionPrompt.MaxSourceCharacters)
            throw new DomainException(41301,
                $"笔记内容 {source.ContentMarkdown.Length} 字，超过任务提取当前单次上限 " +
                $"{NoteTaskSuggestionPrompt.MaxSourceCharacters} 字；不会静默截断");

        await ValidateTextProfileAsync(owner, request.Consent, ct);
        var now = timeProvider.GetUtcNow();
        var created = false;
        NoteTaskSuggestionExtractionEntity extraction;
        try
        {
            // All suggestion writers take the note lock before the material ledger. Recycle
            // joins this same lock before stopping the queue, including an uncommitted insert.
            var outcome = await AdvisoryLock.RunAsync(db, NoteKey(source.NoteId), async () =>
            {
                await using var lifecycle = await materials.LockActiveNoteAsync(owner, source.NoteId, ct);
                var before = await FindExtractionByRequestAsync(owner, request.RequestId, ct);
                if (before is not null) return (ReplayEntity(before, fingerprint), false);

                var entity = new NoteTaskSuggestionExtractionEntity
                {
                    UserId = owner,
                    RequestId = request.RequestId,
                    RequestFingerprint = fingerprint,
                    NoteId = source.NoteId,
                    ArtifactId = source.ArtifactId,
                    ArtifactVersionId = source.ArtifactVersionId,
                    SourceContentSha256 = NormalizeHash(source.ContentSha256),
                    SourceInputSha256 = NormalizeHash(source.InputSha256),
                    SourceManifestSha256 = NormalizeHash(source.ManifestSha256),
                    SourceGenerationTaskId = source.GenerationTaskId,
                    SourceContentMarkdown = source.ContentMarkdown,
                    ModelProfileId = request.Consent.ModelId,
                    ModelRevision = request.Consent.ModelRevision,
                    ModelEndpoint = request.Consent.Endpoint.Trim(),
                    PromptVersion = NoteTaskSuggestionPrompt.Version,
                    Status = NoteTaskSuggestionExtractionStatuses.Queued,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Set<NoteTaskSuggestionExtractionEntity>().Add(entity);
                await db.SaveChangesAsync(ct);
                return (entity, true);
            }, ct);
            extraction = outcome.Item1;
            created = outcome.Item2;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            existing = await FindExtractionByRequestAsync(owner, request.RequestId, ct);
            if (existing is null) throw;
            await materials.EnsureNoteActiveAsync(owner, request.NoteId, ct);
            extraction = ReplayEntity(existing, fingerprint);
            created = false;
        }

        if (created)
        {
            try
            {
                jobs.Enqueue<NoteTaskSuggestionExtractionJob>(
                    job => job.RunAsync(owner, extraction.Id, CancellationToken.None));
            }
            catch (Exception error)
            {
                // The durable Queued row is the source of truth; the recurring dispatcher will retry.
                logger.LogWarning(error,
                    "Task suggestion extraction {ExtractionId} stayed queued because Hangfire enqueue failed",
                    extraction.Id);
            }
        }

        return Map(extraction);
    }

    public async Task<NoteTaskSuggestionExtractionDto> GetExtractionAsync(Guid id, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct)
            ?? throw new DomainException(40401, "任务建议提取记录不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "任务建议提取记录不存在");
        return Map(entity);
    }

    public async Task<NoteTaskSuggestionListDto> ListAsync(
        Guid? noteId, NoteTaskSuggestionStatusDto? status, CancellationToken ct)
    {
        var owner = Owner;
        var query = db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner);
        if (noteId is { } note)
        {
            if (!await IsVisibleAsync(owner, note, ct))
                return new(0, []);
            query = query.Where(x => x.NoteId == note);
        }
        else
        {
            var deleted = (await materials.ListDeletedAsync(owner, ct)).Select(x => x.NoteId).ToArray();
            if (deleted.Length != 0)
                query = query.Where(x => !deleted.Contains(x.NoteId));
        }
        if (status is { } wanted)
            query = query.Where(x => x.Status == wanted.ToString());

        var items = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Ordinal)
            .Take(200)
            .ToListAsync(ct);
        return new(items.Count, items.Select(Map).ToArray());
    }

    /// <summary>
    /// Reads suggestions for the native-note MCP aggregate, including a recycled note whose
    /// retained suggestions are still part of the deletion preview and restore view.
    /// </summary>
    public async Task<NoteTaskSuggestionMcpListDto> ListForMcpAsync(
        Guid noteId, NoteTaskSuggestionStatusDto? status, CancellationToken ct,
        int offset = 0, int limit = 200)
    {
        var owner = Owner;
        if (offset < 0 || limit is < 1 or > 200)
            throw new DomainException(40001, "建议分页范围无效，单页最多200条");
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, noteId, ct);
        var query = db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == noteId);
        if (status is { } wanted)
            query = query.Where(x => x.Status == wanted.ToString());

        var total = await query.CountAsync(ct);
        if (offset > total)
            throw new DomainException(40001, "建议分页偏移超过总数");
        var items = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Ordinal)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);
        return new(total, items.Select(MapForMcp).ToArray());
    }

    public async Task<(int TaskCount, int EventCount)> CountForMcpAsync(
        Guid noteId, CancellationToken ct)
    {
        var owner = Owner;
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, noteId, ct);
        var query = db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == noteId);
        var taskCount = await query.CountAsync(x => x.Kind == "Task", ct);
        var eventCount = await query.CountAsync(x => x.Kind == "Event", ct);
        return (taskCount, eventCount);
    }

    public async Task<IReadOnlyList<NoteTaskSuggestionExtractionDto>> ListExtractionsAsync(
        Guid noteId, CancellationToken ct)
    {
        var owner = Owner;
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, noteId, ct);
        var items = await db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == noteId)
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Take(100)
            .ToListAsync(ct);
        return items.Select(Map).ToArray();
    }

    public async Task<NoteTaskSuggestionExtractionPageDto> ListExtractionsPageAsync(
        Guid noteId, int offset, int limit, CancellationToken ct)
    {
        var owner = Owner;
        if (offset < 0 || limit is < 1 or > 100)
            throw new DomainException(40001, "提取记录分页范围无效，单页最多100条");
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, noteId, ct);
        var query = db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == noteId);
        var total = await query.CountAsync(ct);
        if (offset > total)
            throw new DomainException(40001, "提取记录分页偏移超过总数");
        var items = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);
        return new(total, offset, items.Select(Map).ToArray());
    }

    public async Task<NoteTaskSuggestionDto> GetAsync(Guid id, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct)
            ?? throw new DomainException(40401, "任务建议不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "任务建议不存在");
        return Map(entity);
    }

    public async Task<NoteTaskSuggestionMcpDto> GetForMcpAsync(Guid id, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct)
            ?? throw new DomainException(40401, "任务建议不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "任务建议不存在");
        return MapForMcp(entity);
    }

    public async Task<NoteTaskSuggestionDto> UpdateAsync(
        Guid id, UpdateNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        var entity = await UpdateCoreAsync(id, request, null, ct);
        return Map(entity);
    }

    public async Task<NoteTaskSuggestionMcpDto> UpdateForMcpAsync(
        Guid id, UpdateNoteTaskSuggestionMcpRequest request, CancellationToken ct)
    {
        var baseRequest = new UpdateNoteTaskSuggestionRequest(
            request.ExpectedRevision, request.Title, request.Description, request.Priority,
            request.Due, request.TaskBookId, request.CalendarId, request.Start, request.End,
            request.TimeZoneId);
        var eventFields = new McpEventFields(request.AllDay, request.AllDayStartDate,
            request.AllDayEndDateExclusive, request.IsReminderOn,
            request.ReminderMinutesBeforeStart);
        var entity = await UpdateCoreAsync(id, baseRequest, eventFields, ct);
        return MapForMcp(entity);
    }

    private async Task<NoteTaskSuggestionEntity> UpdateCoreAsync(
        Guid id, UpdateNoteTaskSuggestionRequest request, McpEventFields? eventFields,
        CancellationToken ct)
    {
        var owner = Owner;
        var noteId = await RequireNoteIdAsync(owner, id, ct);
        return await AdvisoryLock.RunAsync(db, NoteKey(noteId), async () =>
        {
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, noteId, ct);
            var entity = await RequireSuggestionAsync(owner, id, ct);
            RequireDraft(entity);
            var eventTimes = ValidateEditableFields(request, entity.Kind);
            if (entity.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务建议已被修改，请刷新后重试");

            await ValidateReferencesAsync(owner, entity.Kind, request.CalendarId, request.TaskBookId, ct);
            entity.Title = request.Title.Trim();
            entity.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            entity.Priority = request.Priority;
            if (entity.Kind == NoteTaskSuggestionKinds.Task)
            {
                if (eventFields is { } supplied &&
                    (supplied.AllDay || supplied.AllDayStartDate is not null ||
                     supplied.AllDayEndDateExclusive is not null || supplied.IsReminderOn ||
                     supplied.ReminderMinutesBeforeStart is not null))
                    throw new DomainException(40001, "任务建议不能设置日程全天或提醒字段");
                entity.Due = request.Due?.ToUniversalTime();
                entity.StartAt = null;
                entity.EndAt = null;
                entity.TimeZoneId = null;
            }
            else
            {
                entity.Due = null;
                var start = eventTimes.Start;
                var end = eventTimes.End;
                if (eventFields is { } supplied)
                {
                    var allDayTimes = ValidateMcpEventFields(supplied);
                    start = allDayTimes.Start ?? start;
                    end = allDayTimes.End ?? end;
                    entity.AllDay = supplied.AllDay;
                    entity.AllDayStartDate = supplied.AllDay ? supplied.AllDayStartDate : null;
                    entity.AllDayEndDateExclusive = supplied.AllDay
                        ? supplied.AllDayEndDateExclusive : null;
                    entity.IsReminderOn = supplied.IsReminderOn;
                    entity.ReminderMinutesBeforeStart = supplied.IsReminderOn
                        ? supplied.ReminderMinutesBeforeStart : null;
                }
                entity.StartAt = start;
                entity.EndAt = end;
                entity.TimeZoneId = string.IsNullOrWhiteSpace(request.TimeZoneId)
                    ? null : request.TimeZoneId.Trim();
            }
            if (entity.Kind == NoteTaskSuggestionKinds.Task)
            {
                entity.AllDay = false;
                entity.AllDayStartDate = null;
                entity.AllDayEndDateExclusive = null;
                entity.IsReminderOn = false;
                entity.ReminderMinutesBeforeStart = null;
            }
            entity.TaskBookId = request.TaskBookId;
            entity.CalendarId = request.CalendarId;
            entity.Revision = Guid.NewGuid();
            entity.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return entity;
        }, ct);
    }

    public async Task<NoteTaskSuggestionDto> DismissAsync(
        Guid id, DismissNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        var owner = Owner;
        var noteId = await RequireNoteIdAsync(owner, id, ct);
        return await AdvisoryLock.RunAsync(db, NoteKey(noteId), async () =>
        {
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, noteId, ct);
            var entity = await RequireSuggestionAsync(owner, id, ct);
            if (entity.Status == NoteTaskSuggestionStatuses.Dismissed)
                return Map(entity);
            RequireDraft(entity);
            if (entity.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务建议已被修改，请刷新后重试");

            var now = timeProvider.GetUtcNow();
            entity.Status = NoteTaskSuggestionStatuses.Dismissed;
            entity.DismissedAt = now;
            entity.UpdatedAt = now;
            entity.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            return Map(entity);
        }, ct);
    }

    public async Task<NoteTaskSuggestionDto> ConfirmAsync(
        Guid id, ConfirmNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty)
            throw new DomainException(40001, "确认请求标识不能为空");

        var owner = Owner;
        var noteId = await RequireNoteIdAsync(owner, id, ct);
        return await ConfirmCoreAsync(owner, noteId, id, request, ct);
    }

    private async Task<NoteTaskSuggestionDto> ConfirmCoreAsync(
        Guid owner, Guid noteId, Guid id, ConfirmNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        try
        {
            return await AdvisoryLock.RunAsync(db, NoteKey(noteId), async () =>
            {
                await using var lifecycle = await materials.LockActiveNoteAsync(owner, noteId, ct);
                var entity = await RequireSuggestionAsync(owner, id, ct);

                if (entity.Status == NoteTaskSuggestionStatuses.Confirmed)
                    return await ReplayConfirmedAsync(owner, entity, request.RequestId, ct);
                RequireDraft(entity);
                if (entity.Revision != request.ExpectedRevision)
                    throw new DomainException(40901, "任务建议已被修改，请刷新后重试");
                if (await db.Set<NoteTaskSuggestionEntity>().AnyAsync(x =>
                        x.UserId == owner && x.ConfirmRequestId == request.RequestId && x.Id != id, ct))
                    throw new DomainException(40901, "确认请求标识已绑定另一条任务建议，原结果保留");

                if (entity.Kind == NoteTaskSuggestionKinds.Event)
                {
                    ValidateEventRange(entity);
                    ValidateEventTimeZone(entity);
                    ValidateEventFields(entity);
                }
                else
                {
                    ValidateTaskFields(entity);
                }
                var eventCalendarId = await ResolveFingerprintCalendarIdAsync(entity, ct);
                var fingerprint = ItemFingerprint(entity, eventCalendarId);
                var sameItem = await ListConfirmedSameItemAsync(
                    owner, entity, fingerprint, eventCalendarId, ct);
                var duplicate = await FindActiveConfirmedDuplicateAsync(owner, sameItem, ct);
                if (duplicate is not null)
                    throw DuplicateSuggestion(duplicate);
                var confirmationFingerprint = ConfirmationFingerprint(fingerprint, sameItem.Count);

                if (entity.Kind == NoteTaskSuggestionKinds.Task)
                {
                    var task = await calendar.CreateTaskAsync(new CreateTaskRequest(
                        entity.CalendarId,
                        entity.Title,
                        entity.Description,
                        entity.Priority,
                        null,
                        null,
                        entity.Due,
                        null,
                        null,
                        null,
                        entity.TaskBookId,
                        null), ct);

                    var storedTask = await db.Set<TaskEntity>()
                        .SingleAsync(x => x.Id == task.Id && x.UserId == owner, ct);
                    storedTask.Source = "note-task-suggestion";
                    storedTask.UpdatedAt = timeProvider.GetUtcNow();
                    entity.TaskId = task.Id;
                }
                else
                {
                    var created = await calendar.CreateEventAsync(new CreateEventRequest(
                        eventCalendarId!.Value,
                        entity.Title,
                        entity.Description,
                        null,
                        entity.StartAt!.Value,
                        entity.EndAt!.Value,
                        null,
                        IsAllDay: entity.AllDay,
                        TimeZoneId: entity.TimeZoneId,
                        IsReminderOn: entity.IsReminderOn,
                        ReminderMinutesBeforeStart: entity.ReminderMinutesBeforeStart,
                        AllDayStartDate: entity.AllDay ? entity.AllDayStartDate : null,
                        AllDayEndDateExclusive: entity.AllDay ? entity.AllDayEndDateExclusive : null), ct);

                    var storedEvent = await db.Set<EventEntity>()
                        .Include(x => x.Calendar)
                        .SingleAsync(x => x.Id == created.Id && x.Calendar.UserId == owner, ct);
                    storedEvent.Source = "note-suggestion";
                    storedEvent.UpdatedAt = timeProvider.GetUtcNow();
                    entity.EventId = created.Id;
                    entity.CalendarId = created.CalendarId;
                }

                var now = timeProvider.GetUtcNow();
                entity.Status = NoteTaskSuggestionStatuses.Confirmed;
                entity.ConfirmRequestId = request.RequestId;
                entity.ItemFingerprint = confirmationFingerprint;
                entity.ConfirmedAt = now;
                entity.UpdatedAt = now;
                entity.Revision = Guid.NewGuid();
                await db.SaveChangesAsync(ct);
                return Map(entity);
            }, ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            await materials.EnsureNoteActiveAsync(owner, noteId, ct);
            if (await db.Set<NoteTaskSuggestionEntity>().AsNoTracking().AnyAsync(x =>
                    x.UserId == owner && x.ConfirmRequestId == request.RequestId && x.Id != id, ct))
                throw new DomainException(40901, "确认请求标识已绑定另一条任务建议，原结果保留");
            var stored = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct);
            if (stored is { Status: NoteTaskSuggestionStatuses.Confirmed } &&
                stored.ConfirmRequestId == request.RequestId)
                return await ReplayConfirmedAsync(owner, stored, request.RequestId, ct);
            if (stored is not null)
            {
                var eventCalendarId = await ResolveFingerprintCalendarIdAsync(stored, ct);
                var fingerprint = ItemFingerprint(stored, eventCalendarId);
                var sameItem = await ListConfirmedSameItemAsync(
                    owner, stored, fingerprint, eventCalendarId, ct);
                var duplicate = await FindActiveConfirmedDuplicateAsync(owner, sameItem, ct);
                if (duplicate is not null)
                    throw DuplicateSuggestion(duplicate);
            }
            throw;
        }
    }

    internal static NoteTaskSuggestionDto Map(NoteTaskSuggestionEntity entity) =>
        new(
            entity.Id,
            entity.ExtractionId,
            entity.Ordinal,
            entity.NoteId,
            entity.ArtifactId,
            entity.ArtifactVersionId,
            entity.SourceContentSha256,
            entity.SourceInputSha256,
            entity.SourceManifestSha256,
            entity.SourceGenerationTaskId,
            entity.Title,
            Enum.Parse<NoteTaskSuggestionKindDto>(entity.Kind),
            entity.Description,
            entity.Priority,
            entity.Due,
            entity.StartAt,
            entity.EndAt,
            entity.TimeZoneId,
            entity.TaskBookId,
            entity.CalendarId,
            Enum.Parse<NoteTaskSuggestionStatusDto>(entity.Status),
            entity.Revision,
            entity.TaskId,
            entity.EventId,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.ConfirmedAt,
            entity.DismissedAt);

    private static NoteTaskSuggestionMcpDto MapForMcp(NoteTaskSuggestionEntity entity) =>
        new(
            entity.Id, entity.ExtractionId, entity.Ordinal, entity.NoteId, entity.ArtifactId,
            entity.ArtifactVersionId, entity.SourceContentSha256, entity.SourceInputSha256,
            entity.SourceManifestSha256, entity.SourceGenerationTaskId, entity.Title,
            Enum.Parse<NoteTaskSuggestionKindDto>(entity.Kind), entity.Description, entity.Priority,
            entity.Due, entity.StartAt, entity.EndAt, entity.TimeZoneId, entity.TaskBookId,
            entity.CalendarId, Enum.Parse<NoteTaskSuggestionStatusDto>(entity.Status),
            entity.Revision, entity.TaskId, entity.EventId, entity.CreatedAt, entity.UpdatedAt,
            entity.ConfirmedAt, entity.DismissedAt, entity.AllDay, entity.AllDayStartDate,
            entity.AllDayEndDateExclusive, entity.IsReminderOn, entity.ReminderMinutesBeforeStart);

    internal static NoteTaskSuggestionExtractionDto Map(NoteTaskSuggestionExtractionEntity entity) =>
        new(
            entity.Id,
            entity.RequestId,
            entity.NoteId,
            entity.ArtifactId,
            entity.ArtifactVersionId,
            entity.SourceContentSha256,
            entity.SourceInputSha256,
            entity.SourceManifestSha256,
            entity.SourceGenerationTaskId,
            entity.ModelProfileId,
            entity.ModelRevision,
            entity.ModelEndpoint,
            entity.PromptVersion,
            Enum.Parse<NoteTaskSuggestionExtractionStatusDto>(entity.Status),
            entity.Revision,
            entity.AttemptCount,
            entity.SuggestionCount,
            entity.AiCallLogId,
            entity.ErrorCode,
            entity.ErrorMessage,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.StartedAt,
            entity.FinishedAt);

    private async Task<NoteTaskSuggestionEntity> RequireSuggestionAsync(
        Guid owner, Guid id, CancellationToken ct) =>
        await db.Set<NoteTaskSuggestionEntity>()
            .Include(x => x.Extraction)
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct)
        ?? throw new DomainException(40401, "任务建议不存在");

    private async Task<Guid> RequireNoteIdAsync(Guid owner, Guid id, CancellationToken ct) =>
        await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.Id == id && x.UserId == owner)
            .Select(x => (Guid?)x.NoteId)
            .SingleOrDefaultAsync(ct)
        ?? throw new DomainException(40401, "任务建议不存在");

    private async Task<bool> IsVisibleAsync(Guid owner, Guid noteId, CancellationToken ct)
    {
        try
        {
            await materials.EnsureNoteActiveAsync(owner, noteId, ct);
            return true;
        }
        catch (DomainException error) when (error.ErrorCode is 40401 or 40901)
        {
            return false;
        }
    }

    private async Task<NoteTaskSuggestionExtractionEntity?> FindExtractionByRequestAsync(
        Guid owner, Guid requestId, CancellationToken ct) =>
        await db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == owner && x.RequestId == requestId, ct);

    private static NoteTaskSuggestionExtractionDto ReplayExtraction(
        NoteTaskSuggestionExtractionEntity entity, string fingerprint) =>
        Map(ReplayEntity(entity, fingerprint));

    private static NoteTaskSuggestionExtractionEntity ReplayEntity(
        NoteTaskSuggestionExtractionEntity entity, string fingerprint)
    {
        if (!string.Equals(entity.RequestFingerprint, fingerprint, StringComparison.Ordinal))
            throw new DomainException(40901, "同一提取请求标识已绑定另一份来源或模型，原记录保留");
        return entity;
    }

    private static void ValidateStartRequest(
        StartNoteTaskSuggestionExtractionRequest request, Guid owner)
    {
        if (request.RequestId == Guid.Empty || request.NoteId == Guid.Empty ||
            request.ArtifactId == Guid.Empty || request.VersionId == Guid.Empty)
            throw new DomainException(40001, "提取请求或笔记版本标识无效");
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "账号已改变，请重新核对来源和计费目标");
        if (!request.AcknowledgePossibleCharge || request.Consent?.Confirmed != true)
            throw new DomainException(40001, "请核对固定笔记来源、文本模型与目标地址，并明确确认可能产生费用");
        if (request.Consent.ModelId == Guid.Empty || request.Consent.ModelRevision == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Consent.Endpoint))
            throw new DomainException(40001, "文本模型同意信息不完整");
        if (!IsSha256(request.ExpectedContentSha256))
            throw new DomainException(40001, "预期来源 SHA-256 必须是 64 位十六进制");
    }

    private async Task ValidateTextProfileAsync(
        Guid owner, Pim.Core.Notes.NoteDerivedGenerationConsent consent, CancellationToken ct)
    {
        var runtime = await db.AiModelRuntime.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId, ct);
        var profile = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == consent.ModelId, ct);
        var purposeModelId = AiPurposeModelResolver.ResolveId(runtime, AiPurpose.NoteTodo);
        if (runtime is not { Enabled: true } || purposeModelId != consent.ModelId ||
            profile is null || !profile.Enabled ||
            !AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Text) ||
            string.IsNullOrWhiteSpace(profile.ApiKeySecret))
            throw new DomainException(40901, "当前提取待办默认模型不可用，请先在 AI 设置中启用并保存凭据");
        if (profile.Revision != consent.ModelRevision ||
            !string.Equals(profile.BaseUrl, consent.Endpoint, StringComparison.Ordinal))
            throw new DomainException(40901, "文本模型或目标地址已变化，请刷新后重新确认费用与来源");
    }

    private async Task ValidateTaskReferencesAsync(
        Guid owner, Guid? calendarId, Guid? taskBookId, CancellationToken ct)
    {
        if (calendarId is { } calendarValue &&
            !await db.Set<CalendarEntity>().AnyAsync(x => x.Id == calendarValue && x.UserId == owner, ct))
            throw new DomainException(40001, "目标日历不存在");
        if (taskBookId is { } taskBookValue &&
            !await db.Set<TaskBookEntity>().AnyAsync(x => x.Id == taskBookValue && x.UserId == owner, ct))
            throw new DomainException(40001, "目标任务本不存在");
    }

    private async Task ValidateReferencesAsync(
        Guid owner, string kind, Guid? calendarId, Guid? taskBookId, CancellationToken ct)
    {
        if (kind == NoteTaskSuggestionKinds.Task)
        {
            await ValidateTaskReferencesAsync(owner, calendarId, taskBookId, ct);
            return;
        }

        if (taskBookId is not null)
            throw new DomainException(40001, "日程建议不能指定任务本");
        if (calendarId is not { } targetCalendar || targetCalendar == Guid.Empty)
            return;

        if (!await db.Set<CalendarEntity>().AsNoTracking()
                .AnyAsync(x => x.Id == targetCalendar && x.UserId == owner &&
                    x.Kind == "calendar", ct))
            throw new DomainException(40001, "目标日历不存在或不是日程日历");
    }

    private async Task<Guid?> ResolveFingerprintCalendarIdAsync(
        NoteTaskSuggestionEntity entity, CancellationToken ct)
    {
        if (entity.Kind != NoteTaskSuggestionKinds.Event)
            return entity.CalendarId;
        if (entity.CalendarId is { } calendarId && calendarId != Guid.Empty)
        {
            if (!await db.Set<CalendarEntity>().AsNoTracking()
                    .AnyAsync(x => x.Id == calendarId && x.UserId == entity.UserId &&
                        x.Kind == "calendar", ct))
                throw new DomainException(40001, "目标日历不存在或不是日程日历");
            return calendarId;
        }
        return await calendar.GetOrCreateDefaultEventCalendarIdAsync(entity.UserId, ct);
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) ValidateEditableFields(
        UpdateNoteTaskSuggestionRequest request, string kind)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 255)
            throw new DomainException(40001, "建议标题必须为 1-255 字");
        if (request.Description is { Length: > NoteTaskSuggestionPrompt.MaxDescriptionCharacters })
            throw new DomainException(40001,
                $"建议描述不能超过 {NoteTaskSuggestionPrompt.MaxDescriptionCharacters} 字");
        if (request.Priority is not (1 or 5 or 9))
            throw new DomainException(40001, "建议优先级只能是 1（低）、5（中）或 9（高）");
        var timeZoneId = request.TimeZoneId?.Trim();
        if (timeZoneId is { Length: > 100 })
            throw new DomainException(40001, "日程时区不能超过 100 字");

        if (kind == NoteTaskSuggestionKinds.Task)
        {
            if (!string.IsNullOrWhiteSpace(timeZoneId))
                throw new DomainException(40001, "任务建议不能携带时区");
            if (request.Start.HasValue || request.End.HasValue ||
                request.StartRaw is not null || request.EndRaw is not null)
                throw new DomainException(40001, "任务建议不能携带 start/end；需要日程时间时请改用事件建议");
            if (request.AllDay || request.AllDayStartDate is not null ||
                request.AllDayEndDateExclusive is not null || request.IsReminderOn ||
                request.ReminderMinutesBeforeStart is not null)
                throw new DomainException(40001, "任务建议不能携带日程全天或提醒字段");
            return (null, null);
        }

        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            !NoteTaskSuggestionTimeZone.IsIana(timeZoneId))
            throw new DomainException(40001, "日程时区必须是有效的 IANA 时区");
        if (request.Due.HasValue)
            throw new DomainException(40001, "日程建议必须用 start/end 表示时间，不能使用 due");
        if (request.ReminderMinutesBeforeStart is < 0)
            throw new DomainException(40001, "提醒时间不能为负数");
        if (request.AllDay)
        {
            if (request.AllDayStartDate is not { } allDayStart ||
                request.AllDayEndDateExclusive is not { } allDayEnd ||
                allDayEnd <= allDayStart)
                throw new DomainException(40001, "全天日程必须提供有效的开始日期和排他结束日期");
        }
        else if (request.AllDayStartDate is not null || request.AllDayEndDateExclusive is not null)
        {
            throw new DomainException(40001, "非全天日程不能提供全天日期");
        }
        var hasStart = request.Start.HasValue || request.StartRaw is not null;
        var hasEnd = request.End.HasValue || request.EndRaw is not null;
        if (!request.AllDay && hasStart != hasEnd)
            throw new DomainException(40001, "日程建议 start 和 end 必须同时提供或同时为空");

        var start = ResolveEventTime(request.StartRaw, request.Start, timeZoneId, "开始时间");
        var end = ResolveEventTime(request.EndRaw, request.End, timeZoneId, "结束时间");
        if (request.AllDay && start is null && end is null)
        {
            start = new DateTimeOffset(request.AllDayStartDate!.Value.ToDateTime(TimeOnly.MinValue),
                TimeSpan.Zero);
            end = new DateTimeOffset(request.AllDayEndDateExclusive!.Value.ToDateTime(TimeOnly.MinValue),
                TimeSpan.Zero);
        }
        else if (request.AllDay && (start is null || end is null))
        {
            throw new DomainException(40001, "全天日程的 start 和 end 必须同时提供或同时省略");
        }
        if (start is { } startValue && end is { } endValue && endValue <= startValue)
            throw new DomainException(40001, "日程结束时间必须晚于开始时间");
        return (start, end);
    }

    private static DateTimeOffset? ResolveEventTime(
        string? raw, DateTimeOffset? fallback, string? timeZoneId, string label)
    {
        if (raw is null)
            return fallback?.ToUniversalTime();
        if (!NoteTaskSuggestionTimeZone.TryConvertToUtc(
                raw, timeZoneId, out var value, out var error))
            throw new DomainException(40001, $"{label}{error}");
        return value;
    }

    private static void ValidateEventRange(NoteTaskSuggestionEntity entity)
    {
        if (entity.StartAt is not { } start || entity.EndAt is not { } end)
            throw new DomainException(40001, "日程建议缺少开始或结束时间，请先补全后再确认");
        if (end <= start)
            throw new DomainException(40001, "日程结束时间必须晚于开始时间");
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) ValidateMcpEventFields(
        McpEventFields fields)
    {
        if (fields.ReminderMinutesBeforeStart is < 0)
            throw new DomainException(40001, "提醒时间不能为负数");
        if (!fields.AllDay)
        {
            if (fields.AllDayStartDate is not null || fields.AllDayEndDateExclusive is not null)
                throw new DomainException(40001, "非全天日程不能提供全天日期");
            return (null, null);
        }
        if (fields.AllDayStartDate is not { } start ||
            fields.AllDayEndDateExclusive is not { } end || end <= start)
            throw new DomainException(40001, "全天日程必须提供有效的开始日期和排他结束日期");
        return (new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
    }

    private static void ValidateEventTimeZone(NoteTaskSuggestionEntity entity)
    {
        if (string.IsNullOrWhiteSpace(entity.TimeZoneId))
            return;
        if (entity.TimeZoneId.Trim().Length > 100 ||
            !NoteTaskSuggestionTimeZone.IsIana(entity.TimeZoneId))
            throw new DomainException(40001, "日程时区必须是有效的 IANA 时区，请先编辑修正");
    }

    private static void ValidateEventFields(NoteTaskSuggestionEntity entity)
    {
        if (entity.ReminderMinutesBeforeStart is < 0)
            throw new DomainException(40001, "提醒时间不能为负数，请先编辑修正");
        if (entity.AllDay)
        {
            if (entity.AllDayStartDate is not { } start ||
                entity.AllDayEndDateExclusive is not { } end || end <= start)
                throw new DomainException(40001, "全天日程缺少有效的开始日期或排他结束日期，请先编辑修正");
        }
        else if (entity.AllDayStartDate is not null || entity.AllDayEndDateExclusive is not null)
        {
            throw new DomainException(40001, "非全天日程不能保存全天日期，请先编辑修正");
        }
    }

    private static void ValidateTaskFields(NoteTaskSuggestionEntity entity)
    {
        if (!string.IsNullOrWhiteSpace(entity.TimeZoneId))
            throw new DomainException(40001, "任务建议不能携带时区，请先编辑修正");
    }

    private async Task<NoteTaskSuggestionDto> ReplayConfirmedAsync(
        Guid owner, NoteTaskSuggestionEntity entity, Guid requestId, CancellationToken ct)
    {
        if (entity.ConfirmRequestId != requestId)
            throw new DomainException(40901, "任务建议已经确认；原对象标识不可替换");

        var isEvent = entity.Kind == NoteTaskSuggestionKinds.Event;
        var label = isEvent ? "日程" : "任务";
        var targetId = isEvent ? entity.EventId : entity.TaskId;
        var state = await OriginalObjectStateAsync(owner, entity, ct);
        if (state == OriginalObjectState.Active)
            return Map(entity);
        if (state == OriginalObjectState.Deleted)
            throw new DomainException(40901,
                $"原{label} {targetId:D} 已删除；普通回放不会重新创建。" +
                "如需重新添加，请对新的待确认建议执行确认。");
        throw new DomainException(40901,
            $"原{label}不存在或不可读；原确认请求保留，不会补建第二个对象");
    }

    private async Task<OriginalObjectState> OriginalObjectStateAsync(
        Guid owner, NoteTaskSuggestionEntity entity, CancellationToken ct)
    {
        if (entity.Kind == NoteTaskSuggestionKinds.Event)
        {
            if (entity.EventId is not { } eventId)
                return OriginalObjectState.Missing;
            var stored = await db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Id == eventId && x.Calendar.UserId == owner)
                .Select(x => new { x.DeletedAt })
                .SingleOrDefaultAsync(ct);
            return stored is null
                ? OriginalObjectState.Missing
                : stored.DeletedAt is null
                    ? OriginalObjectState.Active
                    : OriginalObjectState.Deleted;
        }

        if (entity.TaskId is not { } taskId)
            return OriginalObjectState.Missing;
        var task = await db.Set<TaskEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == taskId && x.UserId == owner)
            .Select(x => new { x.DeletedAt })
            .SingleOrDefaultAsync(ct);
        return task is null
            ? OriginalObjectState.Missing
            : task.DeletedAt is null
                ? OriginalObjectState.Active
                : OriginalObjectState.Deleted;
    }

    private async Task<List<NoteTaskSuggestionEntity>> ListConfirmedSameItemAsync(
        Guid owner,
        NoteTaskSuggestionEntity entity,
        string fingerprint,
        Guid? eventCalendarId,
        CancellationToken ct)
    {
        var confirmed = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == entity.NoteId &&
                x.Id != entity.Id && x.Status == NoteTaskSuggestionStatuses.Confirmed &&
                x.Kind == entity.Kind)
            .OrderBy(x => x.ConfirmedAt)
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);
        return confirmed
            .Where(x => string.Equals(
                ItemFingerprint(x, FingerprintCalendarId(x, eventCalendarId)),
                fingerprint,
                StringComparison.Ordinal))
            .ToList();
    }

    private async Task<ConfirmedDuplicate?> FindActiveConfirmedDuplicateAsync(
        Guid owner,
        IReadOnlyList<NoteTaskSuggestionEntity> sameItem,
        CancellationToken ct)
    {
        if (sameItem.Count == 0)
            return null;

        var taskIds = sameItem
            .Where(x => x.Kind == NoteTaskSuggestionKinds.Task && x.TaskId.HasValue)
            .Select(x => x.TaskId!.Value)
            .Distinct()
            .ToArray();
        var eventIds = sameItem
            .Where(x => x.Kind == NoteTaskSuggestionKinds.Event && x.EventId.HasValue)
            .Select(x => x.EventId!.Value)
            .Distinct()
            .ToArray();
        List<Guid> activeTaskIds = taskIds.Length == 0
            ? []
            : await db.Set<TaskEntity>().AsNoTracking()
                .Where(x => x.UserId == owner && taskIds.Contains(x.Id))
                .Select(x => x.Id)
                .ToListAsync(ct);
        List<Guid> activeEventIds = eventIds.Length == 0
            ? []
            : await db.Set<EventEntity>().AsNoTracking()
                .Where(x => eventIds.Contains(x.Id) && x.Calendar.UserId == owner)
                .Select(x => x.Id)
                .ToListAsync(ct);
        var activeTasks = activeTaskIds.ToHashSet();
        var activeEvents = activeEventIds.ToHashSet();

        foreach (var original in sameItem)
        {
            var targetId = original.Kind == NoteTaskSuggestionKinds.Event
                ? original.EventId
                : original.TaskId;
            if (targetId is not { } id)
                continue;
            var active = original.Kind == NoteTaskSuggestionKinds.Event
                ? activeEvents.Contains(id)
                : activeTasks.Contains(id);
            if (active)
                return new ConfirmedDuplicate(original.Kind, original.Id, id);
        }
        return null;
    }

    private static DomainException DuplicateSuggestion(ConfirmedDuplicate original)
    {
        var label = original.Kind == NoteTaskSuggestionKinds.Event ? "日程" : "任务";
        return new(40901,
            $"同一笔记中已确认相同的事项；本次未重复创建。原{label} {original.TargetId:D}" +
            $"（建议 {original.SuggestionId:D}）仍有效。");
    }

    private static string ConfirmationFingerprint(string itemFingerprint, int existingItemCount) =>
        existingItemCount == 0
            ? itemFingerprint
            : Hash("replacement-v1|" + itemFingerprint + "|" +
                existingItemCount.ToString(CultureInfo.InvariantCulture));

    internal static Guid? FingerprintCalendarId(
        NoteTaskSuggestionEntity entity, Guid? eventCalendarId) =>
        entity.Kind == NoteTaskSuggestionKinds.Event
            ? entity.CalendarId is { } calendarId && calendarId != Guid.Empty
                ? calendarId
                : eventCalendarId
            : entity.CalendarId;

    private enum OriginalObjectState
    {
        Active,
        Deleted,
        Missing
    }

    private sealed record ConfirmedDuplicate(string Kind, Guid SuggestionId, Guid TargetId);

    private sealed record McpEventFields(bool AllDay, DateOnly? AllDayStartDate,
        DateOnly? AllDayEndDateExclusive, bool IsReminderOn, int? ReminderMinutesBeforeStart);

    internal static string ItemFingerprint(
        NoteTaskSuggestionEntity entity, Guid? resolvedCalendarId = null)
    {
        var calendarId = entity.Kind == NoteTaskSuggestionKinds.Event
            ? resolvedCalendarId ?? entity.CalendarId
            : entity.CalendarId;
        var payload = entity.Kind == NoteTaskSuggestionKinds.Event
            ? string.Join('|',
                "event-v2",
                FingerprintPart(entity.UserId.ToString("D")),
                FingerprintPart(entity.NoteId.ToString("D")),
                FingerprintPart(entity.Kind),
                FingerprintPart(entity.Title.Trim()),
                UnixSeconds(entity.StartAt),
                UnixSeconds(entity.EndAt),
                FingerprintPart(calendarId?.ToString("D")),
                entity.AllDay ? "all-day" : "timed",
                FingerprintPart(entity.AllDayStartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                FingerprintPart(entity.AllDayEndDateExclusive?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                FingerprintPart(entity.TimeZoneId?.Trim()),
                entity.IsReminderOn ? "reminder-on" : "reminder-off",
                entity.ReminderMinutesBeforeStart?.ToString(CultureInfo.InvariantCulture) ?? "-")
            : string.Join('|',
                "v3",
                FingerprintPart(entity.UserId.ToString("D")),
                FingerprintPart(entity.NoteId.ToString("D")),
                FingerprintPart(entity.Kind),
                FingerprintPart(entity.Title.Trim()),
                FingerprintPart(entity.Description?.Trim()),
                entity.Priority.ToString(CultureInfo.InvariantCulture),
                UnixSeconds(entity.Due),
                UnixSeconds(entity.StartAt),
                UnixSeconds(entity.EndAt),
                FingerprintPart(entity.TimeZoneId?.Trim()),
                FingerprintPart(entity.TaskBookId?.ToString("D")),
                FingerprintPart(calendarId?.ToString("D")));
        return Hash(payload);
    }

    private static string UnixSeconds(DateTimeOffset? value) =>
        value?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "-";

    private static string FingerprintPart(string? value) =>
        value is null
            ? "-"
            : Convert.ToHexString(Encoding.UTF8.GetBytes(value)).ToLowerInvariant();

    private static void RequireDraft(NoteTaskSuggestionEntity entity)
    {
        if (entity.Status != NoteTaskSuggestionStatuses.Draft)
            throw new DomainException(40901, "只有待处理建议可以执行此操作");
    }

    private static string Fingerprint(StartNoteTaskSuggestionExtractionRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            request.RequestId,
            request.ExpectedUserId,
            request.NoteId,
            request.ArtifactId,
            request.VersionId,
            expectedContentSha256 = NormalizeHash(request.ExpectedContentSha256),
            request.Consent,
            request.AcknowledgePossibleCharge,
            promptVersion = NoteTaskSuggestionPrompt.Version
        }, Json));

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static string NormalizeHash(string value) => value.Trim().ToLowerInvariant();

    private static bool HashEquals(string actual, string expected) =>
        string.Equals(NormalizeHash(actual), NormalizeHash(expected), StringComparison.Ordinal);

    private static bool IsSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var character in value)
            if (!Uri.IsHexDigit(character)) return false;
        return true;
    }

    internal static long NoteKey(Guid noteId) =>
        BitConverter.ToInt64(noteId.ToByteArray(), 0) ^ 0x4E4F544553554747L;
}
