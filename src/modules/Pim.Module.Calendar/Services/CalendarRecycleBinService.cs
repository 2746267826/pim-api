using System.Data;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Operations;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

public sealed class CalendarRecycleBinService
{
    // 运维清理的默认保留期。统一回收站的手动永久删除走 PurgeAsync。
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);

    private readonly PimDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly CalendarAuditWriter _audit;

    public CalendarRecycleBinService(PimDbContext db, ICurrentUserService currentUser, CalendarAuditWriter audit)
    {
        _db = db;
        _currentUser = currentUser;
        _audit = audit;
    }

    private Guid UserId => _currentUser.UserId ?? throw new DomainException(1002, "未登录");

    // 旧数据的全零 ID 不能把无关回收项合并成一组，否则用户无法单独处理它们。
    private static Guid? DeleteGroupId(Guid? operationId) => operationId == Guid.Empty ? null : operationId;

    public async Task<PagedResult<CalendarRecycleBinItem>> ListAsync(
        string? type,
        string? search,
        DateTimeOffset? deletedFrom,
        DateTimeOffset? deletedTo,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var items = await ListSnapshotAsync(type, search, deletedFrom, deletedTo, ct);
        var totalPages = (int)Math.Ceiling(items.Count / (double)pageSize);
        var offset = (long)(page - 1) * pageSize;
        var pageItems = items.Skip((int)Math.Min(offset, items.Count)).Take(pageSize).ToList();
        return new PagedResult<CalendarRecycleBinItem>(pageItems, page, pageSize, items.Count, totalPages);
    }

    // Both recycle-bin views group and page the same owner snapshot. The book and its members
    // must be read from one database generation, even when a restore commits between queries.
    public Task<IReadOnlyList<CalendarRecycleBinItem>> ListSnapshotAsync(string? type,
        string? search, DateTimeOffset? deletedFrom, DateTimeOffset? deletedTo, CancellationToken ct)
    {
        var normalizedType = NormalizeListType(type);
        if (!_db.Database.IsNpgsql() || _db.Database.CurrentTransaction is not null)
            return ReadItemsAsync(normalizedType, search, deletedFrom, deletedTo, ct);

        return _db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var snapshot = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var items = await ReadItemsAsync(normalizedType, search, deletedFrom, deletedTo, token);
            await snapshot.CommitAsync(token);
            return items;
        }, ct);
    }

    private async Task<IReadOnlyList<CalendarRecycleBinItem>> ReadItemsAsync(string normalizedType,
        string? search, DateTimeOffset? deletedFrom, DateTimeOffset? deletedTo, CancellationToken ct)
    {
        var items = new List<CalendarRecycleBinItem>();

        if (normalizedType is "all" or "calendar" or "task-book")
        {
            var calendars = await _db.Set<CalendarEntity>()
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(c => c.UserId == UserId && c.DeletedAt != null)
                .ToListAsync(ct);

            items.AddRange(calendars
                .Where(c => normalizedType == "all"
                    || (normalizedType == "calendar" && c.Kind != "task")
                    || (normalizedType == "task-book" && c.Kind == "task"))
                .Select(c => new CalendarRecycleBinItem(
                    c.Id,
                    c.Kind == "task" ? "task-book" : "calendar",
                    c.Name,
                    c.DeletedAt!.Value,
                    null,
                    null,
                    null,
                    "manual",
                    DeleteGroupId(c.DeletedByOperationId),
                    c.DeletedByOperationKind)));
        }

        if (normalizedType is "all" or "event")
        {
            var events = await _db.Set<EventEntity>()
                .IgnoreQueryFilters()
                .Include(e => e.Calendar)
                .Where(e => e.DeletedAt != null && e.Calendar.UserId == UserId)
                .Select(e => new CalendarRecycleBinItem(
                    e.Id,
                    "event",
                    e.Title,
                    e.DeletedAt!.Value,
                    e.Calendar.Name,
                    e.DtStart,
                    e.DtEnd,
                    e.Source,
                    DeleteGroupId(e.DeletedByOperationId),
                    e.DeletedByOperationKind) { BookId = e.CalendarId })
                .ToListAsync(ct);
            items.AddRange(events);
        }

        if (normalizedType is "all" or "task")
        {
            var tasks = await _db.Set<TaskEntity>()
                .IgnoreQueryFilters()
                .Include(t => t.Calendar)
                .Where(t => t.DeletedAt != null && t.UserId == UserId)
                .Select(t => new CalendarRecycleBinItem(
                    t.Id,
                    "task",
                    t.Title,
                    t.DeletedAt!.Value,
                    t.Calendar == null ? null : t.Calendar.Name,
                    t.DtStart,
                    t.PlannedEnd ?? t.Due,
                    "manual",
                    DeleteGroupId(t.DeletedByOperationId),
                    t.DeletedByOperationKind) { BookId = t.CalendarId })
                .ToListAsync(ct);
            items.AddRange(tasks);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            items = items
                .Where(i => i.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (i.BookName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        if (deletedFrom.HasValue)
            items = items.Where(i => i.DeletedAt >= deletedFrom.Value).ToList();
        if (deletedTo.HasValue)
            items = items.Where(i => i.DeletedAt <= deletedTo.Value).ToList();

        return items
            .OrderByDescending(i => i.DeletedAt)
            .ThenBy(i => i.Type, StringComparer.Ordinal)
            .ThenBy(i => i.Id)
            .DistinctBy(i => (i.Type, i.Id))
            .ToArray();
    }

    public async Task<CalendarRestorePreviewResponse> PreviewRestoreAsync(string type, Guid id, CancellationToken ct = default)
        => await BuildPreviewAsync(NormalizeType(type), id, ct);

    public async Task<CalendarOperationResult> RestoreAsync(
        string type,
        Guid id,
        CalendarRestoreRequest request,
        CancellationToken ct = default,
        Guid? requestId = null)
        => await RestoreWithCasAsync(type, id, request, null, ct, requestId);

    /// <summary>
    /// Restores a calendar item with the optional recycle-bin CAS token and request identity.
    /// </summary>
    public async Task<CalendarOperationResult> RestoreWithCasAsync(
        string type,
        Guid id,
        CalendarRestoreRequest request,
        DateTimeOffset? expectedDeletedAt,
        CancellationToken ct = default,
        Guid? requestId = null)
    {
        var normalizedType = NormalizeType(type);
        if (request.RestoreAsCopy && normalizedType is "calendar" or "task-book")
            throw new DomainException(02022, "仅日程和任务支持恢复为副本。");
        if (requestId == Guid.Empty)
            requestId = null;

        var operation = request.RestoreAsCopy
            ? "calendar.recycle_bin.restore_copy"
            : "calendar.recycle_bin.restore";
        try
        {
            if (requestId.HasValue)
            {
                var replay = await FindSuccessfulReplayAsync(operation, normalizedType, id, requestId.Value, ct);
                if (replay is not null)
                    return replay;
            }

            var preview = await BuildPreviewAsync(normalizedType, id, ct);
            if (preview.Conflicts.Count > 0 && !request.RestoreAsCopy)
                throw new DomainException(02020, "恢复存在冲突");

            var operationId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            return normalizedType switch
            {
                "event" => await RestoreEventAsync(id, request.RestoreAsCopy, operation, operationId, now, expectedDeletedAt, requestId, ct),
                "task" => await RestoreTaskAsync(id, request.RestoreAsCopy, operation, operationId, now, expectedDeletedAt, requestId, ct),
                "calendar" or "task-book" => await RestoreCalendarAsync(normalizedType, id, operation, operationId, now, expectedDeletedAt, requestId, ct),
                _ => throw new DomainException(02021, "不支持的回收站类型")
            };
        }
        catch (DomainException) when (requestId.HasValue)
        {
            // A concurrent request with the same identity may have committed while this request
            // waited for the resource lock. Read its receipt after the lock transaction ends.
            var replay = await FindSuccessfulReplayAsync(operation, normalizedType, id, requestId.Value, ct);
            if (replay is not null)
                return replay;

            throw;
        }
    }

    private async Task<CalendarOperationResult?> FindSuccessfulReplayAsync(
        string operation,
        string resourceType,
        Guid resourceId,
        Guid requestId,
        CancellationToken ct)
    {
        var receipt = await _db.AuditLogs
            .AsNoTracking()
            .Where(log => log.UserId == UserId
                && log.Action == operation
                && log.ResourceType == (resourceType == "task-book" ? "task_book" : resourceType)
                && log.ResourceId == resourceId.ToString()
                && log.CorrelationId == requestId.ToString("D")
                && log.Result == nameof(AuditResult.Success))
            .OrderByDescending(log => log.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (receipt is null)
            return null;

        var metadata = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            receipt.MetadataJson) ?? new Dictionary<string, string>();
        if (!metadata.TryGetValue("operationId", out var operationIdText)
            || !Guid.TryParse(operationIdText, out var operationId))
            return null;

        var affectedIds = metadata.TryGetValue("affectedIds", out var ids)
            ? ids.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => Guid.TryParse(value, out var parsed) ? parsed : Guid.Empty)
                .Where(value => value != Guid.Empty)
                .ToArray()
            : Array.Empty<Guid>();
        var affectedCount = metadata.TryGetValue("affectedCount", out var countText)
            && int.TryParse(countText, out var count)
            ? count
            : affectedIds.Length;
        var message = metadata.TryGetValue("message", out var storedMessage)
            ? storedMessage
            : resourceType == "task-book" ? "Restored task book." : "Restored calendar.";
        return new CalendarOperationResult(
            operation,
            operationId,
            affectedCount,
            affectedIds,
            Array.Empty<CalendarOperationSample>(),
            message);
    }

    private async Task<CalendarRestorePreviewResponse> BuildPreviewAsync(string type, Guid id, CancellationToken ct)
    {
        return type switch
        {
            "event" => await BuildEventPreviewAsync(id, ct),
            "task" => await BuildTaskPreviewAsync(id, ct),
            "calendar" or "task-book" => await BuildCalendarPreviewAsync(type, id, ct),
            _ => throw new DomainException(02021, "不支持的回收站类型")
        };
    }

    private async Task<CalendarRestorePreviewResponse> BuildEventPreviewAsync(Guid id, CancellationToken ct)
    {
        var evt = await LoadDeletedEventAsync(id, ct);
        var conflicts = await FindEventConflictsAsync(evt, ct);

        return new CalendarRestorePreviewResponse(
            "event",
            evt.Id,
            evt.Title,
            1,
            new[] { Sample(evt) },
            conflicts,
            conflicts.Count == 0);
    }

    private async Task<CalendarRestorePreviewResponse> BuildTaskPreviewAsync(Guid id, CancellationToken ct)
    {
        var task = await LoadDeletedTaskAsync(id, ct);
        var conflicts = await FindTaskConflictsAsync(task, ct);

        return new CalendarRestorePreviewResponse(
            "task",
            task.Id,
            task.Title,
            1,
            new[] { Sample(task) },
            conflicts,
            conflicts.Count == 0);
    }

    private async Task<CalendarRestorePreviewResponse> BuildCalendarPreviewAsync(string type, Guid id, CancellationToken ct)
    {
        var calendar = await LoadDeletedCalendarAsync(type, id, ct);
        var samples = await BuildBookRestoreSamplesAsync(calendar, 5, ct);
        var restoreCount = await CountBookRestoreAsync(calendar, ct) + 1;

        return new CalendarRestorePreviewResponse(
            calendar.Kind == "task" ? "task-book" : "calendar",
            calendar.Id,
            calendar.Name,
            restoreCount,
            samples,
            Array.Empty<CalendarRestoreConflict>(),
            true);
    }

    private Task<CalendarOperationResult> RestoreEventAsync(
        Guid id,
        bool restoreAsCopy,
        string operation,
        Guid operationId,
        DateTimeOffset now,
        DateTimeOffset? expectedDeletedAt,
        Guid? requestId,
        CancellationToken ct)
    {
        // 与任务恢复同一个道理（工单 #17 / F1）：恢复日程会把它重新加进所属**日历**的活跃成员集合，
        // 必须与「整本删除该日历」互斥（删除方会先取该日历的簿锁）。日程所属日历不会变，故锁集合可先无锁读出。
        return RestoreEventLockedAsync(
            id, restoreAsCopy, operation, operationId, now, expectedDeletedAt, requestId, ct);
    }

    private async Task<CalendarOperationResult> RestoreEventLockedAsync(
        Guid id,
        bool restoreAsCopy,
        string operation,
        Guid operationId,
        DateTimeOffset now,
        DateTimeOffset? expectedDeletedAt,
        Guid? requestId,
        CancellationToken ct)
    {
        var calendarId = await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Where(e => e.Id == id && e.Calendar.UserId == UserId)
            .Select(e => (Guid?)e.CalendarId)
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException(02004, "日程不存在");

        return await TaskRowLock.WithCalendarLockAsync(
            _db,
            calendarId,
            async () =>
            {
                var evt = await LoadDeletedEventAsync(id, ct);
                EnsureExpectedDeletedAt(evt.DeletedAt, expectedDeletedAt, "日程");
                EnsureParentBookActive(evt.Calendar);

                if (restoreAsCopy)
                {
                    evt.Uid = $"{Guid.NewGuid()}@pim";
                    evt.SourceUid = null;
                }

                ClearDelete(evt, now);
                var result = new CalendarOperationResult(
                    operation,
                    operationId,
                    1,
                    new[] { evt.Id },
                    new[] { Sample(evt) },
                    "Restored event.");
                EnqueueRestoreReceipt(operation, "event", id, operationId, result, requestId);
                // 同一请求的业务状态和幂等回执在资源锁内一并提交。
                await _db.SaveChangesAsync(ct);

                return result;
            },
            ct);
    }

    private Task<CalendarOperationResult> RestoreTaskAsync(
        Guid id,
        bool restoreAsCopy,
        string operation,
        Guid operationId,
        DateTimeOffset now,
        DateTimeOffset? expectedDeletedAt,
        Guid? requestId,
        CancellationToken ct)
    {
        // 工单 #17 / F1：恢复任务会把它重新加进所属任务簿的**活跃成员集合**，
        // 必须与「整本删除该簿」互斥，否则「先校验父簿有效 → 删除方提交 → 再清删除标记」
        // 会把任务恢复进一本已被删除的簿。
        //
        // 实现：先无锁读出候选所属簿 id（**只用于决定第一轮锁集合**），再按全局锁序取「簿锁 ∪ 任务锁」，
        // **在锁内**重新加载任务并复核「任务此刻的所属簿 == 已锁住的簿」；不一致说明这段间隙里任务被
        // 恢复→迁走→再删除（软删任务在「先被恢复」之后是可以被迁走的），此时释放事务、按新值重算锁集合后重试。
        // 锁内再校验父簿有效性，并在锁内落库。
        // 锁内校验失败时抛的仍是既有的 02023「请先恢复所属本」（与用户晚一步操作时的表现一致，
        // 不新增产品语义）。
        return RestoreTaskLockedAsync(
            id, restoreAsCopy, operation, operationId, now, expectedDeletedAt, requestId, ct);
    }

    private async Task<CalendarOperationResult> RestoreTaskLockedAsync(
        Guid id,
        bool restoreAsCopy,
        string operation,
        Guid operationId,
        DateTimeOffset now,
        DateTimeOffset? expectedDeletedAt,
        Guid? requestId,
        CancellationToken ct)
    {
        // 锁集合必须覆盖「任务实际所属的那本簿」，而这个 id 只能在锁内确定，因此这里做**有界重试**：
        // 先无锁读出候选簿 → 按锁序取「任务 ∪ 该簿」→ 锁内复核任务此刻的所属簿是否正是锁住的那本；
        // 不一致（例如这段间隙里任务被恢复→迁到别的簿→又被删）说明锁集合已过时，释放事务后按新值重来。
        // 不能在持有任务锁之后再补取簿锁：那会打破「先簿后任务」的全局锁序，可能与整本删除形成等待环。
        for (var attempt = 0; attempt < RestoreLockAttempts; attempt++)
        {
            var bookId = await _db.Set<TaskEntity>()
                .IgnoreQueryFilters()
                .Where(t => t.Id == id && t.UserId == UserId)
                .Select(t => t.CalendarId)
                .FirstOrDefaultAsync(ct);

            // ⚠️ stale 必须**和执行结果一起**从委托里返回，不能写成外层可变标志：
            // 执行策略可能在瞬时故障后重放整个委托，外层标志会把上一轮尝试的结论带进下一轮，
            // 造成「这一轮其实恢复成功、却因陈旧标志丢弃成功结果，最后报一个不相干的错」。
            var outcome = await TaskRowLock.WithTaskAndCalendarLocksAsync(
                _db,
                new[] { id },
                bookId,
                async () =>
                {
                    var task = await LoadDeletedTaskAsync(id, ct);
                    EnsureExpectedDeletedAt(task.DeletedAt, expectedDeletedAt, "任务");
                    if (task.CalendarId != bookId)
                        return new RestoreOutcome(null, Stale: true);

                    if (task.Calendar is not null)
                        EnsureParentBookActive(task.Calendar);

                    if (restoreAsCopy)
                        task.Uid = $"{Guid.NewGuid()}@pim";

                    ClearDelete(task, now);
                    var result = new CalendarOperationResult(
                        operation,
                        operationId,
                        1,
                        new[] { task.Id },
                        new[] { Sample(task) },
                        "Restored task.");
                    EnqueueRestoreReceipt(operation, "task", id, operationId, result, requestId);
                    // 在锁内一并提交任务恢复和幂等回执。
                    await _db.SaveChangesAsync(ct);

                    return new RestoreOutcome(result, Stale: false);
                },
                ct);

            if (!outcome.Stale)
                return outcome.Result!;
        }

        // 连续 N 次都撞上「锁集合过时」：说明该任务正在被其它并发写反复搬动，按既有语义报冲突（02020）。
        throw new DomainException(02020, "恢复存在冲突");
    }

    /// <summary>恢复任务时「锁定所属簿 → 复核」的重试上限。</summary>
    private const int RestoreLockAttempts = 3;

    /// <summary>
    /// 单次恢复尝试的结果：<c>Stale</c> 表示「锁内发现任务实际所属簿与已锁住的簿不一致」（锁集合已过时），
    /// 需要释放事务后按新值重算锁集合；它与结果一起返回，避免用外层可变标志跨执行策略重放。
    /// </summary>
    private sealed record RestoreOutcome(CalendarOperationResult? Result, bool Stale);

    private async Task<CalendarOperationResult> RestoreCalendarAsync(
        string type,
        Guid id,
        string operation,
        Guid operationId,
        DateTimeOffset now,
        DateTimeOffset? expectedDeletedAt,
        Guid? requestId,
        CancellationToken ct)
        => await TaskRowLock.WithCalendarLockAsync(
            _db,
            id,
            () => RestoreCalendarLockedAsync(
                type, id, operation, operationId, now, expectedDeletedAt, requestId, ct),
            ct);

    private async Task<CalendarOperationResult> RestoreCalendarLockedAsync(
        string type,
        Guid id,
        string operation,
        Guid operationId,
        DateTimeOffset now,
        DateTimeOffset? expectedDeletedAt,
        Guid? requestId,
        CancellationToken ct)
    {
        var calendar = await LoadDeletedCalendarAsync(type, id, ct);
        EnsureExpectedDeletedAt(calendar.DeletedAt, expectedDeletedAt, "日历");
        var deletedOperationId = DeleteGroupId(calendar.DeletedByOperationId);
        var samples = await BuildBookRestoreSamplesAsync(calendar, 5, ct);
        var affectedIds = new List<Guid> { calendar.Id };

        ClearDelete(calendar, now);

        // #309 需求 6：随 Outlook 删除而进回收站的日历，恢复后转为 PIM 本地日历——
        // 它与 Outlook 已脱钩（绑定行已删除），恢复出来就是可编辑/可删除的本地数据。
        // 这里把 Source 改回 manual 以免后续逻辑继续把它当作外部来源。
        var outlivedBinding = await _db.Set<OutlookCalendarBindingEntity>()
            .AnyAsync(b => b.PimCalendarId == calendar.Id, ct);
        if (!outlivedBinding && calendar.Source.StartsWith("outlook", StringComparison.OrdinalIgnoreCase))
        {
            calendar.Source = "manual";
        }

        if (deletedOperationId.HasValue)
        {
            if (calendar.Kind == "task")
            {
                var tasks = await _db.Set<TaskEntity>()
                    .IgnoreQueryFilters()
                    .Where(t => t.UserId == UserId
                        && t.CalendarId == calendar.Id
                        && t.DeletedAt != null
                        && t.DeletedByOperationId == deletedOperationId)
                    .ToListAsync(ct);

                foreach (var task in tasks)
                {
                    ClearDelete(task, now);
                    affectedIds.Add(task.Id);
                }
            }
            else
            {
                var events = await _db.Set<EventEntity>()
                    .IgnoreQueryFilters()
                    .Include(e => e.Calendar)
                    .Where(e => e.CalendarId == calendar.Id
                        && e.Calendar.UserId == UserId
                        && e.DeletedAt != null
                        && e.DeletedByOperationId == deletedOperationId)
                    .ToListAsync(ct);

                foreach (var evt in events)
                {
                    // #309 需求 6：随 Outlook 删除的日程恢复后是本地数据，必须同时脱离
                    // Outlook 来源语义——否则「Outlook 来源」仍会触发外部来源的确认等级、
                    // 附件走 Graph 下载分支、数据体检把它计为外部数据等行为。
                    if (string.Equals(evt.DeletedByOperationKind, OutlookCalendarSyncService.MirrorDeleteOperationKind, StringComparison.Ordinal))
                    {
                        evt.Source = "manual";
                    }

                    ClearDelete(evt, now);
                    affectedIds.Add(evt.Id);
                }
            }
        }

        var result = new CalendarOperationResult(
            operation,
            operationId,
            affectedIds.Count,
            affectedIds,
            samples,
            type == "task-book" ? "Restored task book." : "Restored calendar.");
        EnqueueRestoreReceipt(operation, type, id, operationId, result, requestId);
        await _db.SaveChangesAsync(ct);
        return result;
    }

    private void EnqueueRestoreReceipt(
        string operation,
        string type,
        Guid resourceId,
        Guid operationId,
        CalendarOperationResult result,
        Guid? requestId)
        => _audit.EnqueueSuccess(
            UserId,
            operation,
            type == "task-book" ? "task_book" : type,
            resourceId,
            Metadata(operationId, type, result, requestId.HasValue),
            requestId);

    private async Task<EventEntity> LoadDeletedEventAsync(Guid id, CancellationToken ct, Guid? purgeCalendarId = null)
    {
        var events = _db.Set<EventEntity>();
        if (purgeCalendarId is { } calendarId && _db.Database.IsNpgsql())
        {
            var locked = await events.FromSqlInterpolated($"""
                SELECT e.* FROM events AS e
                WHERE e.id = {id} AND e.calendar_id = {calendarId} AND e.deleted_at IS NOT NULL
                    AND EXISTS (SELECT 1 FROM calendars AS c
                        WHERE c.id = e.calendar_id AND c.user_id = {UserId})
                FOR UPDATE OF e
                """).IgnoreQueryFilters().ToListAsync(ct);
            return locked.SingleOrDefault() ?? throw new DomainException(02001, "日程不存在");
        }

        return await events
            .IgnoreQueryFilters()
            .Include(e => e.Calendar)
            .FirstOrDefaultAsync(e => e.Id == id && e.DeletedAt != null && e.Calendar.UserId == UserId, ct)
            ?? throw new DomainException(02001, "日程不存在");
    }

    private async Task<TaskEntity> LoadDeletedTaskAsync(Guid id, CancellationToken ct)
        => await _db.Set<TaskEntity>()
            .IgnoreQueryFilters()
            .Include(t => t.Calendar)
            .FirstOrDefaultAsync(t => t.Id == id && t.DeletedAt != null && t.UserId == UserId, ct)
            ?? throw new DomainException(02004, "任务不存在");

    private async Task<CalendarEntity> LoadDeletedCalendarAsync(
        string type, Guid id, CancellationToken ct, bool lockForPurge = false)
    {
        var calendars = _db.Set<CalendarEntity>();
        var query = lockForPurge && _db.Database.IsNpgsql()
            ? calendars.FromSqlInterpolated($"""
                SELECT * FROM calendars
                WHERE id = {id} AND user_id = {UserId} AND deleted_at IS NOT NULL
                FOR UPDATE
                """)
            : calendars.Where(c => c.Id == id && c.DeletedAt != null && c.UserId == UserId);
        var calendar = await query.IgnoreQueryFilters().FirstOrDefaultAsync(ct)
            ?? throw new DomainException(02002, "日历不存在");

        if (type == "task-book" && calendar.Kind != "task")
            throw new DomainException(02002, "日历不存在");
        if (type == "calendar" && calendar.Kind == "task")
            throw new DomainException(02002, "日历不存在");

        return calendar;
    }

    private async Task<IReadOnlyList<CalendarRestoreConflict>> FindEventConflictsAsync(EventEntity deleted, CancellationToken ct)
    {
        var conflicts = await _db.Set<EventEntity>()
            .Include(e => e.Calendar)
            .Where(e => e.Calendar.UserId == UserId
                && e.Id != deleted.Id
                && (e.Uid == deleted.Uid
                    || (deleted.SourceUid != null && e.SourceUid == deleted.SourceUid)
                    || (e.Title == deleted.Title && e.DtStart == deleted.DtStart && e.DtEnd == deleted.DtEnd)))
            .ToListAsync(ct);

        return conflicts
            .Select(e => new CalendarRestoreConflict(
                deleted.Id,
                "event",
                e.Id,
                "event",
                EventConflictReason(deleted, e),
                e.Title))
            .ToList();
    }

    private async Task<IReadOnlyList<CalendarRestoreConflict>> FindTaskConflictsAsync(TaskEntity deleted, CancellationToken ct)
    {
        var conflicts = await _db.Set<TaskEntity>()
            .Where(t => t.UserId == UserId
                && t.Id != deleted.Id
                && t.Title == deleted.Title
                && t.Due == deleted.Due
                && t.DtStart == deleted.DtStart)
            .ToListAsync(ct);

        return conflicts
            .Select(t => new CalendarRestoreConflict(
                deleted.Id,
                "task",
                t.Id,
                "task",
                "same-title-time",
                t.Title))
            .ToList();
    }

    private async Task<IReadOnlyList<CalendarOperationSample>> BuildBookRestoreSamplesAsync(
        CalendarEntity calendar,
        int take,
        CancellationToken ct)
    {
        if (DeleteGroupId(calendar.DeletedByOperationId) is null)
            return Array.Empty<CalendarOperationSample>();

        if (calendar.Kind == "task")
        {
            return await _db.Set<TaskEntity>()
                .IgnoreQueryFilters()
                .Include(t => t.Calendar)
                .Where(t => t.UserId == UserId
                    && t.CalendarId == calendar.Id
                    && t.DeletedAt != null
                    && t.DeletedByOperationId == calendar.DeletedByOperationId)
                .OrderBy(t => t.Title)
                .Take(take)
                .Select(t => new CalendarOperationSample(
                    t.Id,
                    "task",
                    t.Title,
                    t.DtStart,
                    t.PlannedEnd ?? t.Due,
                    calendar.Name))
                .ToListAsync(ct);
        }

        return await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Include(e => e.Calendar)
            .Where(e => e.CalendarId == calendar.Id
                && e.Calendar.UserId == UserId
                && e.DeletedAt != null
                && e.DeletedByOperationId == calendar.DeletedByOperationId)
            .OrderBy(e => e.DtStart)
            .Take(take)
            .Select(e => new CalendarOperationSample(
                e.Id,
                "event",
                e.Title,
                e.DtStart,
                e.DtEnd,
                calendar.Name))
            .ToListAsync(ct);
    }

    private async Task<int> CountBookRestoreAsync(CalendarEntity calendar, CancellationToken ct)
    {
        if (DeleteGroupId(calendar.DeletedByOperationId) is null)
            return 0;

        if (calendar.Kind == "task")
        {
            return await _db.Set<TaskEntity>()
                .IgnoreQueryFilters()
                .CountAsync(t => t.UserId == UserId
                    && t.CalendarId == calendar.Id
                    && t.DeletedAt != null
                    && t.DeletedByOperationId == calendar.DeletedByOperationId, ct);
        }

        return await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .CountAsync(e => e.CalendarId == calendar.Id
                && e.Calendar.UserId == UserId
                && e.DeletedAt != null
                && e.DeletedByOperationId == calendar.DeletedByOperationId, ct);
    }

    private static string NormalizeListType(string? type)
        => string.IsNullOrWhiteSpace(type) ? "all" : type.Trim().ToLowerInvariant();

    private static string NormalizeType(string type)
    {
        var normalized = type.Trim().ToLowerInvariant();
        return normalized switch
        {
            "calendar" or "calendar-book" => "calendar",
            "task-book" => "task-book",
            "event" => "event",
            "task" => "task",
            _ => throw new DomainException(02021, "不支持的回收站类型")
        };
    }

    private static void ClearDelete(CalendarEntity calendar, DateTimeOffset now)
    {
        calendar.DeletedAt = null;
        calendar.DeletedByOperationId = null;
        calendar.DeletedByOperationKind = null;
        calendar.UpdatedAt = now;
    }

    private static void ClearDelete(EventEntity evt, DateTimeOffset now)
    {
        evt.DeletedAt = null;
        evt.DeletedByOperationId = null;
        evt.DeletedByOperationKind = null;
        evt.UpdatedAt = now;
    }

    private static void ClearDelete(TaskEntity task, DateTimeOffset now)
    {
        task.DeletedAt = null;
        task.DeletedByOperationId = null;
        task.DeletedByOperationKind = null;
        task.UpdatedAt = now;
    }

    private static CalendarOperationSample Sample(EventEntity evt)
        => new(evt.Id, "event", evt.Title, evt.DtStart, evt.DtEnd, evt.Calendar.Name);

    private static CalendarOperationSample Sample(TaskEntity task)
        => new(task.Id, "task", task.Title, task.DtStart, task.PlannedEnd ?? task.Due, task.Calendar?.Name);

    private static string EventConflictReason(EventEntity deleted, EventEntity active)
    {
        if (active.Uid == deleted.Uid)
            return "same-uid";
        if (deleted.SourceUid != null && active.SourceUid == deleted.SourceUid)
            return "same-source-uid";
        return "same-title-time";
    }

    private static void EnsureParentBookActive(CalendarEntity calendar)
    {
        if (calendar.DeletedAt is not null)
            throw new DomainException(02023, "请先恢复所属本。");
    }

    private static IReadOnlyDictionary<string, string> Metadata(
        Guid operationId,
        string targetType,
        CalendarOperationResult result,
        bool includeReplayData)
    {
        var metadata = new Dictionary<string, string>
        {
            ["operationId"] = operationId.ToString(),
            ["targetType"] = targetType,
            ["affectedCount"] = result.AffectedCount.ToString()
        };
        if (includeReplayData)
        {
            metadata["affectedIds"] = string.Join(",", result.AffectedIds);
            metadata["message"] = result.Message;
        }

        return metadata;
    }

    /// <summary>
    /// Permanently deletes one soft-deleted calendar-domain item owned by the current user.
    /// This is the unified recycle-bin path; the existing restore/GC methods remain the
    /// source of truth for calendar rules.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The delete rows and a durable per-generation purge receipt are committed in the same
    /// <c>SaveChanges</c>. If the process dies after the commit but before the batch operation
    /// receipt is written, a retry with the same <c>operationId</c> finds the item gone and the
    /// receipt present, so it can truthfully report "already purged" instead of reporting the
    /// item as failed. The receipt is keyed by <c>(owner, domain, item, generation)</c>: a
    /// different trash cycle of the same id will not match it.
    /// </para>
    /// <para>
    /// Without a matching receipt, a missing item still fails closed (never a fake success).
    /// </para>
    /// </remarks>
    public async Task<int> PurgeAsync(
        string type,
        Guid id,
        DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
    {
        var normalizedType = NormalizeType(type);
        return normalizedType switch
        {
            "event" => await PurgeEventAsync(id, expectedDeletedAt, ct),
            "task" => await PurgeTaskAsync(id, expectedDeletedAt, ct),
            "calendar" or "task-book" => await PurgeCalendarAsync(normalizedType, id, expectedDeletedAt, ct),
            _ => throw new DomainException(02021, "不支持的回收站类型")
        };
    }

    private async Task<int> PurgeEventAsync(
        Guid id,
        DateTimeOffset? expectedDeletedAt,
        CancellationToken ct)
    {
        var calendarId = await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Where(e => e.Id == id && e.Calendar.UserId == UserId)
            .Select(e => (Guid?)e.CalendarId)
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException(02001, "日程不存在");

        return await TaskRowLock.WithCalendarLockAsync(
            _db,
            calendarId,
            async () =>
            {
                var evt = await LoadDeletedEventAsync(id, ct, purgeCalendarId: calendarId);
                EnsureExpectedDeletedAt(evt.DeletedAt, expectedDeletedAt, "日程");
                await EnsureSeriesReferencesInScopeAsync([id], ct);
                _db.Set<EventEntity>().Remove(evt);
                await WritePurgeReceiptsAsync(
                    [(RecycleBinPurgeDomains.Calendar, id, evt.DeletedAt, evt.Title)], ct);
                await _db.SaveChangesAsync(ct);
                await _audit.RecordSuccessAsync(
                    UserId,
                    "calendar.recycle_bin.purge",
                    "calendar_event",
                    id,
                    Metadata(Guid.NewGuid(), "event", new CalendarOperationResult(
                        "calendar.recycle_bin.purge", Guid.Empty, 1, [id], [], "Purged event."),
                        includeReplayData: false),
                    ct);
                return 1;
            },
            ct);
    }

    private async Task<int> PurgeTaskAsync(
        Guid id,
        DateTimeOffset? expectedDeletedAt,
        CancellationToken ct)
    {
        var target = await _db.Set<TaskEntity>()
            .IgnoreQueryFilters()
            .Where(t => t.Id == id && t.UserId == UserId)
            .Select(t => new { t.CalendarId })
            .FirstOrDefaultAsync(ct);
        if (target is null) throw new DomainException(02004, "任务不存在");
        var bookId = target.CalendarId;

        return await TaskRowLock.WithTaskAndCalendarLocksAsync(
            _db,
            new[] { id },
            bookId,
            async () =>
            {
                var task = await LoadDeletedTaskAsync(id, ct);
                EnsureExpectedDeletedAt(task.DeletedAt, expectedDeletedAt, "任务");
                _db.Set<TaskEntity>().Remove(task);
                await WritePurgeReceiptsAsync(
                    [(RecycleBinPurgeDomains.Task, id, task.DeletedAt, task.Title)], ct);
                await _db.SaveChangesAsync(ct);
                await _audit.RecordSuccessAsync(
                    UserId,
                    "calendar.recycle_bin.purge",
                    "calendar_task",
                    id,
                    Metadata(Guid.NewGuid(), "task", new CalendarOperationResult(
                        "calendar.recycle_bin.purge", Guid.Empty, 1, [id], [], "Purged task."),
                        includeReplayData: false),
                    ct);
                return 1;
            },
            ct);
    }

    private async Task<int> PurgeCalendarAsync(
        string type,
        Guid id,
        DateTimeOffset? expectedDeletedAt,
        CancellationToken ct)
        => await TaskRowLock.WithCalendarLockAsync(
            _db,
            id,
            async () =>
            {
                // 先锁父行，与新成员外键检查的 FOR KEY SHARE 互斥。部分写入路径不取簿咨询锁，
                // 因此也锁住现有成员，检查所有删除组。只查询同组日程会漏掉外键级联删除的独立项。
                var calendar = await LoadDeletedCalendarAsync(type, id, ct, lockForPurge: true);
                var bookLabel = type == "task-book" ? "任务本" : "日历本";
                EnsureExpectedDeletedAt(calendar.DeletedAt, expectedDeletedAt, bookLabel);
                var postgres = _db.Database.IsNpgsql();
                var eventRows = _db.Set<EventEntity>();
                var events = await (postgres
                    ? eventRows.FromSqlInterpolated($"SELECT * FROM events WHERE calendar_id = {id} ORDER BY id FOR UPDATE")
                    : eventRows.Where(e => e.CalendarId == id))
                    .IgnoreQueryFilters().ToListAsync(ct);
                var taskRows = _db.Set<TaskEntity>();
                var tasks = await (postgres
                    ? taskRows.FromSqlInterpolated($"""
                        SELECT * FROM tasks
                        WHERE calendar_id = {id} AND user_id = {calendar.UserId}
                        ORDER BY id FOR UPDATE
                        """)
                    : taskRows.Where(t => t.CalendarId == id && t.UserId == calendar.UserId))
                    .IgnoreQueryFilters().ToListAsync(ct);
                if (await taskRows.IgnoreQueryFilters().AnyAsync(
                        t => t.CalendarId == id && t.UserId != calendar.UserId, ct))
                    throw new DomainException(40901, $"{bookLabel}中存在归属异常的任务，无法安全清理整本。");
                if (events.Any(e => e.DeletedAt is null) || tasks.Any(t => t.DeletedAt is null))
                    throw new DomainException(40901, $"该{bookLabel}仍有未删除内容，请先恢复并处理后重试永久清理");
                var group = DeleteGroupId(calendar.DeletedByOperationId);
                EnsurePurgeGroup(group, events.Select(e => e.DeletedByOperationId), "日程");
                EnsurePurgeGroup(group, tasks.Select(t => t.DeletedByOperationId), "任务");
                await EnsureSeriesReferencesInScopeAsync(events.Select(e => e.Id).ToArray(), ct);
                // Outlook 重新发现来源日历时可能将绑定迁至新本，锁内确认绑定仍指向待删本。
                var bindingRows = _db.Set<OutlookCalendarBindingEntity>();
                var bindings = await (postgres
                    ? bindingRows.FromSqlInterpolated($"SELECT * FROM outlook_calendar_bindings WHERE pim_calendar_id = {id} FOR UPDATE")
                    : bindingRows.Where(binding => binding.PimCalendarId == id))
                    .ToListAsync(ct);
                _db.Set<EventEntity>().RemoveRange(events);
                _db.Set<TaskEntity>().RemoveRange(tasks);
                _db.Set<OutlookCalendarBindingEntity>().RemoveRange(bindings);
                _db.Set<CalendarEntity>().Remove(calendar);
                // Cascaded children get their own receipts in the same commit. A batch that
                // also listed one of them (or a retry after a crash) can then prove that the
                // child disappeared because this purge removed it, not because it never existed.
                await WritePurgeReceiptsAsync(
                    events
                        .Select(evt => (
                            RecycleBinPurgeDomains.Calendar, evt.Id, evt.DeletedAt, evt.Title))
                        .Concat(tasks.Select(task => (
                            RecycleBinPurgeDomains.Task, task.Id, task.DeletedAt, task.Title)))
                        .Append((
                            type == "task-book"
                                ? RecycleBinPurgeDomains.Task
                                : RecycleBinPurgeDomains.Calendar,
                            id,
                            calendar.DeletedAt,
                            calendar.Name))
                        .ToArray(),
                    ct);
                // 影响范围按回收项计数，与逐项回执一致。Outlook 绑定是清理本时解除的外键。
                var affected = 1 + events.Count + tasks.Count;
                await _db.SaveChangesAsync(ct);
                await _audit.RecordSuccessAsync(
                    UserId,
                    "calendar.recycle_bin.purge",
                    type == "task-book" ? "task_book" : "calendar_book",
                    id,
                    Metadata(Guid.NewGuid(), type, new CalendarOperationResult(
                        "calendar.recycle_bin.purge", Guid.Empty, affected,
                        [id, .. events.Select(evt => evt.Id), .. tasks.Select(task => task.Id)],
                        [], type == "task-book" ? "Purged task book." : "Purged calendar."),
                        includeReplayData: false),
                    ct);
                return affected;
            },
            ct);

    private async Task EnsureSeriesReferencesInScopeAsync(Guid[] eventIds, CancellationToken ct)
    {
        if (eventIds.Length == 0) return;

        // 目标行已持有 FOR UPDATE，阻止并发外键检查取得 FOR KEY SHARE。另起查询才能看见
        // 等锁期间提交的例外。SET NULL 也会改写已回收、跨本或旧标记异常的行，故只按实际外键判断。
        var dependent = await _db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.SeriesMasterId.HasValue && eventIds.Contains(e.SeriesMasterId.Value)
                && !eventIds.Contains(e.Id))
            .OrderBy(e => e.DeletedAt != null)
            .Select(e => new { Recycled = e.DeletedAt != null })
            .FirstOrDefaultAsync(ct);
        if (dependent is null) return;

        throw new DomainException(40901, dependent.Recycled
            ? "系列主日程仍关联其他回收项，请先在回收站单独永久删除例外日程，再清理主日程。"
            : "系列主日程仍关联未回收的例外日程，请先处理这些例外日程，再清理主日程。");
    }

    private static void EnsurePurgeGroup(Guid? bookGroup, IEnumerable<Guid?> members, string itemLabel)
    {
        // 空本没有级联范围，即使历史记录缺少删除组也能单独清理。
        foreach (var member in members)
        {
            if (bookGroup is null || DeleteGroupId(member) is null)
                throw new DomainException(40901, $"无法确认{itemLabel}与所属本的删除组，请先在回收站单独处理这些{itemLabel}。");
            if (member != bookGroup)
                throw new DomainException(40901, $"该本包含其他删除组的{itemLabel}，请先在回收站单独处理这些{itemLabel}，再清理整本。");
        }
    }

    private static void EnsureExpectedDeletedAt(
        DateTimeOffset? actual,
        DateTimeOffset? expected,
        string label)
    {
        if (expected.HasValue && actual != expected)
            throw new DomainException(40901, $"{label}状态已变化，请刷新回收站后重试");
    }

    /// <summary>
    /// Adds completed per-generation receipts for rows this purge is deleting, in the same
    /// <c>SaveChanges</c> as the deletion. Existing receipts are left untouched so a retried
    /// purge cannot violate the (owner, domain, item, generation) unique key.
    /// </summary>
    private async Task WritePurgeReceiptsAsync(
        IReadOnlyList<(string Domain, Guid Id, DateTimeOffset? DeletedAt, string Title)> items,
        CancellationToken ct)
    {
        var planned = items
            .Where(item => item.DeletedAt is not null)
            .Select(item => (
                item.Domain,
                item.Id,
                Generation: RecycleBinPurgeGenerations.FromDeletedAt(item.DeletedAt!.Value),
                DeletedAt: item.DeletedAt!.Value,
                item.Title))
            .DistinctBy(item => (item.Domain, item.Id, item.Generation))
            .ToArray();
        if (planned.Length == 0) return;

        var itemIds = planned.Select(item => item.Id).Distinct().ToArray();
        var existing = await _db.RecycleBinPurgeIntents
            .Where(row => row.UserId == UserId
                && itemIds.Contains(row.ItemId))
            .Select(row => new { row.Domain, row.ItemId, row.Generation })
            .ToListAsync(ct);
        var known = existing
            .Select(row => (row.Domain, row.ItemId, row.Generation))
            .ToHashSet();

        var now = DateTimeOffset.UtcNow;
        foreach (var receipt in planned)
        {
            if (!known.Add((receipt.Domain, receipt.Id, receipt.Generation))) continue;
            _db.RecycleBinPurgeIntents.Add(new RecycleBinPurgeIntentEntity
            {
                UserId = UserId,
                Domain = receipt.Domain,
                ItemId = receipt.Id,
                Generation = receipt.Generation,
                ExpectedDeletedAt = receipt.DeletedAt,
                Title = receipt.Title.Length > 500 ? receipt.Title[..500] : receipt.Title,
                Phase = RecycleBinPurgePhases.Completed,
                LeaseToken = null,
                LeaseExpiresAt = null,
                AttemptCount = 1,
                CreatedAt = now,
                UpdatedAt = now,
                CompletedAt = now
            });
        }
    }

    /// <summary>
    /// GC：清理超过保留期的软删数据。默认仅统计；当 <paramref name="executeDelete"/> 为 true 时执行物理删除。
    /// 建议通过 Hangfire 定时任务调用 executeDelete:true，或由运维脚本确认后启用。
    /// </summary>
    public async Task<int> PurgeExpiredSoftDeletedAsync(TimeSpan? retention = null, bool executeDelete = false, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow - (retention ?? DefaultRetention);
        var expiredCalendars = await _db.Set<CalendarEntity>().IgnoreQueryFilters()
            .Where(c => c.UserId == UserId && c.DeletedAt != null && c.DeletedAt < cutoff)
            .ToListAsync(ct);
        var expiredEvents = await _db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.Calendar.UserId == UserId && e.DeletedAt != null && e.DeletedAt < cutoff)
            .ToListAsync(ct);
        var expiredTasks = await _db.Set<TaskEntity>().IgnoreQueryFilters()
            .Where(t => t.UserId == UserId && t.DeletedAt != null && t.DeletedAt < cutoff)
            .ToListAsync(ct);
        var expiredCalendarIds = expiredCalendars.Select(c => c.Id).ToArray();
        var expiredBindings = expiredCalendarIds.Length == 0
            ? new List<OutlookCalendarBindingEntity>()
            : await _db.Set<OutlookCalendarBindingEntity>()
                .Where(binding => expiredCalendarIds.Contains(binding.PimCalendarId))
                .ToListAsync(ct);
        var count = expiredCalendars.Count + expiredEvents.Count + expiredTasks.Count;
        if (executeDelete && count > 0)
        {
            _db.RemoveRange(expiredBindings);
            _db.RemoveRange(expiredEvents);
            _db.RemoveRange(expiredTasks);
            _db.RemoveRange(expiredCalendars);
            await _db.SaveChangesAsync(ct);
        }
        return count;
    }

    /// <summary>仅统计过期条数，不删除（兼容旧调用）。</summary>
    public Task<int> CountExpiredSoftDeletedAsync(TimeSpan? retention = null, CancellationToken ct = default)
        => PurgeExpiredSoftDeletedAsync(retention, executeDelete: false, ct);
}
