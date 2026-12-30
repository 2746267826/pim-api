using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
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
            return ReplayExtraction(existing, Fingerprint(request, existing.PromptVersion));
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
                if (before is not null)
                    return (ReplayEntity(before, Fingerprint(request, before.PromptVersion)), false);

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
            extraction = ReplayEntity(existing, Fingerprint(request, existing.PromptVersion));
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

        return MapTextExtraction(extraction);
    }

    public async Task<NoteTaskSuggestionDerivedImportDto> ImportDerivedRecommendationsAsync(
        ImportNoteDerivedRecommendationsRequest request, CancellationToken ct)
    {
        var owner = Owner;
        ValidateRecommendationImportRequest(request, owner);
        var fingerprint = RecommendationImportFingerprint(request);
        var existing = await FindExtractionByRequestAsync(owner, request.RequestId, ct);
        await materials.EnsureNoteActiveAsync(owner, request.NoteId, ct);
        if (existing is not null)
            return ReplayDerivedImport(existing, fingerprint);
        if (jobs is null)
            throw new DomainException(50301,
                "任务建议后台处理未配置；本次未创建导入记录，请稍后重试");

        var source = await sourceReader.ReadAsync(request.ArtifactId, request.VersionId, ct);
        ValidateRecommendationImportSource(source, request);
        if (source.Recommendations is null)
            throw new DomainException(40901,
                "当前固定派生版本未保存结构化 recommendations，不能重新调用独立提取模型代替");

        var now = timeProvider.GetUtcNow();
        NoteTaskSuggestionExtractionEntity extraction;
        var created = false;
        try
        {
            var outcome = await AdvisoryLock.RunAsync(db, NoteKey(source.NoteId), async () =>
            {
                await using var lifecycle = await materials.LockActiveNoteAsync(owner, source.NoteId, ct);
                var before = await FindExtractionByRequestAsync(owner, request.RequestId, ct);
                if (before is not null)
                    return (ReplayEntity(before, fingerprint), false);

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
                    SourceKind = NoteTaskSuggestionSourceKinds.DerivedRecommendations,
                    PromptVersion = "derived-recommendations-v1",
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
                logger.LogWarning(error,
                    "Derived recommendation import {ExtractionId} stayed queued because Hangfire enqueue failed",
                    extraction.Id);
            }
        }

        return MapDerivedImport(extraction);
    }

    public async Task<NoteTaskSuggestionExtractionDto> GetExtractionAsync(Guid id, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct)
            ?? throw new DomainException(40401, "任务建议提取记录不存在");
        if (entity.SourceKind != NoteTaskSuggestionSourceKinds.TextModel)
            throw new DomainException(40401, "任务建议提取记录不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "任务建议提取记录不存在");
        return MapTextExtraction(entity);
    }

    public async Task<NoteTaskSuggestionDerivedImportDto> GetDerivedRecommendationImportAsync(
        Guid id, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner &&
                x.SourceKind == NoteTaskSuggestionSourceKinds.DerivedRecommendations, ct)
            ?? throw new DomainException(40401, "结构化推荐导入记录不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "结构化推荐导入记录不存在");
        return MapDerivedImport(entity);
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

        var items = await query.Include(x => x.Extraction)
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Ordinal)
            .Take(200)
            .ToListAsync(ct);
        return new(items.Count, await MapDetailedAsync(owner, items, ct));
    }

    public async Task<NoteTaskSuggestionDto> GetAsync(Guid id, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionEntity>().Include(x => x.Extraction).AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == owner, ct)
            ?? throw new DomainException(40401, "任务建议不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "任务建议不存在");
        return (await MapDetailedAsync(owner, [entity], ct))[0];
    }

    public async Task<NoteTaskSuggestionLinkCandidateListDto> SearchLinkCandidatesAsync(
        Guid suggestionId, string query, CancellationToken ct)
    {
        var owner = Owner;
        var entity = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == suggestionId && x.UserId == owner, ct)
            ?? throw new DomainException(40401, "任务建议不存在");
        if (!await IsVisibleAsync(owner, entity.NoteId, ct))
            throw new DomainException(40401, "任务建议不存在");
        RequireDraft(entity);

        var term = query?.Trim() ?? string.Empty;
        if (term.Length is < 2 or > 100)
            throw new DomainException(40001, "搜索词必须在 2-100 字之间");
        var normalizedTerm = term.ToLowerInvariant();
        if (entity.Kind == NoteTaskSuggestionKinds.Task)
        {
            var tasks = await db.Set<TaskEntity>().AsNoTracking()
                .Where(x => x.UserId == owner && x.DeletedAt == null &&
                    (x.Title.ToLower().Contains(normalizedTerm) ||
                     (x.Description != null && x.Description.ToLower().Contains(normalizedTerm))))
                .OrderBy(x => x.Title)
                .ThenBy(x => x.Id)
                .Take(20)
                .ToListAsync(ct);
            return new(tasks.Select(task => new NoteTaskSuggestionLinkCandidateDto(
                task.Id,
                NoteTaskSuggestionKindDto.Task,
                LinkedTask(task))).ToArray());
        }

        var events = await db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
            .Include(x => x.Calendar)
            .Where(x => x.Calendar.UserId == owner && x.DeletedAt == null &&
                (x.Title.ToLower().Contains(normalizedTerm) ||
                 (x.Description != null && x.Description.ToLower().Contains(normalizedTerm))))
            .OrderBy(x => x.Title)
            .ThenBy(x => x.Id)
            .Take(20)
            .ToListAsync(ct);
        return new(events.Select(evt => new NoteTaskSuggestionLinkCandidateDto(
            evt.Id,
            NoteTaskSuggestionKindDto.Event,
            LinkedEvent(evt))).ToArray());
    }

    private async Task<IReadOnlyList<NoteTaskSuggestionDto>> MapDetailedAsync(
        Guid owner, IReadOnlyList<NoteTaskSuggestionEntity> items, CancellationToken ct)
    {
        if (items.Count == 0) return [];
        var draftItems = items.Where(x => x.Status == NoteTaskSuggestionStatuses.Draft).ToArray();
        var stableKeys = draftItems.Where(x => x.StableItemKey is not null)
            .Select(x => x.StableItemKey!).Distinct().ToArray();
        var sourceReferences = draftItems.Where(x => x.SourceReference is not null)
            .Select(x => x.SourceReference!).Distinct().ToArray();
        var normalizedTitles = draftItems.Select(x => x.Title.Trim().ToLowerInvariant())
            .Distinct().ToArray();
        var noteIds = draftItems.Select(x => x.NoteId).Distinct().ToArray();
        List<NoteTaskSuggestionEntity> potentialDuplicateRows =
            stableKeys.Length + sourceReferences.Length + normalizedTitles.Length == 0
            ? []
            : await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
                .Where(x => x.UserId == owner && noteIds.Contains(x.NoteId) &&
                    x.Status == NoteTaskSuggestionStatuses.Confirmed &&
                    (x.StableItemKey != null && stableKeys.Contains(x.StableItemKey) ||
                     x.SourceReference != null && sourceReferences.Contains(x.SourceReference) ||
                     normalizedTitles.Contains(x.Title.ToLower())))
                .OrderByDescending(x => x.ConfirmedAt ?? x.CreatedAt)
                .ThenByDescending(x => x.CreatedAt)
                .ToListAsync(ct);
        var relevantRows = items.Concat(potentialDuplicateRows)
            .DistinctBy(x => x.Id)
            .ToArray();
        var historyStableKeys = relevantRows.Where(x => x.StableItemKey is not null)
            .Select(x => x.StableItemKey!).Distinct().ToArray();
        var historyNoteIds = relevantRows.Select(x => x.NoteId).Distinct().ToArray();
        var stableSuggestionRows = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && historyNoteIds.Contains(x.NoteId) &&
                x.StableItemKey != null &&
                historyStableKeys.Contains(x.StableItemKey))
            .Select(x => new { x.Id, x.NoteId, x.StableItemKey })
            .ToListAsync(ct);
        var stableSuggestionIdsByKey = stableSuggestionRows
            .GroupBy(x => (x.NoteId, StableItemKey: x.StableItemKey!))
            .ToDictionary(x => x.Key, x => x.Select(row => row.Id).ToArray());
        var historySuggestionIds = items.Select(x => x.Id)
            .Concat(potentialDuplicateRows.Select(x => x.Id))
            .Concat(stableSuggestionRows.Select(x => x.Id))
            .Distinct()
            .ToArray();
        var links = await db.Set<NoteTaskSuggestionLinkEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && historySuggestionIds.Contains(x.SuggestionId))
            .OrderBy(x => x.LinkedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);
        var linksBySuggestion = links.GroupBy(x => x.SuggestionId)
            .ToDictionary(x => x.Key, x => x.ToArray());
        var currentLinksBySuggestion = links.Where(x => x.IsCurrent)
            .GroupBy(x => x.SuggestionId)
            .ToDictionary(x => x.Key, x => x.OrderByDescending(link => link.LinkedAt)
                .ThenByDescending(link => link.Id).First());
        var currentLinksByStableItem = stableSuggestionRows
            .Where(row => currentLinksBySuggestion.ContainsKey(row.Id))
            .GroupBy(row => (row.NoteId, StableItemKey: row.StableItemKey!))
            .ToDictionary(group => group.Key, group => group
                .Select(row => currentLinksBySuggestion[row.Id])
                .OrderByDescending(link => link.LinkedAt)
                .ThenByDescending(link => link.Id)
                .First());

        NoteTaskSuggestionLinkEntity? CurrentLinkFor(NoteTaskSuggestionEntity suggestion)
        {
            if (suggestion.StableItemKey is { } stableItemKey &&
                currentLinksByStableItem.TryGetValue((suggestion.NoteId, stableItemKey), out var stableLink))
                return stableLink;
            return currentLinksBySuggestion.GetValueOrDefault(suggestion.Id);
        }

        var currentTargets = currentLinksBySuggestion.Values
            .DistinctBy(x => x.Id)
            .ToArray();
        var taskIds = items.Where(x => x.TaskId.HasValue).Select(x => x.TaskId!.Value)
            .Concat(potentialDuplicateRows.Where(x => x.Kind == NoteTaskSuggestionKinds.Task &&
                x.TaskId.HasValue).Select(x => x.TaskId!.Value))
            .Concat(currentTargets.Where(x => x.Kind == NoteTaskSuggestionKinds.Task)
                .Select(x => x.TargetId))
            .Distinct().ToArray();
        var eventIds = items.Where(x => x.EventId.HasValue).Select(x => x.EventId!.Value)
            .Concat(potentialDuplicateRows.Where(x => x.Kind == NoteTaskSuggestionKinds.Event &&
                x.EventId.HasValue).Select(x => x.EventId!.Value))
            .Concat(currentTargets.Where(x => x.Kind == NoteTaskSuggestionKinds.Event)
                .Select(x => x.TargetId))
            .Distinct().ToArray();

        var tasks = await db.Set<TaskEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.UserId == owner && taskIds.Contains(x.Id))
            .ToListAsync(ct);
        var events = await db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => eventIds.Contains(x.Id) && x.Calendar.UserId == owner)
            .ToListAsync(ct);
        var tasksById = tasks.ToDictionary(x => x.Id);
        var eventsById = events.ToDictionary(x => x.Id);

        return items.Select(item =>
        {
            var itemCurrentLink = CurrentLinkFor(item);
            var linkedObject = LinkedObjectFor(item, itemCurrentLink, tasksById, eventsById);

            var historySuggestionIdsForItem = item.StableItemKey is { } stableKey &&
                stableSuggestionIdsByKey.TryGetValue((item.NoteId, stableKey), out var relatedIds)
                ? relatedIds
                : new[] { item.Id };
            var historyLinks = historySuggestionIdsForItem
                .Where(linksBySuggestion.ContainsKey)
                .SelectMany(id => linksBySuggestion[id])
                .OrderBy(link => link.LinkedAt)
                .ThenBy(link => link.TargetId)
                .ToArray();
            var currentHistoryLink = historyLinks.Where(link => link.IsCurrent)
                .OrderByDescending(link => link.LinkedAt)
                .ThenByDescending(link => link.Id)
                .FirstOrDefault();
            var history = historyLinks.Select(link => new NoteTaskSuggestionLinkDto(
                link.TargetId,
                Enum.Parse<NoteTaskSuggestionKindDto>(link.Kind),
                link.Resolution,
                currentHistoryLink?.Id == link.Id,
                link.LinkedAt,
                link.ReplacedAt))
                .ToArray();
            var possibleDuplicates = PossibleDuplicatesFor(
                item, potentialDuplicateRows, CurrentLinkFor, tasksById, eventsById);
            return Map(item, linkedObject, history, possibleDuplicates, currentHistoryLink);
        }).ToArray();
    }

    private static NoteTaskSuggestionLinkedObjectDto? LinkedObjectFor(
        NoteTaskSuggestionEntity suggestion,
        NoteTaskSuggestionLinkEntity? currentLink,
        IReadOnlyDictionary<Guid, TaskEntity> tasksById,
        IReadOnlyDictionary<Guid, EventEntity> eventsById)
    {
        var kind = currentLink?.Kind ?? suggestion.Kind;
        var targetId = currentLink?.TargetId ?? CurrentTargetId(suggestion);
        if (targetId is not { } id)
            return null;
        if (kind == NoteTaskSuggestionKinds.Task)
        {
            if (!tasksById.TryGetValue(id, out var task))
                return MissingLinkedObject();
            return LinkedTask(task);
        }

        if (!eventsById.TryGetValue(id, out var evt))
            return MissingLinkedObject();
        return LinkedEvent(evt);
    }

    private static NoteTaskSuggestionLinkedObjectDto LinkedTask(TaskEntity task)
    {
        var state = task.DeletedAt is not null
            ? NoteTaskSuggestionObjectStateDto.Deleted
            : task.Status == TaskStatuses.Completed
                ? NoteTaskSuggestionObjectStateDto.Completed
                : task.Status == TaskStatuses.Cancelled
                    ? NoteTaskSuggestionObjectStateDto.Cancelled
                    : NoteTaskSuggestionObjectStateDto.Active;
        return new(state, task.Title, task.Description, task.Priority, task.Due,
            task.DtStart, task.PlannedEnd, task.TaskBookId, task.CalendarId, task.CompletedAt);
    }

    private static NoteTaskSuggestionLinkedObjectDto LinkedEvent(EventEntity evt)
    {
        var state = evt.DeletedAt is not null
            ? NoteTaskSuggestionObjectStateDto.Deleted
            : string.Equals(evt.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)
                ? NoteTaskSuggestionObjectStateDto.Cancelled
                : NoteTaskSuggestionObjectStateDto.Active;
        return new(state, evt.Title, evt.Description, null, null, evt.DtStart, evt.DtEnd,
            null, evt.CalendarId, null, evt.TimeZoneId, evt.IsAllDay, evt.Location);
    }

    private static NoteTaskSuggestionLinkedObjectDto MissingLinkedObject() =>
        new(NoteTaskSuggestionObjectStateDto.Missing, null, null, null, null, null, null,
            null, null, null);

    private static IReadOnlyList<NoteTaskSuggestionDuplicateCandidateDto> PossibleDuplicatesFor(
        NoteTaskSuggestionEntity suggestion,
        IReadOnlyList<NoteTaskSuggestionEntity> candidates,
        Func<NoteTaskSuggestionEntity, NoteTaskSuggestionLinkEntity?> currentLinkFor,
        IReadOnlyDictionary<Guid, TaskEntity> tasksById,
        IReadOnlyDictionary<Guid, EventEntity> eventsById)
    {
        if (suggestion.Status != NoteTaskSuggestionStatuses.Draft)
            return [];

        var seenTargets = new HashSet<(string Kind, Guid TargetId)>();
        var result = new List<NoteTaskSuggestionDuplicateCandidateDto>();
        foreach (var candidate in candidates)
        {
            if (candidate.Id == suggestion.Id || candidate.NoteId != suggestion.NoteId ||
                candidate.Kind != suggestion.Kind)
                continue;
            var sameStableSource = suggestion.StableItemKey is { } stableKey &&
                candidate.StableItemKey == stableKey;
            var sameUnverifiedSource = (suggestion.StableItemKey is null ||
                candidate.StableItemKey is null) &&
                suggestion.SourceReference is { Length: > 0 } sourceReference &&
                candidate.SourceReference == sourceReference;
            var sameTitle = string.Equals(candidate.Title.Trim(), suggestion.Title.Trim(),
                StringComparison.OrdinalIgnoreCase);
            if (!sameStableSource && !sameUnverifiedSource && !sameTitle)
                continue;
            var currentLink = currentLinkFor(candidate);
            var targetId = currentLink?.TargetId ?? CurrentTargetId(candidate);
            if (targetId is not { } id || !seenTargets.Add((candidate.Kind, id)))
                continue;
            var linkedObject = LinkedObjectFor(candidate, currentLink, tasksById, eventsById);
            if (linkedObject is null)
                continue;
            result.Add(new(candidate.Id, id,
                Enum.Parse<NoteTaskSuggestionKindDto>(candidate.Kind),
                candidate.Resolution ?? "Created", candidate.ConfirmedAt, linkedObject));
        }
        return result;
    }

    public async Task<NoteTaskSuggestionDto> UpdateAsync(
        Guid id, UpdateNoteTaskSuggestionRequest request, CancellationToken ct)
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
                entity.Due = request.Due?.ToUniversalTime();
                entity.StartAt = null;
                entity.EndAt = null;
                entity.TimeZoneId = null;
            }
            else
            {
                entity.Due = null;
                entity.StartAt = eventTimes.Start;
                entity.EndAt = eventTimes.End;
                entity.TimeZoneId = string.IsNullOrWhiteSpace(request.TimeZoneId)
                    ? null : request.TimeZoneId.Trim();
            }
            entity.TaskBookId = request.TaskBookId;
            entity.CalendarId = request.CalendarId;
            entity.Revision = Guid.NewGuid();
            entity.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return (await MapDetailedAsync(owner, [entity], ct))[0];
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
                return (await MapDetailedAsync(owner, [entity], ct))[0];
            RequireDraft(entity);
            if (entity.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务建议已被修改，请刷新后重试");

            var now = timeProvider.GetUtcNow();
            var rows = entity.StableItemKey is { } stableKey
                ? await db.Set<NoteTaskSuggestionEntity>().Where(x => x.UserId == owner &&
                    x.NoteId == noteId && x.StableItemKey == stableKey &&
                    x.Status == NoteTaskSuggestionStatuses.Draft).ToListAsync(ct)
                : [entity];
            foreach (var row in rows)
            {
                row.Status = NoteTaskSuggestionStatuses.Dismissed;
                row.DismissedAt = now;
                row.UpdatedAt = now;
                row.Revision = Guid.NewGuid();
            }
            await db.SaveChangesAsync(ct);
            return (await MapDetailedAsync(owner, [entity], ct))[0];
        }, ct);
    }

    public async Task<NoteTaskSuggestionDto> RestoreAsync(
        Guid id, DismissNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        var owner = Owner;
        var noteId = await RequireNoteIdAsync(owner, id, ct);
        return await AdvisoryLock.RunAsync(db, NoteKey(noteId), async () =>
        {
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, noteId, ct);
            var entity = await RequireSuggestionAsync(owner, id, ct);
            if (entity.Status == NoteTaskSuggestionStatuses.Draft)
                return (await MapDetailedAsync(owner, [entity], ct))[0];
            if (entity.Status != NoteTaskSuggestionStatuses.Dismissed ||
                entity.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "忽略建议已变化，请刷新后重新核对");

            var rows = entity.StableItemKey is { } stableKey
                ? await db.Set<NoteTaskSuggestionEntity>().Where(x => x.UserId == owner &&
                    x.NoteId == noteId && x.StableItemKey == stableKey &&
                    x.Status == NoteTaskSuggestionStatuses.Dismissed).ToListAsync(ct)
                : [entity];
            foreach (var row in rows)
            {
                row.Status = NoteTaskSuggestionStatuses.Draft;
                row.DismissedAt = null;
                row.UpdatedAt = timeProvider.GetUtcNow();
                row.Revision = Guid.NewGuid();
            }
            await db.SaveChangesAsync(ct);
            return (await MapDetailedAsync(owner, [entity], ct))[0];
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

    public async Task<NoteTaskSuggestionDto> LinkExistingAsync(
        Guid id, LinkExistingNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.TargetId == Guid.Empty)
            throw new DomainException(40001, "关联请求标识和目标对象标识不能为空");
        var owner = Owner;
        var noteId = await RequireNoteIdAsync(owner, id, ct);
        return await AdvisoryLock.RunAsync(db, NoteKey(noteId), async () =>
        {
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, noteId, ct);
            var entity = await RequireSuggestionAsync(owner, id, ct);
            if (entity.Status == NoteTaskSuggestionStatuses.Confirmed)
            {
                if (entity.ConfirmRequestId == request.RequestId &&
                    CurrentTargetId(entity) == request.TargetId && entity.Resolution == "Linked")
                    return await ReplayConfirmedAsync(owner, entity, request.RequestId, ct);
                throw new DomainException(40901, "建议已关联或创建对象；请刷新核对当前关联");
            }
            RequireDraft(entity);
            if (entity.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务建议已被修改，请刷新后重试");
            if (await db.Set<NoteTaskSuggestionEntity>().AnyAsync(x =>
                    x.UserId == owner && x.ConfirmRequestId == request.RequestId && x.Id != id, ct))
                throw new DomainException(40901, "关联请求标识已绑定另一条建议，原结果保留");

            Guid targetId;
            if (entity.Kind == NoteTaskSuggestionKinds.Task)
            {
                var task = await db.Set<TaskEntity>().IgnoreQueryFilters()
                    .SingleOrDefaultAsync(x => x.Id == request.TargetId && x.UserId == owner, ct)
                    ?? throw new DomainException(40401, "目标任务不存在或当前账号无权访问");
                if (task.DeletedAt is not null)
                    throw new DomainException(40901, "目标任务已删除，不能建立新的建议关联");
                entity.TaskId = task.Id;
                entity.CalendarId = task.CalendarId;
                entity.TaskBookId = task.TaskBookId;
                targetId = task.Id;
            }
            else
            {
                var evt = await db.Set<EventEntity>().IgnoreQueryFilters()
                    .Include(x => x.Calendar)
                    .SingleOrDefaultAsync(x => x.Id == request.TargetId &&
                        x.Calendar.UserId == owner, ct)
                    ?? throw new DomainException(40401, "目标日程不存在或当前账号无权访问");
                if (evt.DeletedAt is not null)
                    throw new DomainException(40901, "目标日程已删除，不能建立新的建议关联");
                entity.EventId = evt.Id;
                entity.CalendarId = evt.CalendarId;
                targetId = evt.Id;
            }

            var now = timeProvider.GetUtcNow();
            entity.Status = NoteTaskSuggestionStatuses.Confirmed;
            entity.ConfirmRequestId = request.RequestId;
            entity.Resolution = "Linked";
            entity.ConfirmedAt = now;
            entity.UpdatedAt = now;
            entity.Revision = Guid.NewGuid();
            await ReplaceCurrentLinkAsync(owner, entity, targetId, "Linked", now, ct);
            await db.SaveChangesAsync(ct);
            return (await MapDetailedAsync(owner, [entity], ct))[0];
        }, ct);
    }

    public async Task<NoteTaskSuggestionDto> CreateReplacementAsync(
        Guid id, RecreateNoteTaskSuggestionRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.ExpectedPreviousTargetId == Guid.Empty)
            throw new DomainException(40001, "重新添加请求标识和原对象标识不能为空");
        var owner = Owner;
        var noteId = await RequireNoteIdAsync(owner, id, ct);
        return await AdvisoryLock.RunAsync(db, NoteKey(noteId), async () =>
        {
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, noteId, ct);
            var entity = await RequireSuggestionAsync(owner, id, ct);
            if (entity.ConfirmRequestId == request.RequestId)
            {
                if (entity.RecreationSourceTargetId != request.ExpectedPreviousTargetId)
                    throw new DomainException(40901, "重新添加请求标识已绑定另一原对象，原结果保留");
                return await ReplayConfirmedAsync(owner, entity, request.RequestId, ct);
            }
            if (entity.Status is not (NoteTaskSuggestionStatuses.Draft or
                NoteTaskSuggestionStatuses.Confirmed))
                throw new DomainException(40901, "只有待确认或已关联对象的建议可以重新添加");
            if (entity.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "建议关联已变化，请刷新后重新核对");
            if (await db.Set<NoteTaskSuggestionEntity>().AnyAsync(x =>
                    x.UserId == owner && x.ConfirmRequestId == request.RequestId && x.Id != id, ct))
                throw new DomainException(40901, "重新添加请求标识已绑定另一条建议");

            if (!await IsDeletedCurrentRecreationTargetAsync(
                    owner, entity, request.ExpectedPreviousTargetId, ct))
                throw new DomainException(40901,
                    "指定原对象不是当前账号中可核实的已删除关联对象；普通查看不会创建副本");
            if (entity.Kind == NoteTaskSuggestionKinds.Event)
            {
                ValidateEventRange(entity);
                ValidateEventTimeZone(entity);
            }
            else
            {
                ValidateTaskFields(entity);
            }
            var now = timeProvider.GetUtcNow();
            var eventCalendarId = await ResolveFingerprintCalendarIdAsync(entity, ct);
            var fingerprint = ItemFingerprint(entity, eventCalendarId);
            var sameItem = await ListConfirmedSameItemAsync(
                owner, entity, fingerprint, eventCalendarId, ct);
            var targetId = await CreateTargetAsync(owner, entity, eventCalendarId, ct);
            entity.Status = NoteTaskSuggestionStatuses.Confirmed;
            entity.ConfirmRequestId = request.RequestId;
            entity.RecreationSourceTargetId = request.ExpectedPreviousTargetId;
            entity.Resolution = "Created";
            entity.ItemFingerprint = ConfirmationFingerprint(fingerprint, sameItem.Count);
            entity.ConfirmedAt = now;
            entity.UpdatedAt = now;
            entity.Revision = Guid.NewGuid();
            await ReplaceCurrentLinkAsync(
                owner, entity, targetId, "Created", now, ct, request.ExpectedPreviousTargetId);
            await db.SaveChangesAsync(ct);
            return (await MapDetailedAsync(owner, [entity], ct))[0];
        }, ct);
    }

    private async Task<Guid> CreateTargetAsync(
        Guid owner,
        NoteTaskSuggestionEntity entity,
        Guid? eventCalendarId,
        CancellationToken ct)
    {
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
            entity.EventId = null;
            return task.Id;
        }

        if (eventCalendarId is not { } calendarId || entity.StartAt is not { } start ||
            entity.EndAt is not { } end)
            throw new DomainException(40001, "日程建议缺少已核对的日历或起止时间");
        var created = await calendar.CreateEventAsync(new CreateEventRequest(
            calendarId,
            entity.Title,
            entity.Description,
            null,
            start,
            end,
            null,
            IsAllDay: false,
            TimeZoneId: entity.TimeZoneId), ct);
        var storedEvent = await db.Set<EventEntity>()
            .Include(x => x.Calendar)
            .SingleAsync(x => x.Id == created.Id && x.Calendar.UserId == owner, ct);
        storedEvent.Source = "note-suggestion";
        storedEvent.UpdatedAt = timeProvider.GetUtcNow();
        entity.EventId = created.Id;
        entity.TaskId = null;
        entity.CalendarId = created.CalendarId;
        return created.Id;
    }

    private void AddLinkRecord(
        Guid owner,
        NoteTaskSuggestionEntity entity,
        Guid targetId,
        string resolution,
        DateTimeOffset now) =>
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

    private async Task ReplaceCurrentLinkAsync(
        Guid owner,
        NoteTaskSuggestionEntity entity,
        Guid targetId,
        string resolution,
        DateTimeOffset now,
        CancellationToken ct,
        Guid? previousTargetId = null)
    {
        var suggestionIds = await SuggestionIdsForStableItemAsync(owner, entity, ct);
        var currentLinks = await db.Set<NoteTaskSuggestionLinkEntity>()
            .Where(x => x.UserId == owner && suggestionIds.Contains(x.SuggestionId) && x.IsCurrent)
            .ToListAsync(ct);
        foreach (var link in currentLinks)
        {
            link.IsCurrent = false;
            link.ReplacedAt = now;
        }

        if (currentLinks.Count == 0 && previousTargetId is { } previousId && previousId != targetId)
        {
            db.Set<NoteTaskSuggestionLinkEntity>().Add(new()
            {
                UserId = owner,
                NoteId = entity.NoteId,
                Suggestion = entity,
                Kind = entity.Kind,
                TargetId = previousId,
                Resolution = entity.Resolution ?? "Created",
                IsCurrent = false,
                LinkedAt = entity.ConfirmedAt ?? entity.CreatedAt,
                ReplacedAt = now
            });
        }

        AddLinkRecord(owner, entity, targetId, resolution, now);
    }

    private async Task<Guid[]> SuggestionIdsForStableItemAsync(
        Guid owner, NoteTaskSuggestionEntity entity, CancellationToken ct)
    {
        if (entity.StableItemKey is not { } stableItemKey)
            return [entity.Id];

        return await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == entity.NoteId &&
                x.StableItemKey == stableItemKey)
            .Select(x => x.Id)
            .ToArrayAsync(ct);
    }

    private static Guid? CurrentTargetId(NoteTaskSuggestionEntity entity) =>
        entity.Kind == NoteTaskSuggestionKinds.Event ? entity.EventId : entity.TaskId;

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
                if (!request.CreateSeparate)
                {
                    if (entity.StableItemKey is null)
                        throw new DomainException(40901,
                            "来源或行动身份无法稳定核验；请先关联已有对象，或明确选择另建");
                    var possibleDuplicate = await FindPossibleDuplicateAsync(owner, entity, ct);
                    if (possibleDuplicate is not null)
                    {
                        var possibleDuplicateTargetId = CurrentTargetId(possibleDuplicate);
                        var label = entity.Kind == NoteTaskSuggestionKinds.Event ? "日程" : "任务";
                        throw new DomainException(40901, possibleDuplicateTargetId is { } duplicateTarget
                            ? $"发现可能重复的{label}，请先关联已有对象，或明确选择另建。候选对象 {duplicateTarget:D}"
                            : "发现可能重复的建议，请先核对候选记录，或明确选择另建");
                    }
                    var sameTitleTargetId = await FindExistingObjectWithSameTitleAsync(owner, entity, ct);
                    if (sameTitleTargetId is { } existingTargetId)
                        throw new DomainException(40901,
                            $"发现标题相同的现有事项 {existingTargetId:D}，为避免重复创建，未重复创建；请先关联已有对象或明确选择另建");
                }

                if (entity.Kind == NoteTaskSuggestionKinds.Event)
                {
                    ValidateEventRange(entity);
                    ValidateEventTimeZone(entity);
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
                if (duplicate is not null && !request.CreateSeparate)
                    throw DuplicateSuggestion(duplicate);
                var confirmationFingerprint = ConfirmationFingerprint(fingerprint, sameItem.Count);

                var targetId = await CreateTargetAsync(owner, entity, eventCalendarId, ct);

                var now = timeProvider.GetUtcNow();
                entity.Status = NoteTaskSuggestionStatuses.Confirmed;
                entity.ConfirmRequestId = request.RequestId;
                entity.Resolution = "Created";
                entity.ItemFingerprint = confirmationFingerprint;
                entity.ConfirmedAt = now;
                entity.UpdatedAt = now;
                entity.Revision = Guid.NewGuid();
                await ReplaceCurrentLinkAsync(
                    owner, entity, targetId, "Created", now, ct);
                await db.SaveChangesAsync(ct);
                return (await MapDetailedAsync(owner, [entity], ct))[0];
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
            if (stored is not null && !request.CreateSeparate)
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

    internal static NoteTaskSuggestionDto Map(
        NoteTaskSuggestionEntity entity,
        NoteTaskSuggestionLinkedObjectDto? linkedObject = null,
        IReadOnlyList<NoteTaskSuggestionLinkDto>? linkHistory = null,
        IReadOnlyList<NoteTaskSuggestionDuplicateCandidateDto>? possibleDuplicates = null,
        NoteTaskSuggestionLinkEntity? currentLink = null)
    {
        var taskId = currentLink is null
            ? entity.TaskId
            : currentLink.Kind == NoteTaskSuggestionKinds.Task ? currentLink.TargetId : null;
        var eventId = currentLink is null
            ? entity.EventId
            : currentLink.Kind == NoteTaskSuggestionKinds.Event ? currentLink.TargetId : null;

        return new(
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
            taskId,
            eventId,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.ConfirmedAt,
            entity.DismissedAt,
            entity.StableItemKey,
            entity.SourceReference,
            currentLink?.Resolution ?? entity.Resolution,
            linkedObject,
            linkHistory ?? [],
            possibleDuplicates ?? [],
            entity.ActionReference);
    }

    internal static NoteTaskSuggestionExtractionDto MapTextExtraction(
        NoteTaskSuggestionExtractionEntity entity) =>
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
            entity.ModelProfileId ?? throw new InvalidOperationException(
                "Text extraction is missing its model profile id"),
            entity.ModelRevision ?? throw new InvalidOperationException(
                "Text extraction is missing its model revision"),
            entity.ModelEndpoint ?? throw new InvalidOperationException(
                "Text extraction is missing its model endpoint"),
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
            entity.FinishedAt,
            Enum.Parse<NoteTaskSuggestionSourceKindDto>(entity.SourceKind));

    internal static NoteTaskSuggestionDerivedImportDto MapDerivedImport(
        NoteTaskSuggestionExtractionEntity entity) =>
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
            entity.PromptVersion,
            Enum.Parse<NoteTaskSuggestionExtractionStatusDto>(entity.Status),
            entity.Revision,
            entity.AttemptCount,
            entity.SuggestionCount,
            entity.ErrorCode,
            entity.ErrorMessage,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.StartedAt,
            entity.FinishedAt,
            Enum.Parse<NoteTaskSuggestionSourceKindDto>(entity.SourceKind));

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
        MapTextExtraction(ReplayEntity(entity, fingerprint));

    private static NoteTaskSuggestionDerivedImportDto ReplayDerivedImport(
        NoteTaskSuggestionExtractionEntity entity, string fingerprint) =>
        MapDerivedImport(ReplayEntity(entity, fingerprint));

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

    private static void ValidateRecommendationImportRequest(
        ImportNoteDerivedRecommendationsRequest request, Guid owner)
    {
        if (request.RequestId == Guid.Empty || request.NoteId == Guid.Empty ||
            request.ArtifactId == Guid.Empty || request.VersionId == Guid.Empty)
            throw new DomainException(40001, "导入请求或笔记版本标识无效");
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "账号已改变，请刷新当前笔记版本");
        if (!IsSha256(request.ExpectedContentSha256))
            throw new DomainException(40001, "预期派生版本 SHA-256 必须是 64 位十六进制");
    }

    private static void ValidateRecommendationImportSource(
        NoteTaskSuggestionSource source, ImportNoteDerivedRecommendationsRequest request)
    {
        if (source.NoteId != request.NoteId || source.ArtifactId != request.ArtifactId ||
            source.ArtifactVersionId != request.VersionId)
            throw new DomainException(40901, "结构化推荐与固定笔记版本不一致");
        if (!HashEquals(source.ContentSha256, request.ExpectedContentSha256))
            throw new DomainException(40901, "派生版本内容已变化，请刷新后重新核对建议");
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
            return (null, null);
        }

        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            !NoteTaskSuggestionTimeZone.IsIana(timeZoneId))
            throw new DomainException(40001, "日程时区必须是有效的 IANA 时区");
        if (request.Due.HasValue)
            throw new DomainException(40001, "日程建议必须用 start/end 表示时间，不能使用 due");
        var hasStart = request.Start.HasValue || request.StartRaw is not null;
        var hasEnd = request.End.HasValue || request.EndRaw is not null;
        if (hasStart != hasEnd)
            throw new DomainException(40001, "日程建议 start 和 end 必须同时提供或同时为空");

        var start = ResolveEventTime(request.StartRaw, request.Start, timeZoneId, "开始时间");
        var end = ResolveEventTime(request.EndRaw, request.End, timeZoneId, "结束时间");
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

    private static void ValidateEventTimeZone(NoteTaskSuggestionEntity entity)
    {
        if (string.IsNullOrWhiteSpace(entity.TimeZoneId))
            return;
        if (entity.TimeZoneId.Trim().Length > 100 ||
            !NoteTaskSuggestionTimeZone.IsIana(entity.TimeZoneId))
            throw new DomainException(40001, "日程时区必须是有效的 IANA 时区，请先编辑修正");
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
            return (await MapDetailedAsync(owner, [entity], ct))[0];
        if (state == OriginalObjectState.Deleted)
            throw new DomainException(40901,
                $"原{label} {targetId:D} 已删除；普通回放不会重新创建。" +
                "如需重新添加，请在建议卡片中明确确认重新添加。");
        throw new DomainException(40901,
            $"原{label}不存在或不可读；原确认请求保留，不会补建第二个对象");
    }

    private async Task<OriginalObjectState> OriginalObjectStateAsync(
        Guid owner, NoteTaskSuggestionEntity entity, CancellationToken ct)
    {
        var targetId = CurrentTargetId(entity);
        return targetId is { } id
            ? await TargetStateAsync(owner, entity.Kind, id, ct)
            : OriginalObjectState.Missing;
    }

    private async Task<OriginalObjectState> TargetStateAsync(
        Guid owner, string kind, Guid targetId, CancellationToken ct)
    {
        if (kind == NoteTaskSuggestionKinds.Event)
        {
            var stored = await db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Id == targetId && x.Calendar.UserId == owner)
                .Select(x => new { x.DeletedAt })
                .SingleOrDefaultAsync(ct);
            return stored is null
                ? OriginalObjectState.Missing
                : stored.DeletedAt is null
                    ? OriginalObjectState.Active
                    : OriginalObjectState.Deleted;
        }

        var task = await db.Set<TaskEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == targetId && x.UserId == owner)
            .Select(x => new { x.DeletedAt })
            .SingleOrDefaultAsync(ct);
        return task is null
            ? OriginalObjectState.Missing
            : task.DeletedAt is null
                ? OriginalObjectState.Active
                : OriginalObjectState.Deleted;
    }

    private async Task<bool> IsDeletedCurrentRecreationTargetAsync(
        Guid owner,
        NoteTaskSuggestionEntity entity,
        Guid expectedTargetId,
        CancellationToken ct)
    {
        var suggestionIds = await SuggestionIdsForStableItemAsync(owner, entity, ct);
        var currentLinks = await db.Set<NoteTaskSuggestionLinkEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && suggestionIds.Contains(x.SuggestionId) && x.IsCurrent)
            .OrderByDescending(x => x.LinkedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        if (currentLinks.Count > 0)
        {
            var latest = currentLinks[0];
            return latest.Kind == entity.Kind && latest.TargetId == expectedTargetId &&
                await TargetStateAsync(owner, entity.Kind, expectedTargetId, ct) == OriginalObjectState.Deleted;
        }

        var confirmedItems = await db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == entity.NoteId &&
                x.Kind == entity.Kind && x.Status == NoteTaskSuggestionStatuses.Confirmed &&
                (x.TaskId == expectedTargetId || x.EventId == expectedTargetId))
            .OrderByDescending(x => x.ConfirmedAt ?? x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        var matchingItem = confirmedItems.FirstOrDefault(candidate =>
            candidate.Id == entity.Id ||
            entity.StableItemKey is { } stableItemKey && candidate.StableItemKey == stableItemKey ||
            entity.SourceReference is { Length: > 0 } sourceReference &&
                candidate.SourceReference == sourceReference ||
            string.Equals(candidate.Title.Trim(), entity.Title.Trim(), StringComparison.OrdinalIgnoreCase));
        if (matchingItem is null || CurrentTargetId(matchingItem) != expectedTargetId)
            return false;
        return await TargetStateAsync(owner, entity.Kind, expectedTargetId, ct) == OriginalObjectState.Deleted;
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
            .Where(x => (entity.StableItemKey is { } stableKey && x.StableItemKey == stableKey) ||
                string.Equals(
                    ItemFingerprint(x, FingerprintCalendarId(x, eventCalendarId)),
                    fingerprint,
                    StringComparison.Ordinal))
            .ToList();
    }

    private Task<NoteTaskSuggestionEntity?> FindPossibleDuplicateAsync(
        Guid owner, NoteTaskSuggestionEntity entity, CancellationToken ct)
    {
        if (entity.StableItemKey is not { Length: > 0 } stableItemKey)
            return Task.FromResult<NoteTaskSuggestionEntity?>(null);

        return db.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.UserId == owner && x.NoteId == entity.NoteId &&
                x.Kind == entity.Kind && x.Status == NoteTaskSuggestionStatuses.Confirmed &&
                x.StableItemKey == stableItemKey)
            .OrderByDescending(x => x.ConfirmedAt ?? x.CreatedAt)
            .ThenBy(x => x.Id)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<Guid?> FindExistingObjectWithSameTitleAsync(
        Guid owner, NoteTaskSuggestionEntity entity, CancellationToken ct)
    {
        var title = entity.Title.Trim().ToLowerInvariant();
        if (entity.Kind == NoteTaskSuggestionKinds.Task)
            return await db.Set<TaskEntity>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.UserId == owner && x.DeletedAt == null &&
                    x.Title.Trim().ToLower() == title)
                .OrderBy(x => x.Id)
                .Select(x => (Guid?)x.Id)
                .FirstOrDefaultAsync(ct);

        if (entity.StartAt is not { } start || entity.EndAt is not { } end)
            return null;

        return await db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Calendar.UserId == owner && x.DeletedAt == null &&
                x.Title.Trim().ToLower() == title && x.DtStart < end && x.DtEnd > start)
            .OrderBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct);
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

    internal static string ItemFingerprint(
        NoteTaskSuggestionEntity entity, Guid? resolvedCalendarId = null)
    {
        var calendarId = entity.Kind == NoteTaskSuggestionKinds.Event
            ? resolvedCalendarId ?? entity.CalendarId
            : entity.CalendarId;
        var payload = entity.Kind == NoteTaskSuggestionKinds.Event
            ? string.Join('|',
                "event-v1",
                FingerprintPart(entity.UserId.ToString("D")),
                FingerprintPart(entity.NoteId.ToString("D")),
                FingerprintPart(entity.Kind),
                FingerprintPart(entity.Title.Trim()),
                UnixSeconds(entity.StartAt),
                UnixSeconds(entity.EndAt),
                FingerprintPart(calendarId?.ToString("D")))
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

    internal static string StableItemKeyFor(
        Guid noteId, string kind, string sourceReference, string actionReference)
    {
        var payload = string.Join('|',
            "source-action-quote-v2",
            FingerprintPart(noteId.ToString("D")),
            FingerprintPart(kind),
            FingerprintPart(sourceReference),
            FingerprintPart(actionReference));
        return Hash(payload);
    }

    internal static bool HasUniqueSourceReference(string source, string reference, out bool unique)
    {
        if (string.IsNullOrEmpty(reference))
        {
            unique = false;
            return false;
        }
        var first = source.IndexOf(reference, StringComparison.Ordinal);
        unique = first >= 0 && source.IndexOf(reference, first + 1,
            StringComparison.Ordinal) < 0;
        return first >= 0;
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

    private static string Fingerprint(
        StartNoteTaskSuggestionExtractionRequest request,
        string? promptVersion = null) =>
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
            promptVersion = promptVersion ?? NoteTaskSuggestionPrompt.Version
        }, Json));

    private static string RecommendationImportFingerprint(
        ImportNoteDerivedRecommendationsRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            request.RequestId,
            request.ExpectedUserId,
            request.NoteId,
            request.ArtifactId,
            request.VersionId,
            expectedContentSha256 = NormalizeHash(request.ExpectedContentSha256),
            sourceKind = NoteTaskSuggestionSourceKinds.DerivedRecommendations,
            promptVersion = "derived-recommendations-v1"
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
