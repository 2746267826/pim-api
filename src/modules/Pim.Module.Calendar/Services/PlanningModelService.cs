using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Operations;
using Pim.Core.Planning;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Operations;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

public class PlanningModelService
{
    private static readonly HashSet<string> DefaultLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "events",
        "task-segments",
        "habits",
        "availability",
        "ai-placeholders"
    };

    private static readonly HashSet<string> OutlookSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "outlook",
        "outlook-graph",
        "outlook-ics"
    };

    /// <summary>
    /// #351：归档态取值。必须与前端 <c>HabitsPage</c> 的过滤口径一致 ——
    /// 它按 <c>status === 'archived'</c>（忽略大小写）区分「执行中」与「归档」页签。
    /// </summary>
    internal const string ArchivedHabitStatus = "Archived";

    private readonly PimDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IOperationConfirmationService? _confirmationService;
    private readonly RecurrenceService _recurrence;
    private readonly IAiPurposeTextCallService? _aiTextCalls;
    private readonly TimeProvider _timeProvider;

    public PlanningModelService(
        PimDbContext db,
        ICurrentUserService currentUser,
        IOperationConfirmationService? confirmationService = null,
        RecurrenceService? recurrence = null,
        IAiPurposeTextCallService? aiTextCalls = null,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _currentUser = currentUser;
        _confirmationService = confirmationService;
        _recurrence = recurrence ?? new RecurrenceService(NullLogger<RecurrenceService>.Instance);
        _aiTextCalls = aiTextCalls;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private Guid UserId => _currentUser.UserId ?? throw new DomainException(01002, "Login required");

    public async Task<CalendarLayerResponse> GetCalendarLayersAsync(
        CalendarLayerQuery query,
        CancellationToken ct = default)
    {
        var userId = UserId;
        if (query.End <= query.Start)
            throw new DomainException(02027, "Layer end must be after start");

        var requestedLayers = NormalizeLayers(query.Layers);
        var items = new List<CalendarLayerItem>();

        if (requestedLayers.Contains("events"))
        {
            var minValidDate = DateTimeOffset.MinValue.AddYears(100);
            var (allDayStartDate, allDayEndDateExclusive) =
                EventQueryContract.GetAllDayDateCandidateWindow(query.Start, query.End);
            var eventEntities = await _db.Set<EventEntity>()
                .AsNoTracking()
                .Include(e => e.Calendar)
                .Where(e => e.Calendar.UserId == userId
                    && (
                        (e.IsAllDay
                         && ((e.AllDayStartDate != null
                              && e.AllDayEndDateExclusive != null
                              && ((e.AllDayEndDateExclusive > allDayStartDate
                                   && e.AllDayStartDate < allDayEndDateExclusive)
                                  || !string.IsNullOrEmpty(e.RRule)
                                  || e.IsException))
                             || ((e.AllDayStartDate == null || e.AllDayEndDateExclusive == null)
                                 && ((e.DtStart < query.End && e.DtEnd > query.Start)
                                     || !string.IsNullOrEmpty(e.RRule)
                                     || e.IsException))))
                        || (!e.IsAllDay
                            && e.DtStart > minValidDate
                            && e.DtEnd > minValidDate
                            && ((e.DtStart < query.End && e.DtEnd > query.Start)
                                || !string.IsNullOrEmpty(e.RRule)
                                || e.IsException))
                    ))
                .ToListAsync(ct);

            var expanded = _recurrence.ExpandEventsV2(eventEntities, query.Start, query.End);

            items.AddRange(expanded
                .Where(ex => !query.OutlookOnly || IsOutlookSource(ex.Entity.Source))
                .Select(ex => new CalendarLayerItem(
                    $"event:{ex.OccurrenceId}",
                    "events",
                    "event",
                    ex.OccurrenceId,
                    ex.Entity.Title,
                    ex.OccurrenceStart,
                    ex.OccurrenceEnd,
                    ex.Entity.Source,
                    ex.Entity.Status,
                    ex.Entity.Calendar.Color,
                    false)));
        }

        if (requestedLayers.Contains("task-segments"))
        {
            // 工单 03 D2.1：ends_at 变为可空后，「正在计时」的段（ends_at IS NULL）必须仍然出现在
            // 图层里。直接写 s.EndsAt > query.Start 在 SQL 里对 NULL 结果是 unknown，整行会被过滤掉，
            // 于是计时一开始段就从日历上消失。开放段以查询时刻为右端参与判定与展示。
            var layerNow = _timeProvider.GetUtcNow();
            var segments = await _db.Set<TaskExecutionSegmentEntity>()
                .AsNoTracking()
                .Include(s => s.Task)
                .Where(s => s.UserId == userId
                    && s.StartsAt < query.End
                    && (s.EndsAt ?? layerNow) > query.Start)
                .ToListAsync(ct);

            items.AddRange(segments
                .Where(s => !query.OutlookOnly || IsOutlookSource(s.Source))
                .Select(s => new CalendarLayerItem(
                    $"task-segment:{s.Id}",
                    "task-segments",
                    "task-segment",
                    s.Id,
                    s.Task.Title,
                    s.StartsAt,
                    s.EndsAt ?? layerNow,
                    s.Source,
                    s.Status,
                    "#22C55E",
                    s.ConfirmationId.HasValue)));
        }

        if (requestedLayers.Contains("habits"))
        {
            // #351：归档习惯与已删除习惯一样不再是"活跃习惯"，其 occurrence 不得继续
            // 出现在日历 habits 图层 —— 今日区块 calendar.habits 走的正是这条查询，
            // 若不过滤，归档后今日区块仍会显示它。
            // 比较用忽略大小写口径，与前端 HabitsPage 的 status.toLowerCase() === 'archived'
            // 保持一致：只按大小写不同就漏过滤，会让界面与图层互相矛盾。
            var archived = ArchivedHabitStatus.ToLowerInvariant();
            var occurrences = await _db.Set<HabitOccurrenceEntity>()
                .AsNoTracking()
                .Include(o => o.HabitRoutine)
                .Where(o => o.UserId == userId
                    && o.StartsAt < query.End
                    && o.EndsAt > query.Start
                    && o.HabitRoutine.Status.ToLower() != archived)
                .ToListAsync(ct);

            items.AddRange(occurrences
                .Where(o => !query.OutlookOnly || IsOutlookSource(o.Source))
                .Select(o => new CalendarLayerItem(
                    $"habit:{o.Id}",
                    "habits",
                    "habit-occurrence",
                    o.Id,
                    o.HabitRoutine.Title,
                    o.StartsAt,
                    o.EndsAt,
                    o.Source,
                    o.Status,
                    "#A855F7",
                    o.ConfirmationId.HasValue)));
        }

        if (requestedLayers.Contains("availability"))
        {
            var windows = await _db.Set<AvailabilityWindowEntity>()
                .AsNoTracking()
                .Where(a => a.UserId == userId
                    && a.StartsAt < query.End
                    && a.EndsAt > query.Start)
                .ToListAsync(ct);

            items.AddRange(windows
                .Where(a => !query.OutlookOnly || IsOutlookSource(a.Source))
                .Select(a => new CalendarLayerItem(
                    $"availability:{a.Id}",
                    "availability",
                    "availability-window",
                    a.Id,
                    a.Title,
                    a.StartsAt,
                    a.EndsAt,
                    a.Source,
                    a.Kind,
                    "#0EA5E9",
                    false)));
        }

        if (requestedLayers.Contains("ai-placeholders"))
        {
            var placeholders = await _db.Set<AiPlanningPlaceholderEntity>()
                .AsNoTracking()
                .Where(p => p.UserId == userId
                    && p.StartsAt < query.End
                    && p.EndsAt > query.Start)
                .ToListAsync(ct);

            items.AddRange(placeholders
                .Where(p => !query.OutlookOnly || IsOutlookSource(p.Source))
                .Select(p => new CalendarLayerItem(
                    $"ai-placeholder:{p.Id}",
                    "ai-placeholders",
                    "ai-planning-placeholder",
                    p.Id,
                    p.Title,
                    p.StartsAt,
                    p.EndsAt,
                    p.Source,
                    p.Status,
                    "#F97316",
                    true)));
        }

        return new CalendarLayerResponse(
            query.Start,
            query.End,
            items
                .OrderBy(i => i.StartsAt)
                .ThenBy(i => i.Layer)
                .ThenBy(i => i.Title)
                .ThenBy(i => i.ObjectId)
                .ToList());
    }

    public async Task<IReadOnlyList<DomainProjectDto>> ListProjectsAsync(CancellationToken ct = default)
    {
        var userId = UserId;
        return await _db.Set<DomainProjectEntity>()
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .OrderBy(p => p.Name)
            .Select(p => new DomainProjectDto(p.Id, p.Name, p.Description, p.Status))
            .ToListAsync(ct);
    }

    public async Task<DomainProjectDto> CreateProjectAsync(
        CreateDomainProjectRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        ValidateRequired(request.Name, "Project name", 255);
        var now = DateTimeOffset.UtcNow;
        var entity = new DomainProjectEntity
        {
            UserId = userId,
            Name = request.Name.Trim(),
            Description = request.Description,
            Status = NormalizeShort(request.Status, "Active"),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<DomainProjectEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return new DomainProjectDto(entity.Id, entity.Name, entity.Description, entity.Status);
    }

    public async Task<IReadOnlyList<TaskBookDto>> ListTaskBooksAsync(CancellationToken ct = default)
    {
        var userId = UserId;
        var books = await _db.Set<TaskBookEntity>()
            .AsNoTracking()
            .Where(b => b.UserId == userId)
            .OrderBy(b => b.Name)
            .ToListAsync(ct);

        var counts = await _db.Set<TaskEntity>()
            .AsNoTracking()
            .Where(t => t.UserId == userId
                && t.TaskBookId != null
                && t.DeletedAt == null)
            .GroupBy(t => t.TaskBookId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var countsByBook = counts
            .Where(g => g.Key.HasValue)
            .ToDictionary(g => g.Key!.Value, g => g.Count);

        return books
            .Select(b => new TaskBookDto(
                b.Id,
                b.DomainProjectId,
                b.Name,
                b.Kind,
                b.Status,
                countsByBook.GetValueOrDefault(b.Id)))
            .ToList();
    }

    public async Task<TaskBookDto> CreateTaskBookAsync(
        CreateTaskBookRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        ValidateRequired(request.Name, "Task book name", 255);
        if (request.DomainProjectId.HasValue)
        {
            var projectExists = await _db.Set<DomainProjectEntity>()
                .AnyAsync(p => p.Id == request.DomainProjectId.Value && p.UserId == userId, ct);
            if (!projectExists)
                throw new DomainException(02028, "Project does not exist");
        }

        var now = DateTimeOffset.UtcNow;
        var entity = new TaskBookEntity
        {
            UserId = userId,
            DomainProjectId = request.DomainProjectId,
            Name = request.Name.Trim(),
            Kind = NormalizeShort(request.Kind, "task"),
            Status = NormalizeShort(request.Status, "Active"),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<TaskBookEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return new TaskBookDto(entity.Id, entity.DomainProjectId, entity.Name, entity.Kind, entity.Status);
    }

    /// <summary>
    /// 读取任务的清单项（api#443：此前只有增/改/删，清单写进去读不回来）。
    /// 先校验任务归属（不存在或不属于当前用户 → 02004，与其它任务子资源一致），
    /// 再返回未软删除的条目，按 <c>SortOrder</c> 升序、同序按创建时间升序、再同则按 Id，
    /// 保证任何时候顺序都确定（批量导入常出现同序同刻）。
    /// </summary>
    public async Task<IReadOnlyList<TaskChecklistItemDto>> ListChecklistItemsAsync(
        Guid taskId,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        return await _db.Set<TaskChecklistItemEntity>()
            .AsNoTracking()
            .Where(i => i.TaskId == task.Id && i.UserId == userId && i.DeletedAt == null)
            .OrderBy(i => i.SortOrder)
            .ThenBy(i => i.CreatedAt)
            .ThenBy(i => i.Id)
            .Select(i => new TaskChecklistItemDto(i.Id, i.TaskId, i.Title, i.IsDone, i.SortOrder))
            .ToListAsync(ct);
    }

    public async Task<TaskChecklistItemDto> AddChecklistItemAsync(
        Guid taskId,
        AddTaskChecklistItemRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        ValidateRequired(request.Title, "Checklist title", 255);
        var task = await GetTaskAsync(taskId, userId, ct);
        var sortOrder = request.SortOrder
            ?? await _db.Set<TaskChecklistItemEntity>()
                .Where(i => i.TaskId == task.Id && i.UserId == userId)
                .CountAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var entity = new TaskChecklistItemEntity
        {
            TaskId = task.Id,
            UserId = userId,
            Title = request.Title.Trim(),
            SortOrder = sortOrder,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<TaskChecklistItemEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return new TaskChecklistItemDto(entity.Id, entity.TaskId, entity.Title, entity.IsDone, entity.SortOrder);
    }

    public async Task<TaskChecklistItemDto> UpdateChecklistItemAsync(
        Guid taskId,
        Guid itemId,
        UpdateTaskChecklistItemRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        var item = await _db.Set<TaskChecklistItemEntity>()
            .FirstOrDefaultAsync(i => i.Id == itemId
                && i.TaskId == task.Id
                && i.UserId == userId
                && i.DeletedAt == null, ct)
            ?? throw new DomainException(02037, "Checklist item does not exist");

        if (request.Title is not null)
        {
            ValidateRequired(request.Title, "Checklist title", 255);
            item.Title = request.Title.Trim();
        }

        if (request.IsDone.HasValue)
            item.IsDone = request.IsDone.Value;

        item.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return new TaskChecklistItemDto(item.Id, item.TaskId, item.Title, item.IsDone, item.SortOrder);
    }

    public async Task<string> DeleteChecklistItemAsync(
        Guid taskId,
        Guid itemId,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        var item = await _db.Set<TaskChecklistItemEntity>()
            .FirstOrDefaultAsync(i => i.Id == itemId
                && i.TaskId == task.Id
                && i.UserId == userId
                && i.DeletedAt == null, ct)
            ?? throw new DomainException(02037, "Checklist item does not exist");

        var now = DateTimeOffset.UtcNow;
        item.DeletedAt = now;
        item.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return taskId.ToString();
    }

    public async Task<IReadOnlyList<HabitRoutineDto>> ListHabitsAsync(CancellationToken ct = default)
    {
        var userId = UserId;
        var habits = await _db.Set<HabitRoutineEntity>()
            .AsNoTracking()
            .Where(h => h.UserId == userId)
            .OrderBy(h => h.Title)
            .ToListAsync(ct);

        return habits.Select(ToHabitDto).ToList();
    }

    public async Task<HabitRoutineDto> GetHabitAsync(Guid habitId, CancellationToken ct = default)
    {
        var entity = await FindOwnHabitAsync(habitId, ct);
        return ToHabitDto(entity);
    }

    public async Task<HabitRoutineDto> CreateHabitAsync(
        CreateHabitRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        ValidateRequired(request.Title, "Habit title", 255);
        var now = DateTimeOffset.UtcNow;
        var entity = new HabitRoutineEntity
        {
            UserId = userId,
            Title = request.Title.Trim(),
            Description = request.Description,
            Cadence = NormalizeShort(request.Cadence, "Daily"),
            Source = NormalizeShort(request.Source, "manual"),
            Status = NormalizeShort(request.Status, "Active"),
            RuleJson = string.IsNullOrWhiteSpace(request.RuleJson) ? "{}" : request.RuleJson!,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<HabitRoutineEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return ToHabitDto(entity);
    }

    /// <summary>
    /// #351：编辑习惯（标题 / 描述 / cadence 等）。
    /// 只更新显式传入的字段 —— 未传的字段保持原值，避免调用方漏传就把长期习惯事实清空。
    /// </summary>
    public async Task<HabitRoutineDto> UpdateHabitAsync(
        Guid habitId,
        UpdateHabitRequest request,
        CancellationToken ct = default)
    {
        var entity = await FindOwnHabitAsync(habitId, ct);

        if (request.Title is not null)
        {
            ValidateRequired(request.Title, "Habit title", 255);
            entity.Title = request.Title.Trim();
        }

        // 空串 = 显式清空（存 null）；null/未传 = 保持不变。
        // 若把 null 也当清空，用户只改标题就会把描述静默抹掉（复审 Important）。
        if (request.Description is not null)
            entity.Description = string.IsNullOrWhiteSpace(request.Description)
                ? null
                : request.Description;

        if (request.Cadence is not null)
            entity.Cadence = NormalizeShort(request.Cadence, entity.Cadence);

        if (request.Status is not null)
            entity.Status = NormalizeShort(request.Status, entity.Status);

        if (request.RuleJson is not null)
            entity.RuleJson = string.IsNullOrWhiteSpace(request.RuleJson) ? "{}" : request.RuleJson;

        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return ToHabitDto(entity);
    }

    /// <summary>
    /// #351：归档习惯 —— 从活跃列表消失、出现在「归档」页签。
    /// 与前端既有过滤逻辑对齐：前端按 <c>status == "archived"</c>（忽略大小写）分流。
    /// 归档不删除数据，历史 occurrence 仍保留，可继续审计。
    /// </summary>
    public async Task<HabitRoutineDto> ArchiveHabitAsync(Guid habitId, CancellationToken ct = default)
    {
        var entity = await FindOwnHabitAsync(habitId, ct);
        entity.Status = ArchivedHabitStatus;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return ToHabitDto(entity);
    }

    /// <summary>
    /// #351：删除习惯。遵循仓库既有软删除惯例（<c>deleted_at</c>）：
    /// <list type="bullet">
    ///   <item><description>习惯行保留可审计，但所有展示面（列表 / 日历 habits 图层 /
    ///   今日区块走同一图层查询）都不再返回；</description></item>
    ///   <item><description>其历史 occurrence 一并软删除，不产生孤儿数据。</description></item>
    /// </list>
    /// </summary>
    public async Task DeleteHabitAsync(Guid habitId, CancellationToken ct = default)
    {
        var entity = await FindOwnHabitAsync(habitId, ct);
        var now = DateTimeOffset.UtcNow;

        // 先软删 occurrence：习惯一旦不可见，其 occurrence 也必须同步不可见，
        // 否则日历 habits 图层仍会通过 occurrence → habit 关联把它们渲染出来（孤儿展示）。
        var occurrences = await _db.Set<HabitOccurrenceEntity>()
            .Where(o => o.HabitRoutineId == entity.Id && o.DeletedAt == null)
            .ToListAsync(ct);
        foreach (var occurrence in occurrences)
        {
            occurrence.DeletedAt = now;
            occurrence.UpdatedAt = now;
        }

        entity.DeletedAt = now;
        entity.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 取当前用户自己的习惯；不存在、已删除或属于他人时一律抛「习惯不存在」——
    /// #351：越权访问不得暴露"该 id 存在但不属于你"，因此不区分这两种情形。
    /// </summary>
    private async Task<HabitRoutineEntity> FindOwnHabitAsync(Guid habitId, CancellationToken ct)
    {
        var userId = UserId;
        var entity = await _db.Set<HabitRoutineEntity>()
            .FirstOrDefaultAsync(h => h.Id == habitId && h.UserId == userId, ct);
        if (entity is null)
            throw new DomainException(02030, "Habit does not exist");
        return entity;
    }

    private static HabitRoutineDto ToHabitDto(HabitRoutineEntity entity)
        => new(
            entity.Id,
            entity.Title,
            ParseCadence(entity.Cadence),
            entity.Source,
            entity.Status,
            entity.Description);

    public async Task<IReadOnlyList<HabitOccurrenceDto>> ListHabitOccurrencesAsync(
        Guid habitId,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken ct = default)
    {
        if (end <= start)
            throw new DomainException(02029, "Habit occurrence end must be after start");

        var habit = await FindOwnHabitAsync(habitId, ct);
        var userId = UserId;
        var startsBefore = end.ToUniversalTime();
        var endsAfter = start.ToUniversalTime();
        return await _db.Set<HabitOccurrenceEntity>()
            .AsNoTracking()
            .Where(o => o.UserId == userId &&
                o.HabitRoutineId == habit.Id &&
                o.StartsAt < startsBefore &&
                o.EndsAt > endsAfter)
            .OrderBy(o => o.StartsAt)
            .ThenBy(o => o.EndsAt)
            .ThenBy(o => o.Id)
            .Select(o => new HabitOccurrenceDto(o.Id, o.HabitRoutineId, o.StartsAt, o.EndsAt, o.Status))
            .ToListAsync(ct);
    }

    public async Task<HabitOccurrenceDto> CreateHabitOccurrenceAsync(
        Guid habitId,
        CreateHabitOccurrenceRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var startsAt = request.StartsAt.ToUniversalTime();
        var endsAt = request.EndsAt.ToUniversalTime();
        if (endsAt <= startsAt)
            throw new DomainException(02029, "Habit occurrence end must be after start");

        var habitExists = await _db.Set<HabitRoutineEntity>()
            .AnyAsync(h => h.Id == habitId && h.UserId == userId, ct);
        if (!habitExists)
            throw new DomainException(02030, "Habit does not exist");

        var now = DateTimeOffset.UtcNow;
        var entity = new HabitOccurrenceEntity
        {
            HabitRoutineId = habitId,
            UserId = userId,
            StartsAt = startsAt,
            EndsAt = endsAt,
            Status = NormalizeShort(request.Status, "Planned"),
            Source = NormalizeShort(request.Source, "manual"),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<HabitOccurrenceEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return new HabitOccurrenceDto(entity.Id, entity.HabitRoutineId, entity.StartsAt, entity.EndsAt, entity.Status);
    }

    public async Task<IReadOnlyList<AvailabilityWindowDto>> ListAvailabilityAsync(CancellationToken ct = default)
    {
        var userId = UserId;
        return await _db.Set<AvailabilityWindowEntity>()
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .OrderBy(a => a.StartsAt)
            .Select(a => new AvailabilityWindowDto(a.Id, a.StartsAt, a.EndsAt, a.Kind, a.Source))
            .ToListAsync(ct);
    }

    public async Task<AvailabilityWindowDto> CreateAvailabilityWindowAsync(
        CreateAvailabilityWindowRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        ValidateRequired(request.Title, "Availability title", 255);
        var startsAt = request.StartsAt.ToUniversalTime();
        var endsAt = request.EndsAt.ToUniversalTime();
        if (endsAt <= startsAt)
            throw new DomainException(02031, "Availability end must be after start");

        var now = DateTimeOffset.UtcNow;
        var entity = new AvailabilityWindowEntity
        {
            UserId = userId,
            Title = request.Title.Trim(),
            StartsAt = startsAt,
            EndsAt = endsAt,
            Kind = NormalizeShort(request.Kind, "available"),
            Source = NormalizeShort(request.Source, "manual"),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<AvailabilityWindowEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return new AvailabilityWindowDto(entity.Id, entity.StartsAt, entity.EndsAt, entity.Kind, entity.Source);
    }

    public async Task<AiPlanningPlaceholderDto> CreateAiPlaceholderAsync(
        CreateAiPlanningPlaceholderRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        ValidateRequired(request.Title, "AI placeholder title", 255);
        var startsAt = request.StartsAt.ToUniversalTime();
        var endsAt = request.EndsAt.ToUniversalTime();
        if (endsAt <= startsAt)
            throw new DomainException(02032, "AI placeholder end must be after start");

        var now = DateTimeOffset.UtcNow;
        var entity = new AiPlanningPlaceholderEntity
        {
            UserId = userId,
            Title = request.Title.Trim(),
            StartsAt = startsAt,
            EndsAt = endsAt,
            Reason = request.Reason,
            Source = NormalizeShort(request.Source, "ai"),
            Status = "Suggested",
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<AiPlanningPlaceholderEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return MapAiPlaceholder(entity);
    }

    /// <summary>列出当前用户的排程建议（默认仅 Suggested 状态）。</summary>
    public async Task<IReadOnlyList<AiPlanPlaceholderViewDto>> ListAiPlaceholdersAsync(
        string? status, CancellationToken ct = default)
    {
        var userId = UserId;
        var query = _db.Set<AiPlanningPlaceholderEntity>()
            .Where(p => p.UserId == userId);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(p => p.Status == status);
        else
            query = query.Where(p => p.Status == "Suggested");

        var items = await query
            .OrderBy(p => p.StartsAt)
            .Take(50)
            .ToListAsync(ct);
        return items.Select(MapAiPlaceholderView).ToList();
    }

    /// <summary>忽略一条排程建议（不进入确认流）。</summary>
    public async Task<AiPlanPlaceholderViewDto> DismissAiPlaceholderAsync(
        Guid id, CancellationToken ct = default)
    {
        var userId = UserId;
        var placeholder = await _db.Set<AiPlanningPlaceholderEntity>()
            .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct)
            ?? throw new DomainException(02033, "AI placeholder does not exist");

        if (placeholder.Status is "Suggested" or "Dismissed")
        {
            placeholder.Status = "Dismissed";
            placeholder.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        return MapAiPlaceholderView(placeholder);
    }

    /// <summary>
    /// 生成排程建议：优先使用「日历排程」用途默认模型（AI 关闭、调用失败或输出非法时回退规则引擎）。
    /// 建议一律为 Suggested 状态，经既有确认流写回日历——AI 只提建议，不碰核心事实。
    /// </summary>
    public async Task<GenerateAiPlanResponse> GenerateAiPlanAsync(
        GenerateAiPlanRequest request, CancellationToken ct = default)
    {
        var userId = UserId;
        var horizonDays = Math.Clamp(request.HorizonDays ?? 7, 1, 30);
        var now = DateTimeOffset.UtcNow;
        var horizonEnd = now.AddDays(horizonDays);

        var tasksQuery = _db.Set<TaskEntity>()
            .Where(t => t.UserId == userId
                        && t.EstimatedDuration.HasValue
                        && t.CompletedAt == null
                        && t.DeletedAt == null
                        && t.Status != "CANCELLED");
        if (request.TaskIds is { Count: > 0 })
            tasksQuery = tasksQuery.Where(t => request.TaskIds.Contains(t.Id));

        var tasks = await tasksQuery
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.Due)
            .Take(10)
            .ToListAsync(ct);

        if (tasks.Count == 0)
            return new GenerateAiPlanResponse("none", []);

        string? fallbackReason = null;
        if (_aiTextCalls is not null)
        {
            var attempt = await TryGenerateWithAiAsync(userId, tasks, now, horizonEnd, ct);
            if (attempt.Response is not null)
                return attempt.Response;
            fallbackReason = attempt.FallbackReason;
        }
        else
            fallbackReason = "服务端未注册日历排程AI调用服务";

        return await GenerateWithEngineAsync(userId, tasks, fallbackReason, ct);
    }

    private async Task<(GenerateAiPlanResponse? Response, string? FallbackReason)> TryGenerateWithAiAsync(
        Guid userId, List<TaskEntity> tasks, DateTimeOffset now, DateTimeOffset horizonEnd,
        CancellationToken ct)
    {
        var windows = await _db.Set<AvailabilityWindowEntity>()
            .Where(w => w.UserId == userId && w.DeletedAt == null && w.EndsAt > now)
            .OrderBy(w => w.StartsAt)
            .Take(30)
            .ToListAsync(ct);
        var events = await _db.Set<EventEntity>()
            .Where(e => e.Calendar.UserId == userId && e.DtEnd > now && e.DtStart < horizonEnd)
            .OrderBy(e => e.DtStart)
            .Take(30)
            .ToListAsync(ct);

        var payload = new
        {
            now,
            horizonEnd,
            tasks = tasks.Select(t => new
            {
                t.Title,
                durationMinutes = (int)(t.EstimatedDuration ?? TimeSpan.FromHours(1)).TotalMinutes,
                t.Priority,
                t.Due
            }),
            availableWindows = windows
                .Where(w => string.Equals(w.Kind, "available", StringComparison.OrdinalIgnoreCase))
                .Select(w => new { w.StartsAt, w.EndsAt }),
            busyEvents = events.Select(e => new { e.DtStart, e.DtEnd })
        };

        AiTextCallResultDto result;
        try
        {
            result = await _aiTextCalls!.CallForPurposeAsync(AiPurpose.CalendarPlanning,
                new AiTextCallRequest(Guid.NewGuid(), userId, JsonSerializer.Serialize(payload),
                    "你是排程助手。根据用户的待办任务、可用时段与已有日程，给出排程建议。"
                    + "只输出一个 JSON 数组，不要输出其他任何文字。数组元素形如 "
                    + "{\"title\":\"任务标题\",\"start\":\"ISO8601 开始\",\"end\":\"ISO8601 结束\",\"reason\":\"一句话理由\"}。"
                    + "规则：start/end 必须在 now 与 horizonEnd 之间、避开 busyEvents、"
                    + "若给了 availableWindows 则只能排在窗口内、end 必须晚于 start、最多 10 条。"), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return (null, error is DomainException domain
                ? $"模型调用未成功：{domain.Message}"
                : "模型调用未成功，请核对AI设置、服务商状态与调用记录");
        }

        if (result.Status != AiRequestStatus.Succeeded || string.IsNullOrWhiteSpace(result.ResponseText))
            return (null, result.ErrorMessage is { Length: > 0 } error
                ? $"模型调用未成功：{error}"
                : "模型调用未返回可用内容");

        var items = ParseAiPlanJson(result.ResponseText, now, horizonEnd);
        if (items.Count == 0)
            return (null, "模型返回的内容没有可采纳的有效排程建议");

        var created = await PersistPlaceholdersAsync(userId, items, "ai", ct);
        return (new GenerateAiPlanResponse("ai", created), null);
    }

    /// <summary>防御式解析 AI 输出：定位首个 [ 与末个 ]，逐条校验时间与条数。</summary>
    internal static List<AiPlanItem> ParseAiPlanJson(string text, DateTimeOffset now, DateTimeOffset horizonEnd)
    {
        var startIdx = text.IndexOf('[');
        var endIdx = text.LastIndexOf(']');
        if (startIdx < 0 || endIdx <= startIdx)
            return [];

        var items = new List<AiPlanItem>();
        try
        {
            using var doc = JsonDocument.Parse(text[startIdx..(endIdx + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String)
                    continue;
                var hasStart = el.TryGetProperty("start", out var startEl) || el.TryGetProperty("startsAt", out startEl);
                var hasEnd = el.TryGetProperty("end", out var endEl) || el.TryGetProperty("endsAt", out endEl);
                if (!hasStart || !hasEnd)
                    continue;
                if (!DateTimeOffset.TryParse(startEl.GetString(), out var startAt)
                    || !DateTimeOffset.TryParse(endEl.GetString(), out var endAt))
                    continue;
                if (endAt <= startAt)
                    continue;
                if (startAt < now.AddHours(-1) || endAt > horizonEnd.AddDays(1))
                    continue;

                var title = titleEl.GetString()?.Trim();
                if (string.IsNullOrEmpty(title) || title.Length > 255)
                    continue;
                var reason = el.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                    ? reasonEl.GetString() ?? "AI 排程建议"
                    : "AI 排程建议";
                items.Add(new AiPlanItem(title, startAt, endAt, reason));
                if (items.Count >= 10) break;
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return items;
    }

    private async Task<GenerateAiPlanResponse> GenerateWithEngineAsync(
        Guid userId, List<TaskEntity> tasks, string? fallbackReason, CancellationToken ct)
    {
        var engine = new SchedulingEngine(_db);
        var solutions = await engine.GeneratePlansAsync(userId, tasks.Select(t => t.Id).ToList(), ct);
        var solution = solutions.FirstOrDefault(s => s.AlgorithmName.Contains("greedy", StringComparison.OrdinalIgnoreCase))
                       ?? solutions.FirstOrDefault();
        if (solution is null || solution.Slots.Count == 0)
            return new GenerateAiPlanResponse("none", [], fallbackReason);

        var items = solution.Slots.Take(10)
            .Select(s => new AiPlanItem(s.Title, s.Start, s.End, $"规则引擎建议（{solution.AlgorithmName}）"))
            .ToList();
        var created = await PersistPlaceholdersAsync(userId, items, "rule-engine", ct);
        return new GenerateAiPlanResponse("rule-engine", created, fallbackReason);
    }

    private async Task<IReadOnlyList<AiPlanPlaceholderViewDto>> PersistPlaceholdersAsync(
        Guid userId, List<AiPlanItem> items, string source, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var created = new List<AiPlanPlaceholderViewDto>();
        foreach (var item in items)
        {
            var entity = new AiPlanningPlaceholderEntity
            {
                UserId = userId,
                Title = item.Title,
                StartsAt = item.StartsAt.ToUniversalTime(),
                EndsAt = item.EndsAt.ToUniversalTime(),
                Reason = item.Reason,
                Source = source,
                Status = "Suggested",
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.Set<AiPlanningPlaceholderEntity>().Add(entity);
            created.Add(MapAiPlaceholderView(entity));
        }
        await _db.SaveChangesAsync(ct);
        return created;
    }

    internal sealed record AiPlanItem(string Title, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Reason);

    public async Task<OperationConfirmationDto> ConfirmAiPlaceholderAsync(
        Guid id,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var placeholder = await _db.Set<AiPlanningPlaceholderEntity>()
            .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct)
            ?? throw new DomainException(02033, "AI placeholder does not exist");

        var confirmations = _confirmationService ?? new OperationConfirmationService(_db);
        var payloadJson = JsonSerializer.Serialize(new
        {
            placeholderId = placeholder.Id,
            placeholder.Title,
            placeholder.StartsAt,
            placeholder.EndsAt,
            placeholder.Reason
        });
        var confirmation = await confirmations.CreateAsync(
            new CreateOperationConfirmationRequest(
                userId,
                "calendar.ai_placeholder.confirm",
                $"Confirm AI planning placeholder: {placeholder.Title}",
                OperationRiskLevel.L2PimFactChange,
                placeholder.Source,
                payloadJson,
                JsonSerializer.Serialize(new
                {
                    placeholder.Title,
                    placeholder.StartsAt,
                    placeholder.EndsAt,
                    placeholder.Reason
                }),
                DateTimeOffset.UtcNow.AddHours(12),
                null,
                ["ai-placeholder"],
                ["confirm", "reject"],
                "ai-planning-placeholder",
                placeholder.Id,
                false,
                null,
                payloadJson,
                false,
                null,
                "Create a planned fact only after confirmation",
                null,
                "Reject the confirmation or restore from audit timeline"),
            ct);

        placeholder.ConfirmationId = confirmation.Id;
        placeholder.Status = "PendingConfirmation";
        placeholder.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return confirmation;
    }

    public async Task<TaskExecutionSegmentResponse> CreateSegmentAsync(
        Guid taskId,
        CreateTaskExecutionSegmentRequest request,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var startsAt = request.StartsAt.ToUniversalTime();
        var endsAt = request.EndsAt.ToUniversalTime();
        if (endsAt <= startsAt)
            throw new DomainException(02024, "Segment end must be after start");

        ValidateShortRequired(request.Status, "Segment status");
        ValidateShortRequired(request.Source, "Segment source");

        var task = await GetTaskAsync(taskId, userId, ct);
        var now = DateTimeOffset.UtcNow;
        var segment = new TaskExecutionSegmentEntity
        {
            TaskId = task.Id,
            UserId = userId,
            StartsAt = startsAt,
            EndsAt = endsAt,
            Status = request.Status,
            Source = request.Source,
            PlanningReason = request.PlanningReason,
            CreatedAt = now,
            UpdatedAt = now
        };

        task.IsInbox = false;
        task.DtStart ??= startsAt;
        task.PlannedEnd ??= endsAt;
        task.UpdatedAt = now;

        _db.Set<TaskExecutionSegmentEntity>().Add(segment);
        await _db.SaveChangesAsync(ct);

        return MapSegment(segment, task.Title);
    }

    public async Task<IReadOnlyList<TaskExecutionSegmentResponse>> ListSegmentsAsync(
        Guid taskId,
        CancellationToken ct = default)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        return await _db.Set<TaskExecutionSegmentEntity>()
            .AsNoTracking()
            .Where(s => s.TaskId == task.Id && s.UserId == userId)
            .OrderBy(s => s.StartsAt)
            .Select(s => new TaskExecutionSegmentResponse(
                s.Id,
                s.TaskId,
                task.Title,
                s.StartsAt,
                s.EndsAt,
                s.Status,
                s.Source,
                s.PlanningReason,
                s.ConfirmationId))
            .ToListAsync(ct);
    }

    public async Task DeleteSegmentAsync(
        Guid taskId,
        Guid segmentId,
        CancellationToken ct = default)
    {
        var userId = UserId;
        _ = await GetTaskAsync(taskId, userId, ct);
        var segment = await _db.Set<TaskExecutionSegmentEntity>()
            .FirstOrDefaultAsync(s => s.Id == segmentId && s.TaskId == taskId && s.UserId == userId, ct)
            ?? throw new DomainException(02025, "Task execution segment does not exist");

        // 工单 03 D2.1：正在计时的段不能直接删掉 —— 否则任务会停在 IN-PROCESS 却没有任何在跑的段，
        // 且「累计时长」失去了闭合时刻。先暂停或结束再删。
        if (segment.EndsAt is null)
            throw new DomainException(02059, "正在计时的执行段不能删除，请先暂停或结束");

        var now = DateTimeOffset.UtcNow;
        segment.DeletedAt = now;
        segment.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    // ── 计时（工单 03 D2.1）───────────────────────────────────────────────────
    //
    // 语义：一次「开始 → … → 结束」= 一条段。段在跑时 ends_at IS NULL（Status=active）；
    // 「暂停」闭合当前段（Status=paused）；「再开始」新建下一条 active 段；
    // 「结束」闭合当前段（Status=completed）。因此**累计时长 = 各段区间之和**，
    // 暂停期间不会被算进来（暂停期间没有开放段）。
    // 同一任务同时只允许一条开放段，避免重复计时。

    /// <summary>开始计时：新建开放段，并把任务自然推进到 IN-PROCESS。</summary>
    public Task<TaskExecutionSegmentResponse> StartTimerAsync(Guid taskId, CancellationToken ct = default)
        // 复审 I1/I2：与终态更新共用同一把任务级锁，并且**在锁内**重读任务状态、重查开放段。
        // 否则两个并发 start 会同时通过「没有开放段」检查插出两条开放段；
        // 与「任务置为已完成」并发时还会留下「COMPLETED + ends_at IS NULL」。
        => TaskRowLock.WithTaskLocksAsync(_db, new[] { taskId }, () => StartTimerCoreAsync(taskId, ct), ct);

    private async Task<TaskExecutionSegmentResponse> StartTimerCoreAsync(Guid taskId, CancellationToken ct)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);

        if (TaskStatuses.IsTerminal(task.Status))
            throw new DomainException(02060, $"任务状态为 {task.Status}，不能开始计时");

        await EnsureNoRunningSegmentAsync(task.Id, userId, ct);

        var now = _timeProvider.GetUtcNow();
        var segment = new TaskExecutionSegmentEntity
        {
            TaskId = task.Id,
            UserId = userId,
            StartsAt = now,
            EndsAt = null,
            Status = TaskSegmentStatuses.Active,
            Source = TimerSource,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.Set<TaskExecutionSegmentEntity>().Add(segment);

        // 「进入 IN-PROCESS 就自然进入计时」的反向：开始计时即进入 IN-PROCESS。
        task.Status = TaskStatuses.InProcess;
        task.CompletedAt = null;
        task.UpdatedAt = now;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsOpenSegmentUniqueViolation(ex))
        {
            // 复审 I1：即便有任务级咨询锁，数据库那一层的部分唯一索引仍是最后一道网
            // （例如绕过服务端的写入、锁降级的环境）。冲突按业务语义转成 02058，
            // 而不是把 23505 漏成 500。
            throw new DomainException(02058, "该任务已有正在进行的计时，请先暂停或结束");
        }

        return MapSegment(segment, task.Title);
    }

    /// <summary>暂停计时：闭合当前开放段（paused）。</summary>
    public Task<TaskExecutionSegmentResponse> PauseTimerAsync(Guid taskId, CancellationToken ct = default)
        => TaskRowLock.WithTaskLocksAsync(_db, new[] { taskId }, () => PauseTimerCoreAsync(taskId, ct), ct);

    private async Task<TaskExecutionSegmentResponse> PauseTimerCoreAsync(Guid taskId, CancellationToken ct)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        var segment = await GetRunningSegmentAsync(task.Id, userId, ct)
            ?? throw new DomainException(02059, "该任务没有正在进行的计时");

        var now = _timeProvider.GetUtcNow();
        RunningSegments.Close(segment, TaskSegmentStatuses.Paused, now);
        task.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return MapSegment(segment, task.Title);
    }

    /// <summary>结束计时：闭合当前开放段（completed）。</summary>
    public Task<TaskExecutionSegmentResponse> StopTimerAsync(Guid taskId, CancellationToken ct = default)
        => TaskRowLock.WithTaskLocksAsync(_db, new[] { taskId }, () => StopTimerCoreAsync(taskId, ct), ct);

    private async Task<TaskExecutionSegmentResponse> StopTimerCoreAsync(Guid taskId, CancellationToken ct)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        var segment = await GetRunningSegmentAsync(task.Id, userId, ct)
            ?? throw new DomainException(02059, "该任务没有正在进行的计时");

        var now = _timeProvider.GetUtcNow();
        RunningSegments.Close(segment, TaskSegmentStatuses.Completed, now);
        task.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return MapSegment(segment, task.Title);
    }

    /// <summary>
    /// 任务计时状态 + 累计实际时长（工单 03 D2.1「可累加、可查询」/ D3 报告数据源）。
    /// 正在计时的段按「查询时刻 - startsAt」计入，因此报告侧读到的始终是当下的累计值。
    /// </summary>
    public async Task<TaskTimerStateResponse> GetTimerStateAsync(Guid taskId, CancellationToken ct = default)
    {
        var userId = UserId;
        var task = await GetTaskAsync(taskId, userId, ct);
        var segments = await _db.Set<TaskExecutionSegmentEntity>()
            .AsNoTracking()
            .Where(s => s.TaskId == task.Id && s.UserId == userId)
            .OrderBy(s => s.StartsAt)
            .ToListAsync(ct);

        var running = segments.FirstOrDefault(s => s.EndsAt is null);
        return new TaskTimerStateResponse(
            task.Id,
            task.Status,
            running?.Id,
            running?.StartsAt,
            AccumulatedSeconds(segments, _timeProvider.GetUtcNow()),
            segments.Count);
    }

    /// <summary>
    /// 累计实际执行时长（秒）：只统计 <c>active/paused/completed/cancelled</c> 段；
    /// 只有 <c>planned</c>（尚未执行）不计入。
    ///
    /// 复审 I7：<c>cancelled</c> 段代表「这段工作确实发生过，只是任务被取消/删除而中止」，
    /// 必须计入 —— 否则「跑 10 分钟 → 取消」会把 10 分钟抹掉，而「先暂停再取消」却保留，
    /// 同一段真实工作时间的结果取决于操作顺序。
    /// 开放段以 <paramref name="now"/> 为右端。
    ///
    /// 每段按**四舍五入**取秒：pim-web 的行内时长用同一口径，这样界面上「各行之和」
    /// 与「累计值」不会因为一个向下取整、一个四舍五入而对不上（工单 03 D2.1 的显示一致性）。
    /// </summary>
    public static long AccumulatedSeconds(
        IEnumerable<TaskExecutionSegmentEntity> segments,
        DateTimeOffset now)
    {
        long total = 0;
        foreach (var segment in segments)
        {
            if (!TaskSegmentStatuses.CountsAsExecuted(segment.Status))
                continue;

            var end = segment.EndsAt ?? now;
            if (end > segment.StartsAt)
                total += (long)Math.Round((end - segment.StartsAt).TotalSeconds, MidpointRounding.AwayFromZero);
        }

        return total;
    }

    private const string TimerSource = "timer";

    /// <summary>
    /// 判断异常链上是否有 PostgreSQL 唯一约束冲突（23505）。
    /// 用反射读 <c>SqlState</c>，避免在模块层直接依赖 Npgsql 类型（与 <c>MobileForensicIngestService</c> 同一做法）。
    /// </summary>
    private static bool IsOpenSegmentUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().Name != "PostgresException")
                continue;

            if (current.GetType().GetProperty("SqlState")?.GetValue(current) as string == "23505")
                return true;
        }

        return false;
    }

    private async Task<TaskExecutionSegmentEntity?> GetRunningSegmentAsync(
        Guid taskId,
        Guid userId,
        CancellationToken ct)
        => await _db.Set<TaskExecutionSegmentEntity>()
            .FirstOrDefaultAsync(s => s.TaskId == taskId && s.UserId == userId && s.EndsAt == null, ct);

    private async Task EnsureNoRunningSegmentAsync(Guid taskId, Guid userId, CancellationToken ct)
    {
        if (await GetRunningSegmentAsync(taskId, userId, ct) is not null)
            throw new DomainException(02058, "该任务已有正在进行的计时，请先暂停或结束");
    }

    private async Task<TaskEntity> GetTaskAsync(Guid taskId, Guid userId, CancellationToken ct)
        => await _db.Set<TaskEntity>()
            .FirstOrDefaultAsync(t => t.Id == taskId && t.UserId == userId, ct)
            ?? throw new DomainException(02004, "Task does not exist");

    private static void ValidateShortRequired(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 40)
            throw new DomainException(02026, $"{fieldName} must be 1-40 characters");
    }

    private static void ValidateRequired(string? value, string fieldName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
            throw new DomainException(02034, $"{fieldName} must be 1-{maxLength} characters");
    }

    private static string NormalizeShort(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        if (value.Length > 40)
            throw new DomainException(02035, "Value must be 1-40 characters");

        return value.Trim();
    }

    private static HabitCadence ParseCadence(string value)
        => Enum.TryParse<HabitCadence>(value, ignoreCase: true, out var cadence)
            ? cadence
            : HabitCadence.Custom;

    private static HashSet<string> NormalizeLayers(IReadOnlyList<string>? layers)
    {
        var raw = layers?
            .SelectMany(layer => layer.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(layer => !string.IsNullOrWhiteSpace(layer))
            .Select(layer => layer.ToLowerInvariant())
            .ToList();

        if (raw is null || raw.Count == 0)
            return new HashSet<string>(DefaultLayers, StringComparer.OrdinalIgnoreCase);

        if (raw.Any(s => s == "all"))
            return new HashSet<string>(DefaultLayers, StringComparer.OrdinalIgnoreCase);

        var aliasMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = "events",
            ["events"] = "events",
            ["task"] = "task-segments",
            ["tasks"] = "task-segments",
            ["task-segment"] = "task-segments",
            ["task-segments"] = "task-segments",
            ["task_segments"] = "task-segments",
            ["tasksegments"] = "task-segments",
            ["habit"] = "habits",
            ["habits"] = "habits",
            ["availability"] = "availability",
            ["available"] = "availability",
            ["avail"] = "availability",
            ["ai"] = "ai-placeholders",
            ["ai-placeholder"] = "ai-placeholders",
            ["ai-placeholders"] = "ai-placeholders",
            ["ai_placeholders"] = "ai-placeholders",
            ["aiplaceholder"] = "ai-placeholders",
            ["aiplaceholders"] = "ai-placeholders",
        };

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in raw)
        {
            if (aliasMap.TryGetValue(token, out var canonical))
                normalized.Add(canonical);
            else if (DefaultLayers.Contains(token))
                normalized.Add(token);
            else
            {
                // unknown token: ignore silently to avoid returning empty for typo (e.g. layers=evnts)
                // if all tokens are unknown the result will be empty and fall back to defaults below
            }
        }

        return normalized.Count > 0
            ? normalized
            : new HashSet<string>(DefaultLayers, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsOutlookSource(string source) => OutlookSources.Contains(source);

    private static AiPlanningPlaceholderDto MapAiPlaceholder(AiPlanningPlaceholderEntity entity)
        => new(
            entity.Id,
            entity.Title,
            entity.StartsAt,
            entity.EndsAt,
            entity.Reason,
            entity.ConfirmationId);

    private static AiPlanPlaceholderViewDto MapAiPlaceholderView(AiPlanningPlaceholderEntity entity)
        => new(
            entity.Id,
            entity.Title,
            entity.StartsAt,
            entity.EndsAt,
            entity.Reason,
            entity.Status,
            entity.Source,
            entity.ConfirmationId);

    private static TaskExecutionSegmentResponse MapSegment(TaskExecutionSegmentEntity segment, string taskTitle)
        => new(
            segment.Id,
            segment.TaskId,
            taskTitle,
            segment.StartsAt,
            segment.EndsAt,
            segment.Status,
            segment.Source,
            segment.PlanningReason,
            segment.ConfirmationId);
}
