using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notifications;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

public class CalendarService
{
    private static readonly JsonSerializerOptions WriteResultJsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>工单 03 D1.1：任务状态集合外的值一律明确拒绝（400 + ApiResponse 包络）。</summary>
    internal const int InvalidTaskStatusErrorCode = 02057;
    internal const int InvalidTaskUpdateErrorCode = 02061;
    internal const int InvalidTaskQueryErrorCode = 02062;

    private readonly PimDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly RecurrenceService _recurrence;
    private readonly EventAttachmentService _attachments;
    private readonly TimeProvider _timeProvider;
    private readonly CalendarAuditWriter? _audit;
    private readonly ILogger<CalendarService>? _logger;
    private readonly NotificationEventWriter? _notificationEvents;

    public CalendarService(PimDbContext db, ICurrentUserService currentUser, RecurrenceService recurrence)
        : this(db, currentUser, recurrence, new EventAttachmentService(db), TimeProvider.System, null)
    {
    }

    public CalendarService(
        PimDbContext db,
        ICurrentUserService currentUser,
        RecurrenceService recurrence,
        EventAttachmentService attachments,
        TimeProvider? timeProvider = null,
        CalendarAuditWriter? audit = null,
        ILogger<CalendarService>? logger = null,
        NotificationEventWriter? notificationEvents = null)
    {
        _db = db;
        _currentUser = currentUser;
        _recurrence = recurrence;
        _attachments = attachments;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _audit = audit;
        _logger = logger;
        _notificationEvents = notificationEvents;
    }

    private Guid UserId => _currentUser.UserId ?? throw new DomainException(01002, "未登录");

    // --- Calendars ---
    public async Task<List<CalendarResponse>> GetCalendarsAsync(string? kind, CancellationToken ct)
    {
        var calendarsQuery = _db.Set<CalendarEntity>()
            .Where(c => c.UserId == UserId);

        if (kind is not null)
            calendarsQuery = calendarsQuery.Where(c => c.Kind == kind);

        var query =
            from calendar in calendarsQuery
            join binding in _db.Set<OutlookCalendarBindingEntity>()
                on calendar.Id equals binding.PimCalendarId into bindingGroup
            from binding in bindingGroup.DefaultIfEmpty()
            select new CalendarResponse(
                calendar.Id, calendar.Name, calendar.Color, calendar.Kind,
                calendar.IsDefault, calendar.Events.Count, calendar.Source,
                binding == null ? null : binding.Id,
                binding == null || binding.CanEdit,
                calendar.DefaultMuted);

        return await query.ToListAsync(ct);
    }

    public async Task<CalendarResponse> CreateCalendarAsync(CreateCalendarRequest request, CancellationToken ct)
    {
        var kind = !string.IsNullOrEmpty(request.Kind) ? request.Kind : "calendar";
        var calendar = new CalendarEntity
        {
            UserId = UserId,
            Name = request.Name,
            Color = request.Color ?? "#3B82F6",
            Kind = kind,
            IsDefault = !await _db.Set<CalendarEntity>().AnyAsync(c => c.UserId == UserId && c.Kind == kind, ct)
        };
        _db.Set<CalendarEntity>().Add(calendar);
        await _db.SaveChangesAsync(ct);
        return new CalendarResponse(
            calendar.Id, calendar.Name, calendar.Color, calendar.Kind, calendar.IsDefault, 0,
            calendar.Source, null, true, calendar.DefaultMuted);
    }

    public async Task<CalendarResponse> UpdateCalendarAsync(Guid id, CreateCalendarRequest request, CancellationToken ct)
    {
        var cal = await _db.Set<CalendarEntity>()
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == UserId, ct)
            ?? throw new DomainException(02002, "日历不存在");
        cal.Name = request.Name;
        if (request.Color is not null) cal.Color = request.Color;
        cal.UpdatedAt = _timeProvider.GetUtcNow();
        await _db.SaveChangesAsync(ct);
        return new CalendarResponse(
            cal.Id, cal.Name, cal.Color, cal.Kind, cal.IsDefault, cal.Events.Count,
            cal.Source, null, true, cal.DefaultMuted);
    }

    public async Task DeleteCalendarAsync(Guid id, CancellationToken ct)
    {
        var cal = await _db.Set<CalendarEntity>()
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == UserId, ct)
            ?? throw new DomainException(02002, "日历不存在");
        cal.DeletedAt = _timeProvider.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// E1.3：把一个日历本下的日程统一设为静音开/关，并把该值记为该本后续同步日程的默认。
    ///
    /// <para>
    /// 两件事一起做：(1) 写 <c>calendars.default_muted</c> —— 该本下「未指定」（<c>is_muted = null</c>）
    /// 的日程生效值取它，后续从 Outlook 同步进来的新日程也是「未指定」，因此自动套用；
    /// (2) 把该本下既有（未删除）日程写成显式值 —— 这就是工单要求的「一次把某个日历本下的日程统一为开或关」。
    /// </para>
    ///
    /// <para>
    /// 只动 PIM 原生列，不触碰 Outlook 侧字段，因此对只读（<c>CanEdit = false</c>）的绑定日历本同样安全。
    /// 回收站里的日程不动（全局软删除过滤器已经把它们排除在查询之外）。
    /// </para>
    /// </summary>
    public async Task<CalendarMutePolicyResponse> SetCalendarMutePolicyAsync(
        Guid calendarId, bool? isMuted, CancellationToken ct)
    {
        // 必填校验放在服务层（端点只做绑定）：缺失字段会被 JSON 绑定成 false，
        // 而这一操作会改掉整个日历本下所有日程，静默当成「不静音」是不可接受的（review I-1）。
        if (isMuted is null)
            throw new DomainException(02009, "isMuted 必填：true 统一静音 / false 统一不静音。");

        var value = isMuted.Value;
        var calendar = await _db.Set<CalendarEntity>()
            .FirstOrDefaultAsync(c => c.Id == calendarId && c.UserId == UserId, ct)
            ?? throw new DomainException(02002, "日历不存在");

        var now = _timeProvider.GetUtcNow();
        calendar.DefaultMuted = value;
        calendar.UpdatedAt = now;

        var affected = await _db.Set<EventEntity>()
            .Where(e => e.CalendarId == calendar.Id)
            .ToListAsync(ct);
        foreach (var entity in affected)
        {
            entity.IsMuted = value;
            // 与单条更新保持一致：批量改了日程就要更新 updated_at（review M-1）
            entity.UpdatedAt = NextEventUpdatedAt(entity);
        }

        await _db.SaveChangesAsync(ct);

        // 批量操作会覆盖单条显式值，留下审计记录（谁、改了什么、影响多少条）（review M-3）。
        //
        // 审计是**尽力而为**：业务数据已经提交，此处再抛异常会让调用方看到「操作失败」，
        // 但库里的数据其实已经改了（独立 review 二轮指出的 Important）。所以这里降级为
        // 一条 warning 日志，绝不因为审计失败而向调用方报告失败。
        if (_audit is not null)
        {
            try
            {
                await _audit.RecordSuccessAsync(
                    UserId, "calendar.mute-policy.set", "calendar", calendar.Id,
                    new Dictionary<string, string>
                    {
                        ["defaultMuted"] = value ? "true" : "false",
                        ["affectedEventCount"] = affected.Count.ToString(),
                    },
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "批量静音策略的审计写入失败（业务已生效）：calendarId={CalendarId}, affected={Affected}",
                    calendar.Id, affected.Count);
            }
        }

        return new CalendarMutePolicyResponse(calendar.Id, value, affected.Count);
    }

    // --- Events ---
    private IQueryable<EventEntity> QueryEventCandidates(DateTimeOffset start, DateTimeOffset end)
    {
        var minValidDate = DateTimeOffset.MinValue.AddYears(100);
        var query = _db.Set<EventEntity>()
            .AsNoTracking()
            .Where(e => e.Calendar.UserId == UserId
                        && (e.IsAllDay || (e.DtStart > minValidDate && e.DtEnd > minValidDate)));

        // A series may start long before the window, and an override can move in or out.
        // Only expansion can decide which occurrences survive both filters.
        var (firstDate, endDate) = EventQueryContract.GetAllDayDateCandidateWindow(start, end);
        return query.Where(e => !string.IsNullOrEmpty(e.RRule) || e.IsException
            || (e.IsAllDay && e.AllDayStartDate != null && e.AllDayEndDateExclusive != null
                ? e.AllDayEndDateExclusive > firstDate && e.AllDayStartDate < endDate
                : e.DtStart < end && e.DtEnd > start));
    }

    public virtual async Task<List<EventResponse>> GetEventsAsync(
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var entities = await QueryEventCandidates(start, end).ToListAsync(ct);
        var expanded = _recurrence.ExpandEventsV2(entities, start, end);
        var seriesVersions = GetSeriesVersions(entities);

        return expanded
            .GroupBy(x => x.OccurrenceId)
            .Select(g => g.First())
            .OrderBy(x => x.OccurrenceStart)
            .Select(item => MapExpandedEvent(item, seriesVersions))
            .ToList();
    }

    // R02: event pages always have a bounded window. Archive-style reads use
    // GetEventEntitiesAsync and must not reintroduce an unbounded recurrence path.
    public async Task<PagedResult<EventResponse>> GetEventsPagedAsync(
        string? search, Guid? calendarId,
        DateTimeOffset start, DateTimeOffset end,
        int page = 1, int pageSize = 20,
        CancellationToken ct = default)
    {
        var range = EventQueryContract.Validate(start, end);
        var pagination = EventQueryContract.ValidatePagination(page, pageSize);
        page = pagination.Page;
        pageSize = pagination.PageSize;
        var query = QueryEventCandidates(start, end);
        if (calendarId.HasValue)
            query = query.Where(e => e.CalendarId == calendarId.Value);
        if (!string.IsNullOrEmpty(search))
        {
            // A renamed override can match independently of the master, or hide a match.
            var matchingMasters = query.Where(e => e.IsException && e.Title.Contains(search))
                .Select(e => e.SeriesMasterId);
            query = query.Where(e => e.IsException || e.Title.Contains(search) || matchingMasters.Contains(e.Id));
        }

        var entities = await query.ToListAsync(ct);

        var expanded = _recurrence.ExpandEventsV2(entities, range.Start, range.End);

        var distinct = expanded
            .Where(x => string.IsNullOrEmpty(search) || x.Entity.Title.Contains(search, StringComparison.Ordinal))
            .GroupBy(x => x.OccurrenceId)
            .Select(g => g.First())
            .ToList();

        var totalCount = distinct.Count;
        var totalPages = (int)Math.Ceiling(totalCount / (double)pageSize);
        if (page > totalPages)
            return new PagedResult<EventResponse>([], page, pageSize, totalCount, totalPages);
        var seriesVersions = GetSeriesVersions(entities);

        var items = distinct
            .OrderBy(x => x.OccurrenceStart)
            .ThenBy(x => x.OccurrenceId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(item => MapExpandedEvent(item, seriesVersions))
            .ToList();

        return new PagedResult<EventResponse>(items, page, pageSize, totalCount, totalPages);
    }

    private static Dictionary<Guid, DateTimeOffset> GetSeriesVersions(IEnumerable<EventEntity> entities)
        => entities
            .Where(entity => entity.IsSeriesMaster || !string.IsNullOrWhiteSpace(entity.RRule))
            .ToDictionary(entity => entity.Id, entity => entity.UpdatedAt);

    private static EventResponse MapExpandedEvent(
        ExpandedEvent expanded,
        IReadOnlyDictionary<Guid, DateTimeOffset> seriesVersions)
    {
        DateTimeOffset? seriesUpdatedAt = null;
        if (expanded.IsException
            && expanded.SeriesMasterId is { } seriesMasterId
            && seriesVersions.TryGetValue(seriesMasterId, out var masterVersion))
        {
            seriesUpdatedAt = masterVersion;
        }

        return EventResponseMapper.MapExpanded(expanded, seriesUpdatedAt);
    }

    public Task<EventResponse> GetEventAsync(Guid id, CancellationToken ct = default)
        => GetEventAsync(id, null, ct);

    public async Task<EventResponse> GetEventAsync(
        Guid id, string? occurrence, CancellationToken ct = default)
    {
        var normalizedOccurrence = EventFieldValidator.NormalizeRecurrenceId(occurrence);
        if (normalizedOccurrence is not null)
            return await GetEventOccurrenceAsync(id, normalizedOccurrence, ct);

        var snapshot = await _db.Set<EventEntity>()
            .AsNoTracking()
            .Where(item => item.Id == id && item.Calendar.UserId == UserId)
            .Select(item => new
            {
                Entity = item,
                SeriesUpdatedAt = _db.Set<EventEntity>()
                    .Where(master => item.IsException
                        && item.SeriesMasterId.HasValue
                        && master.Id == item.SeriesMasterId.Value
                        && master.Calendar.UserId == UserId
                        && (master.IsSeriesMaster || (master.RRule != null && master.RRule != string.Empty)))
                    .Select(master => (DateTimeOffset?)master.UpdatedAt)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException(40401, "日程不存在");
        var response = EventResponseMapper.Map(snapshot.Entity);
        return snapshot.Entity.IsException && snapshot.SeriesUpdatedAt.HasValue
            ? response with { UpdatedAt = snapshot.SeriesUpdatedAt.Value }
            : response;
    }

    private async Task<EventResponse> GetEventOccurrenceAsync(
        Guid id, string recurrenceId, CancellationToken ct)
    {
        var addressedEvent = await _db.Set<EventEntity>()
            .AsNoTracking()
            .Where(item => item.Id == id
                && item.Calendar.UserId == UserId
                && item.DeletedAt == null
                && item.Calendar.DeletedAt == null)
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException(40401, "日程不存在");

        var masterId = addressedEvent.IsException && addressedEvent.SeriesMasterId.HasValue
            ? addressedEvent.SeriesMasterId.Value
            : addressedEvent.Id;
        var master = addressedEvent.Id == masterId
            ? addressedEvent
            : await _db.Set<EventEntity>()
                .AsNoTracking()
                .Where(item => item.Id == masterId
                    && item.Calendar.UserId == UserId
                    && item.DeletedAt == null
                    && item.Calendar.DeletedAt == null)
                .FirstOrDefaultAsync(ct);
        if (master is null || string.IsNullOrWhiteSpace(master.RRule))
            throw new DomainException(40401, "日程发生项不存在");

        var exceptions = await _db.Set<EventEntity>()
            .AsNoTracking()
            .Where(item => item.IsException
                && item.SeriesMasterId == master.Id
                && item.Calendar.UserId == UserId
                && item.DeletedAt == null
                && item.Calendar.DeletedAt == null)
            .ToListAsync(ct);
        var matchingException = exceptions
            .Where(item => string.Equals(
                RecurrenceService.StoredRecurrenceKey(item.RecurrenceId),
                recurrenceId,
                StringComparison.Ordinal))
            .OrderByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.CreatedAt)
            .FirstOrDefault();

        var occurrenceStart = matchingException?.DtStart
            ?? DateTimeOffset.Parse(
                recurrenceId, System.Globalization.CultureInfo.InvariantCulture);
        if (occurrenceStart == DateTimeOffset.MinValue)
            throw new DomainException(40401, "日程发生项不存在");
        var occurrenceEnd = matchingException?.DtEnd
            ?? occurrenceStart.Add(master.DtEnd - master.DtStart);
        if (occurrenceEnd <= occurrenceStart)
            occurrenceEnd = occurrenceStart.AddTicks(1);
        if (occurrenceEnd >= DateTimeOffset.MaxValue.AddTicks(-1))
            throw new DomainException(40401, "日程发生项不存在");

        var series = new List<EventEntity>(exceptions.Count + 1) { master };
        series.AddRange(exceptions);
        var expanded = _recurrence.ExpandEventsV2(
                series, occurrenceStart.AddTicks(-1), occurrenceEnd.AddTicks(1))
            .FirstOrDefault(item => item.SeriesMasterId == master.Id
                && string.Equals(
                    RecurrenceService.StoredRecurrenceKey(item.RecurrenceId),
                    recurrenceId,
                    StringComparison.Ordinal));
        if (expanded is null)
            throw new DomainException(40401, "日程发生项不存在");

        return MapExpandedEvent(
            expanded,
            new Dictionary<Guid, DateTimeOffset> { [master.Id] = master.UpdatedAt });
    }

    public async Task<EventResponse> CreateEventAsync(CreateEventRequest request, CancellationToken ct)
    {
        request = EventFieldValidator.ValidateAndNormalize(request);

        var calendar = request.CalendarId == Guid.Empty
            ? await GetOrCreateDefaultCalendarAsync("calendar", ct)
            : await _db.Set<CalendarEntity>()
                .FirstOrDefaultAsync(c => c.Id == request.CalendarId && c.UserId == UserId, ct)
                ?? throw new DomainException(02003, "日历不存在");

        var hasOutlookBinding = await _db.Set<OutlookCalendarBindingEntity>()
            .AnyAsync(b => b.PimCalendarId == calendar.Id, ct);
        if (hasOutlookBinding)
            throw new DomainException(02009, "Microsoft 日历的日程必须通过确认写回流程创建。");

        var (normalizedStart, normalizedEnd, allDayStart, allDayEnd) = NormalizeEventTimes(
            request.IsAllDay,
            request.DtStart,
            request.DtEnd,
            request.AllDayStartDate,
            request.AllDayEndDateExclusive,
            request.TimeZoneId,
            existing: null);
        var normalizedTimeZone = NormalizeEventTimeZone(request.TimeZoneId);

        var isHtml = string.Equals(request.DescriptionFormat, "html", StringComparison.OrdinalIgnoreCase);
        if (isHtml)
        {
            var normalized = EventDescriptionSanitizer.Normalize(request.Description, "html");
            request = request with
            {
                Description = normalized,
                DescriptionFormat = normalized is null ? null : request.DescriptionFormat
            };
        }
        else
        {
            ManualDescriptionValidator.EnsureSafe(request.Description);
            if (string.IsNullOrWhiteSpace(request.Description))
                request = request with { Description = null, DescriptionFormat = null };
        }

        ValidateNativeAttachmentKinds(request.AttachmentReferences);

        var entity = new EventEntity
        {
            CalendarId = calendar.Id,
            Uid = request.Uid ?? Guid.NewGuid().ToString() + "@pim",
            Title = request.Title,
            Description = request.Description,
            Location = request.Location,
            DtStart = normalizedStart,
            DtEnd = normalizedEnd,
            RRule = request.RRule,
            IsAllDay = request.IsAllDay,
            AllDayStartDate = allDayStart,
            AllDayEndDateExclusive = allDayEnd,
            TimeZoneId = normalizedTimeZone.Id,
            SourceTimeZoneId = normalizedTimeZone.SourceId
        };

        ApplyUnifiedFields(entity, request);

        // PR3: Series / exception handling (bool? : null defaults to false)
        if (request.IsException == true)
        {
            if (!request.SeriesMasterId.HasValue || string.IsNullOrEmpty(request.RecurrenceId))
                throw new DomainException(02009, "例外必须指定系列主事件和原始发生时间");
            var master = await _db.Set<EventEntity>()
                .FirstOrDefaultAsync(m => m.Id == request.SeriesMasterId.Value && m.Calendar.UserId == UserId, ct)
                ?? throw new DomainException(02001, "系列主事件不存在");
            entity.IsException = true;
            entity.SeriesMasterId = request.SeriesMasterId;
            entity.RecurrenceId = request.RecurrenceId;
            entity.IsSeriesMaster = false;
            // Exceptions do not carry RRule
            entity.RRule = null;
            master.UpdatedAt = NextEventUpdatedAt(master);
        }
        else if (!string.IsNullOrEmpty(request.RRule))
        {
            entity.IsSeriesMaster = true;
            entity.IsException = false;
            entity.SeriesMasterId = null;
            // Keep RRule as provided
        }
        else
        {
            entity.IsSeriesMaster = request.IsSeriesMaster == true;
            entity.IsException = false;
            entity.SeriesMasterId = null;
        }

        _db.Set<EventEntity>().Add(entity);
        return await SaveEventAsync(entity, ct);
    }

    public async Task<ImportReport> ImportOutlookIcsAsync(
        string icsContent,
        Guid? targetCalendarId,
        OutlookIcsService outlookIcs,
        CancellationToken ct = default)
    {
        var parsed = outlookIcs.Parse(icsContent);
        if (parsed.ErrorReason is not null)
        {
            return new ImportReport(
                0,
                1,
                new Dictionary<string, int> { [parsed.ErrorReason] = 1 },
                new List<ImportSkippedItem>
                {
                    new(parsed.ErrorReason, "Outlook ICS import", null, null)
                });
        }

        CalendarEntity? calendar = null;
        if (targetCalendarId.HasValue)
        {
            calendar = await _db.Set<CalendarEntity>()
                .FirstOrDefaultAsync(c => c.Id == targetCalendarId.Value && c.UserId == UserId, ct);
        }

        calendar ??= await GetOrCreateDefaultCalendarAsync("calendar", ct);

        var imported = 0;
        var skipped = 0;
        var reasonCounts = new Dictionary<string, int>();
        var samples = new List<ImportSkippedItem>();
        var acceptedEvents = new List<OutlookIcsParsedEvent>();

        void AddSkipped(string reason, OutlookIcsParsedEvent item)
        {
            skipped++;
            reasonCounts[reason] = reasonCounts.GetValueOrDefault(reason) + 1;
            if (reason.StartsWith("duplicate", StringComparison.OrdinalIgnoreCase))
                reasonCounts["duplicate"] = reasonCounts.GetValueOrDefault("duplicate") + 1;
            if (samples.Count < 10)
                samples.Add(new ImportSkippedItem(reason, item.Title, item.Start, item.Uid));
        }

        foreach (var item in parsed.Events)
        {
            if (item.InvalidReason is not null)
            {
                AddSkipped(item.InvalidReason, item);
                continue;
            }

            if (item.Start == DateTimeOffset.MinValue || item.End == DateTimeOffset.MinValue)
            {
                AddSkipped("invalid_date", item);
                continue;
            }

            var duplicateReason = await FindActiveDuplicateReasonAsync(item, ct);
            duplicateReason ??= FindAcceptedDuplicateReason(item, acceptedEvents);
            if (duplicateReason is not null)
            {
                AddSkipped(duplicateReason, item);
                continue;
            }

            var normalizedTimeZone = NormalizeEventTimeZone(item.SourceTimeZoneId);
            var resolvedTimeZone = EventTimeZoneResolver.Resolve(
                normalizedTimeZone.Id,
                normalizedTimeZone.SourceId);
            var importStart = item.Start;
            var importEnd = item.End;
            if (item.IsAllDay
                && item.AllDayStartDate is { } allDayStartDate
                && item.AllDayEndDateExclusive is { } allDayEndDate
                )
            {
                var importZone = resolvedTimeZone.Zone ?? EventTimeZoneResolver.DisplayZone;
                importStart = EventTimeZoneResolver.StartOfLocalDate(
                    allDayStartDate,
                    importZone,
                    importZone.GetUtcOffset(allDayStartDate.ToDateTime(TimeOnly.MinValue)));
                importEnd = EventTimeZoneResolver.StartOfLocalDate(
                    allDayEndDate,
                    importZone,
                    importZone.GetUtcOffset(allDayEndDate.ToDateTime(TimeOnly.MinValue)));
            }

            _db.Set<EventEntity>().Add(new EventEntity
            {
                CalendarId = calendar.Id,
                Uid = Truncate(item.Uid, 255) ?? string.Empty,
                SourceUid = Truncate(item.Uid, 255),
                Title = Truncate(item.Title, 255) ?? string.Empty,
                Description = item.Description,
                Location = Truncate(item.Location, 500),
                DtStart = importStart,
                DtEnd = importEnd,
                RRule = item.RRule,
                IsAllDay = item.IsAllDay,
                AllDayStartDate = item.IsAllDay ? item.AllDayStartDate : null,
                AllDayEndDateExclusive = item.IsAllDay ? item.AllDayEndDateExclusive : null,
                TimeZoneId = normalizedTimeZone.Id,
                SourceTimeZoneId = normalizedTimeZone.SourceId,
                Source = "outlook-ics",
                SourceIcsComponent = item.SourceIcsComponent,
                ExternalMetadataJson = item.ExternalMetadataJson,
                RecurrenceId = Truncate(item.RecurrenceId, 255),
                ExDatesJson = item.ExDatesJson,
                RecurrenceMetadataJson = item.RecurrenceMetadataJson,
                IsSeriesMaster = !string.IsNullOrEmpty(item.RRule),
                IsException = false,
                SeriesMasterId = null
            });
            acceptedEvents.Add(item);
            imported++;
        }

        if (imported > 0)
            await _db.SaveChangesAsync(ct);

        return new ImportReport(imported, skipped, reasonCounts, samples);
    }

    private async Task<string?> FindActiveDuplicateReasonAsync(OutlookIcsParsedEvent item, CancellationToken ct)
    {
        if (await _db.Set<EventEntity>().AnyAsync(e => e.Calendar.UserId == UserId && e.Uid == item.Uid, ct))
            return "duplicate_uid";

        if (await _db.Set<EventEntity>().AnyAsync(e => e.Calendar.UserId == UserId && e.SourceUid == item.Uid, ct))
            return "duplicate_source_uid";

        if (await _db.Set<EventEntity>().AnyAsync(e =>
                e.Calendar.UserId == UserId &&
                e.Title == item.Title &&
                e.DtStart == item.Start &&
                e.DtEnd == item.End, ct))
            return "duplicate_title_time";

        return null;
    }

    private static string? FindAcceptedDuplicateReason(OutlookIcsParsedEvent item, IReadOnlyList<OutlookIcsParsedEvent> acceptedEvents)
    {
        if (acceptedEvents.Any(e => e.Uid == item.Uid))
            return "duplicate_uid";

        if (acceptedEvents.Any(e => e.Title == item.Title && e.Start == item.Start && e.End == item.End))
            return "duplicate_title_time";

        return null;
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is not null && value.Length > maxLength ? value[..maxLength] : value;

    private Task<CalendarEntity> GetOrCreateDefaultCalendarAsync(string kind, CancellationToken ct)
        => GetOrCreateDefaultCalendarAsync(UserId, kind, ct);

    private Task<CalendarEntity> GetOrCreateDefaultCalendarAsync(
        Guid owner, string kind, CancellationToken ct)
    {
        if (!_db.Database.IsNpgsql())
            return GetOrCreateDefaultCalendarCoreAsync(owner, kind, ct);

        if (_db.Database.CurrentTransaction is not null)
            return GetOrCreateDefaultCalendarInExistingTransactionAsync(owner, kind, ct);

        return TaskRowLock.WithDefaultCalendarLockAsync(
            _db, owner, () => GetOrCreateDefaultCalendarCoreAsync(owner, kind, ct), ct);
    }

    private async Task<CalendarEntity> GetOrCreateDefaultCalendarInExistingTransactionAsync(
        Guid owner, string kind, CancellationToken ct)
    {
        await TaskRowLock.AcquireDefaultCalendarLockAsync(_db, owner, ct);
        return await GetOrCreateDefaultCalendarCoreAsync(owner, kind, ct);
    }

    private async Task<CalendarEntity> GetOrCreateDefaultCalendarCoreAsync(
        Guid owner, string kind, CancellationToken ct)
    {
        var calendar = await _db.Set<CalendarEntity>()
            .FirstOrDefaultAsync(c => c.UserId == owner && c.Kind == kind && c.IsDefault, ct)
            ?? await _db.Set<CalendarEntity>()
                .OrderBy(c => c.CreatedAt)
                .ThenBy(c => c.Id)
                .FirstOrDefaultAsync(c => c.UserId == owner && c.Kind == kind, ct);

        if (calendar is not null)
            return calendar;

        calendar = new CalendarEntity
        {
            UserId = owner,
            Name = kind == "task" ? "默认任务" : "默认日历",
            Kind = kind,
            Color = "#3B82F6",
            IsDefault = true
        };

        _db.Set<CalendarEntity>().Add(calendar);
        await _db.SaveChangesAsync(ct);
        return calendar;
    }

    /// <summary>
    /// Resolve the same default event calendar used by <see cref="CreateEventAsync"/>.
    /// Suggestion fingerprints need this stable id before the event is created.
    /// </summary>
    public async Task<Guid> GetOrCreateDefaultEventCalendarIdAsync(CancellationToken ct) =>
        (await GetOrCreateDefaultCalendarAsync("calendar", ct)).Id;

    /// <summary>
    /// Resolve the same default event calendar for a background job that carries the owner id
    /// instead of an authenticated <see cref="ICurrentUserService"/> context.
    /// </summary>
    public async Task<Guid> GetOrCreateDefaultEventCalendarIdAsync(
        Guid owner, CancellationToken ct) =>
        (await GetOrCreateDefaultCalendarAsync(owner, "calendar", ct)).Id;

    public async Task<EventResponse> UpdateEventAsync(Guid id, UpdateEventRequest request, CancellationToken ct)
        => await UpdateEventAsync(id, request, null, null, ct);

    public async Task<EventResponse> UpdateEventAsync(Guid id, UpdateEventRequest request, string? scope, CancellationToken ct)
        => await UpdateEventAsync(id, request, scope, null, ct);

    public async Task<EventResponse> UpdateEventAsync(Guid id, UpdateEventRequest request, string? scope, Guid? originalEventId, CancellationToken ct)
        => await UpdateEventAsync(id, request, scope, originalEventId, null, ct);

    public async Task<EventResponse> UpdateEventAsync(
        Guid id,
        UpdateEventRequest request,
        string? scope,
        Guid? originalEventId,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken ct,
        PatchEventRequest? patch = null,
        OutlookWritebackOperationEntity? patchOperation = null)
    {
        if (patch is null)
            request = EventFieldValidator.ValidateAndNormalize(request);

        var isScopeThis = string.Equals(scope, "this", StringComparison.OrdinalIgnoreCase);
        var isScopeSeries = string.Equals(scope, "series", StringComparison.OrdinalIgnoreCase);

        // A This update addressed to a stored exception must use that exception as its
        // concurrency and merge snapshot. Synthetic occurrence ids fall back to the
        // supplied series master when no row exists for the requested occurrence.
        EventEntity? entity = null;
        var syntheticScopeThis = false;
        var originalEventIdValue = originalEventId.GetValueOrDefault();
        var hasOriginal = originalEventIdValue != Guid.Empty && !string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase);
        if (isScopeThis)
        {
            entity = await _db.Set<EventEntity>()
                .FirstOrDefaultAsync(e => e.Id == id && e.Calendar.UserId == UserId, ct);
            if (entity is null && hasOriginal)
            {
                entity = await _db.Set<EventEntity>()
                    .FirstOrDefaultAsync(e => e.Id == originalEventIdValue && e.Calendar.UserId == UserId, ct);
                syntheticScopeThis = entity is not null && id != originalEventIdValue;
            }
        }
        else if (hasOriginal && isScopeSeries)
        {
            entity = await _db.Set<EventEntity>()
                .FirstOrDefaultAsync(e => e.Id == originalEventIdValue && e.Calendar.UserId == UserId, ct);
        }
        entity ??= await _db.Set<EventEntity>()
            .FirstOrDefaultAsync(e => e.Id == id && e.Calendar.UserId == UserId, ct)
            ?? throw new DomainException(02001, "日程不存在");

        var requestedRecurrenceId = request.RecurrenceId;
        EventEntity? patchSeriesMaster = null;
        var masterAddressedScopeThis = isScopeThis
            && entity.Id == id
            && (entity.IsSeriesMaster || !string.IsNullOrWhiteSpace(entity.RRule));
        ExpandedEvent? scopeThisOccurrence = null;
        if (patch is not null)
        {
            var mergeSnapshot = OutlookEventDraftFactory.FromEntity(entity);
            if (isScopeSeries && entity.IsException)
            {
                if (!entity.SeriesMasterId.HasValue)
                    throw new DomainException(02009, "例外缺少系列主事件");
                patchSeriesMaster = await _db.Set<EventEntity>()
                    .FirstOrDefaultAsync(master => master.Id == entity.SeriesMasterId.Value
                        && master.Calendar.UserId == UserId, ct)
                    ?? throw new DomainException(02001, "系列主事件不存在");
                mergeSnapshot = OutlookEventDraftFactory.FromEntity(patchSeriesMaster);
            }
            if (syntheticScopeThis || masterAddressedScopeThis)
            {
                scopeThisOccurrence = ResolveSeriesOccurrence(entity, request.RecurrenceId)
                    ?? throw new DomainException(02009, "单次修改目标不属于指定系列或重复时间无效");
                if (syntheticScopeThis && scopeThisOccurrence.OccurrenceId != id)
                    throw new DomainException(02009, "单次修改目标不属于指定系列或重复时间无效");
                mergeSnapshot = mergeSnapshot with
                {
                    DtStart = scopeThisOccurrence.OccurrenceStart,
                    DtEnd = scopeThisOccurrence.OccurrenceEnd,
                    AllDayStartDate = scopeThisOccurrence.AllDayStartDate,
                    AllDayEndDateExclusive = scopeThisOccurrence.AllDayEndDateExclusive
                };
            }

            var mergedDraft = patch.Merge(mergeSnapshot);
            request = ToUpdateEventRequest(mergedDraft, patch.ProvidedFields.Contains("timeZoneId"));
            request = request with
            {
                RecurrenceId = patch.GetRecurrenceId() ?? requestedRecurrenceId ?? request.RecurrenceId
            };
            request = EventFieldValidator.ValidateAndNormalize(request);
        }

        EventEntity? exceptionMaster = patchSeriesMaster;
        if (entity.IsException)
        {
            if (!entity.SeriesMasterId.HasValue)
                throw new DomainException(02009, "例外缺少系列主事件");

            exceptionMaster ??= await _db.Set<EventEntity>()
                .FirstOrDefaultAsync(master => master.Id == entity.SeriesMasterId.Value
                    && master.Calendar.UserId == UserId, ct);
            if (exceptionMaster is null)
                throw new DomainException(02009, "例外所属的系列主事件不存在");
            if (expectedUpdatedAt is { } expectedSeriesVersion
                && exceptionMaster.UpdatedAt != expectedSeriesVersion)
            {
                throw new DbUpdateConcurrencyException(
                    "The event series changed after it was read. Refresh and retry the update.");
            }
            if ((!exceptionMaster.IsSeriesMaster && string.IsNullOrWhiteSpace(exceptionMaster.RRule))
                || (isScopeThis && ResolveSeriesOccurrence(exceptionMaster, entity.RecurrenceId) is null))
            {
                throw new DomainException(02009, "例外不属于当前有效的重复系列");
            }
            if (hasOriginal && originalEventIdValue != exceptionMaster.Id)
                throw new DomainException(02009, "发生项与指定系列主事件不匹配");
        }

        if (isScopeThis && hasOriginal)
        {
            var master = exceptionMaster ?? await _db.Set<EventEntity>()
                .FirstOrDefaultAsync(e => e.Id == originalEventIdValue && e.Calendar.UserId == UserId, ct);
            if (master is null || (!master.IsSeriesMaster && string.IsNullOrWhiteSpace(master.RRule)))
                throw new DomainException(02009, "例外所属的系列主事件不存在或已无重复规则");
            if (entity.Id != master.Id && (!entity.IsException || entity.SeriesMasterId != master.Id))
                throw new DomainException(02009, "发生项与指定系列主事件不匹配");
        }
        if (syntheticScopeThis || masterAddressedScopeThis)
        {
            if (!entity.IsSeriesMaster && string.IsNullOrWhiteSpace(entity.RRule))
                throw new DomainException(02009, "单次修改目标不是有效的重复系列主事件");
            var occurrence = scopeThisOccurrence ?? ResolveSeriesOccurrence(entity, request.RecurrenceId);
            if (occurrence is null || (syntheticScopeThis && occurrence.OccurrenceId != id))
                throw new DomainException(02009, "单次修改目标不属于指定系列或重复时间无效");
        }
        if (exceptionMaster is null
            && expectedUpdatedAt is { } expected
            && entity.UpdatedAt != expected)
            throw new DbUpdateConcurrencyException("The event changed after it was read. Refresh and retry the update.");
        // Fallback: if requested id is synthetic (not found) but originalEventId is master, entity already resolved
        // Normalize recurrenceId from request / query if needed will be handled by caller
        var syntheticSeriesOccurrence = string.Equals(scope, "series", StringComparison.OrdinalIgnoreCase)
            && originalEventId == entity.Id
            && id != entity.Id
            ? ResolveSeriesOccurrence(entity, request.RecurrenceId)
            : null;

        var sourceCalendarHasBinding = await _db.Set<OutlookCalendarBindingEntity>()
            .AnyAsync(b => b.PimCalendarId == entity.CalendarId, ct);
        var boundCalendarPimPatchCanBeSavedLocally = patch is not null
            && !OutlookCalendarWritebackGateway.HasGraphPatchFields(patch)
            && request.CalendarId == entity.CalendarId
            && (entity.OutlookCalendarBindingId is not null || sourceCalendarHasBinding);
        if (entity.OutlookCalendarBindingId != null && !boundCalendarPimPatchCanBeSavedLocally)
            throw new DomainException(02009, "Microsoft 日程必须通过确认写回流程修改。");

        if (sourceCalendarHasBinding && !boundCalendarPimPatchCanBeSavedLocally)
            throw new DomainException(02009, "Microsoft 日历的日程必须通过确认写回流程修改。");

        if (request.CalendarId != entity.CalendarId)
        {
            var targetCalendar = await _db.Set<CalendarEntity>()
                .FirstOrDefaultAsync(c => c.Id == request.CalendarId && c.UserId == UserId, ct)
                ?? throw new DomainException(02003, "日历不存在");
            var targetCalendarHasBinding = await _db.Set<OutlookCalendarBindingEntity>()
                .AnyAsync(b => b.PimCalendarId == targetCalendar.Id, ct);
            if (targetCalendarHasBinding)
                throw new DomainException(02009, "目标日历为 Microsoft 日历，移动操作必须通过确认写回流程。");
        }

        var timeSnapshotEntity = patchSeriesMaster ?? entity;
        var requestedIsAllDay = request.IsAllDay ?? timeSnapshotEntity.IsAllDay;
        if (!requestedIsAllDay
            && (request.AllDayStartDate is not null || request.AllDayEndDateExclusive is not null))
            throw new DomainException(02009, "非全天事件不能提供 allDayStartDate/allDayEndDateExclusive。");

        var timeZoneProvided = request.TimeZoneIdProvided;
        var requestedTimeZoneId = request.TimeZoneId;
        var normalizedTimeZone = timeZoneProvided
            ? NormalizeEventTimeZone(requestedTimeZoneId, requestedTimeZoneId)
            : NormalizeEventTimeZone(
                timeSnapshotEntity.TimeZoneId,
                timeSnapshotEntity.SourceTimeZoneId ?? timeSnapshotEntity.OriginalStartTimeZone);
        var (normalizedStart, normalizedEnd, allDayStart, allDayEnd) = NormalizeEventTimes(
            requestedIsAllDay,
            request.DtStart,
            request.DtEnd,
            request.AllDayStartDate,
            request.AllDayEndDateExclusive,
            normalizedTimeZone.Id ?? normalizedTimeZone.SourceId,
            timeSnapshotEntity);

        var isHtml = string.Equals(request.DescriptionFormat, "html", StringComparison.OrdinalIgnoreCase);
        if (isHtml)
        {
            var normalized = EventDescriptionSanitizer.Normalize(request.Description, "html");
            request = request with
            {
                Description = normalized,
                DescriptionFormat = normalized is null ? null : request.DescriptionFormat
            };
        }
        else
        {
            ManualDescriptionValidator.EnsureSafe(request.Description);
            if (string.IsNullOrWhiteSpace(request.Description))
                request = request with { Description = null, DescriptionFormat = null };
        }

        ValidateNativeAttachmentKinds(request.AttachmentReferences);

        // Scope=this : edit single occurrence -> create/update exception
        if (isScopeThis)
        {
            // If target itself is an exception, update it directly with validation and status preservation
            if (entity.IsException)
            {
                // Validate SeriesMasterId / RecurrenceId belongs to same series if provided
                if (request.SeriesMasterId.HasValue && request.SeriesMasterId.Value != entity.SeriesMasterId)
                    throw new DomainException(02009, "例外与系列主事件不匹配");
                if (!string.IsNullOrEmpty(request.RecurrenceId)
                    && !string.Equals(
                        RecurrenceService.StoredRecurrenceKey(request.RecurrenceId),
                        RecurrenceService.StoredRecurrenceKey(entity.RecurrenceId),
                        StringComparison.Ordinal))
                    throw new DomainException(02009, "例外 RecurrenceId 与目标不一致");
                var prevStatus = entity.Status;
                entity.Title = request.Title;
                entity.Description = request.Description;
                entity.Location = request.Location;
                entity.DtStart = normalizedStart;
                entity.DtEnd = normalizedEnd;
                ApplyAllDayFields(entity, requestedIsAllDay, allDayStart, allDayEnd);
                ApplyTimeZoneFields(entity, normalizedTimeZone.Id, normalizedTimeZone.SourceId);
                entity.UpdatedAt = NextEventUpdatedAt(entity);
                ApplyUnifiedFields(entity, request);
                if (!string.IsNullOrEmpty(request.RecurrenceId))
                    entity.RecurrenceId = request.RecurrenceId;
                entity.RRule = null;
                // Preserve CANCELLED status — do not auto-revert to CONFIRMED
                if (string.Equals(prevStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                    entity.Status = prevStatus;
                await TouchSeriesMasterAsync(entity, ct);
                return await SaveEventAsync(entity, ct, patchOperation);
            }

            // Target is master (or regular) -> create or update exception for given RecurrenceId
            if (!entity.IsSeriesMaster && string.IsNullOrEmpty(entity.RRule))
            {
                // Not a series master but scope=this requested -> treat as normal update
                // fall through to series path below
            }
            else
            {
                if (string.IsNullOrEmpty(request.RecurrenceId))
                    throw new DomainException(02009, "修改单次需指定 RecurrenceId");
                // If request provides SeriesMasterId, it must match the target master
                if (request.SeriesMasterId.HasValue && request.SeriesMasterId.Value != entity.Id)
                    throw new DomainException(02009, "例外与系列主事件不匹配");

                var existingException = (await _db.Set<EventEntity>()
                    .Where(e => e.SeriesMasterId == entity.Id && e.IsException && e.DeletedAt == null
                        && e.Calendar.UserId == UserId)
                    .ToListAsync(ct))
                    .FirstOrDefault(e => string.Equals(
                        RecurrenceService.StoredRecurrenceKey(e.RecurrenceId),
                        request.RecurrenceId,
                        StringComparison.Ordinal));

                if (existingException != null)
                {
                    throw new DbUpdateConcurrencyException(
                        "The occurrence is stored as an exception. Refresh and update the exception directly.");
                }

                var exceptionEntity = new EventEntity
                {
                    CalendarId = entity.CalendarId,
                    Uid = entity.Uid,
                    Title = request.Title,
                    Description = request.Description,
                    Location = request.Location,
                    DtStart = normalizedStart,
                    DtEnd = normalizedEnd,
                    IsAllDay = requestedIsAllDay,
                    AllDayStartDate = allDayStart,
                    AllDayEndDateExclusive = allDayEnd,
                    TimeZoneId = normalizedTimeZone.Id,
                    SourceTimeZoneId = normalizedTimeZone.SourceId,
                    IsException = true,
                    IsSeriesMaster = false,
                    SeriesMasterId = entity.Id,
                    RecurrenceId = request.RecurrenceId,
                    RRule = null,
                    Status = "CONFIRMED",
                    Source = entity.Source,
                };
                ApplyUnifiedFields(exceptionEntity, request);
                // Ensure exception flag persists regardless of ApplyUnifiedFields
                exceptionEntity.IsException = true;
                exceptionEntity.IsSeriesMaster = false;
                exceptionEntity.SeriesMasterId = entity.Id;
                exceptionEntity.RecurrenceId = request.RecurrenceId;
                exceptionEntity.RRule = null;
                // Creating an exception changes the series' occurrence state. Bump the
                // master concurrency token in the same SaveChanges so two stale synthetic
                // occurrence edits cannot both create/update state from one snapshot.
                entity.UpdatedAt = NextEventUpdatedAt(entity);
                _db.Set<EventEntity>().Add(exceptionEntity);
                return await SaveEventAsync(exceptionEntity, ct, patchOperation);
            }
        }

        // scope=series from exception: resolve master and update master, not exception.
        // Full updates use the exception occurrence to derive date deltas. Sparse PATCHes
        // use the master snapshot so omitted time fields leave the series unchanged.
        if (isScopeSeries && entity.IsException)
        {
            if (!entity.SeriesMasterId.HasValue)
                throw new DomainException(02009, "例外缺少系列主事件");
            var masterEntity = await _db.Set<EventEntity>()
                .FirstOrDefaultAsync(e => e.Id == entity.SeriesMasterId.Value && e.Calendar.UserId == UserId, ct)
                ?? throw new DomainException(02001, "系列主事件不存在");

            if (masterEntity.OutlookCalendarBindingId != null
                && !boundCalendarPimPatchCanBeSavedLocally)
                throw new DomainException(02009, "Microsoft 日程必须通过确认写回流程修改。");

            masterEntity.Title = request.Title;
            masterEntity.Description = request.Description;
            masterEntity.Location = request.Location;

            var sourceTimeZoneChanged = timeZoneProvided
                && !SameResolvedTimeZone(requestedTimeZoneId, timeSnapshotEntity);
            var seriesTimeZone = sourceTimeZoneChanged
                ? NormalizeEventTimeZone(requestedTimeZoneId, requestedTimeZoneId)
                : NormalizeEventTimeZone(
                    masterEntity.TimeZoneId,
                    masterEntity.SourceTimeZoneId ?? masterEntity.OriginalStartTimeZone);

            var timeFactsChanged = requestedIsAllDay != timeSnapshotEntity.IsAllDay || sourceTimeZoneChanged;
            if (!timeFactsChanged && requestedIsAllDay && timeSnapshotEntity.IsAllDay)
            {
                var requestedAllDayStart = allDayStart ?? timeSnapshotEntity.AllDayStartDate;
                var requestedAllDayEnd = allDayEnd ?? timeSnapshotEntity.AllDayEndDateExclusive;
                timeFactsChanged = requestedAllDayStart != timeSnapshotEntity.AllDayStartDate
                    || requestedAllDayEnd != timeSnapshotEntity.AllDayEndDateExclusive;
            }
            else if (!timeFactsChanged && !requestedIsAllDay && !timeSnapshotEntity.IsAllDay)
            {
                timeFactsChanged = !SameInstant(normalizedStart, timeSnapshotEntity.DtStart)
                    || !SameInstant(normalizedEnd, timeSnapshotEntity.DtEnd);
            }

            if (timeFactsChanged)
            {
                if (requestedIsAllDay && timeSnapshotEntity.IsAllDay)
                {
                    var requestedAllDayStart = allDayStart ?? timeSnapshotEntity.AllDayStartDate;
                    var requestedAllDayEnd = allDayEnd ?? timeSnapshotEntity.AllDayEndDateExclusive;
                    if (!requestedAllDayStart.HasValue || !requestedAllDayEnd.HasValue)
                        throw new DomainException(02009, "全天事件必须同时提供 allDayStartDate 与 allDayEndDateExclusive。");

                    DateOnly masterAllDayStart;
                    DateOnly masterAllDayEnd;
                    if (timeSnapshotEntity.AllDayStartDate.HasValue
                        && timeSnapshotEntity.AllDayEndDateExclusive.HasValue
                        && masterEntity.AllDayStartDate.HasValue
                        && masterEntity.AllDayEndDateExclusive.HasValue)
                    {
                        var startDelta = requestedAllDayStart.Value.DayNumber
                            - timeSnapshotEntity.AllDayStartDate.Value.DayNumber;
                        masterAllDayStart = masterEntity.AllDayStartDate.Value.AddDays(startDelta);
                    }
                    else
                    {
                        masterAllDayStart = requestedAllDayStart.Value;
                    }
                    var requestedDurationDays = requestedAllDayEnd.Value.DayNumber
                        - requestedAllDayStart.Value.DayNumber;
                    if (requestedDurationDays <= 0)
                        throw new DomainException(02009, "全天事件的排他结束日期必须晚于开始日期。");
                    masterAllDayEnd = masterAllDayStart.AddDays(requestedDurationDays);

                    if (masterAllDayEnd <= masterAllDayStart)
                        throw new DomainException(02009, "全天事件的排他结束日期必须晚于开始日期。");

                    var zone = EventTimeZoneResolver.Resolve(
                        seriesTimeZone.Id, seriesTimeZone.SourceId).Zone
                        ?? EventTimeZoneResolver.DisplayZone;
                    masterEntity.DtStart = EventTimeZoneResolver.StartOfLocalDate(
                        masterAllDayStart,
                        zone,
                        zone.GetUtcOffset(masterAllDayStart.ToDateTime(TimeOnly.MinValue)));
                    masterEntity.DtEnd = EventTimeZoneResolver.StartOfLocalDate(
                        masterAllDayEnd,
                        zone,
                        zone.GetUtcOffset(masterAllDayEnd.ToDateTime(TimeOnly.MinValue)));
                    ApplyAllDayFields(masterEntity, true, masterAllDayStart, masterAllDayEnd);
                }
                else if (!requestedIsAllDay && !timeSnapshotEntity.IsAllDay)
                {
                    var startDelta = normalizedStart - timeSnapshotEntity.DtStart;
                    var masterStart = masterEntity.DtStart + startDelta;
                    var requestedDuration = normalizedEnd - normalizedStart;
                    var masterEnd = masterStart + requestedDuration;
                    if (masterEnd <= masterStart)
                        throw new DomainException(02010, "结束时间必须晚于开始时间");
                    masterEntity.DtStart = masterStart;
                    masterEntity.DtEnd = masterEnd;
                    ApplyAllDayFields(masterEntity, false, null, null);
                }
                else
                {
                    // Mode switch (timed <-> all-day) is an explicit fact change.
                    masterEntity.DtStart = normalizedStart;
                    masterEntity.DtEnd = normalizedEnd;
                    ApplyAllDayFields(masterEntity, requestedIsAllDay, allDayStart, allDayEnd);
                }

                ApplyTimeZoneFields(masterEntity, seriesTimeZone.Id, seriesTimeZone.SourceId);
            }

            masterEntity.RRule = request.RRule;
            masterEntity.UpdatedAt = NextEventUpdatedAt(masterEntity);

            ApplyUnifiedFields(masterEntity, request);

            // Update master fields; ensure RRule/master flags correct and exception not created
            if (!string.IsNullOrEmpty(request.RRule))
            {
                masterEntity.IsSeriesMaster = true;
                masterEntity.IsException = false;
                masterEntity.SeriesMasterId = null;
                masterEntity.RecurrenceId = null;
            }
            else
            {
                if (masterEntity.IsSeriesMaster && string.IsNullOrEmpty(request.RRule))
                    masterEntity.IsSeriesMaster = false;
                if (request.IsSeriesMaster == true)
                    masterEntity.IsSeriesMaster = true;
                masterEntity.IsException = false;
                masterEntity.SeriesMasterId = null;
            }

            return await SaveEventAsync(masterEntity, ct, patchOperation);
        }

        // Default: series/master update path
        if (request.IsException == true)
        {
            if (!request.SeriesMasterId.HasValue || string.IsNullOrEmpty(request.RecurrenceId))
                throw new DomainException(02009, "例外必须指定系列主事件和原始发生时间");
            if (!await _db.Set<EventEntity>().AnyAsync(m => m.Id == request.SeriesMasterId.Value
                    && m.Calendar.UserId == UserId, ct))
                throw new DomainException(02001, "系列主事件不存在");
        }

        entity.Title = request.Title;
        entity.Description = request.Description;
        entity.Location = request.Location;
        if (syntheticSeriesOccurrence is not null && !requestedIsAllDay && !entity.IsAllDay)
        {
            var startDelta = normalizedStart - syntheticSeriesOccurrence.OccurrenceStart;
            var requestedDuration = normalizedEnd - normalizedStart;
            entity.DtStart += startDelta;
            entity.DtEnd = entity.DtStart + requestedDuration;
        }
        else if (syntheticSeriesOccurrence is not null && requestedIsAllDay && entity.IsAllDay)
        {
            var occurrenceStartDate = syntheticSeriesOccurrence.AllDayStartDate;
            var requestedStartDate = allDayStart ?? occurrenceStartDate;
            var requestedEndDate = allDayEnd ?? syntheticSeriesOccurrence.AllDayEndDateExclusive;
            if (!occurrenceStartDate.HasValue || !requestedStartDate.HasValue || !requestedEndDate.HasValue)
                throw new DomainException(02009, "重复全天事件缺少有效的独立日期范围。");

            var dayDelta = requestedStartDate.Value.DayNumber - occurrenceStartDate.Value.DayNumber;
            var durationDays = requestedEndDate.Value.DayNumber - requestedStartDate.Value.DayNumber;
            var masterStartDate = (entity.AllDayStartDate ?? requestedStartDate.Value).AddDays(dayDelta);
            var masterEndDate = masterStartDate.AddDays(durationDays);
            var zone = EventTimeZoneResolver.Resolve(
                    normalizedTimeZone.Id, normalizedTimeZone.SourceId).Zone
                ?? EventTimeZoneResolver.DisplayZone;
            entity.DtStart = EventTimeZoneResolver.StartOfLocalDate(
                masterStartDate, zone, zone.GetUtcOffset(masterStartDate.ToDateTime(TimeOnly.MinValue)));
            entity.DtEnd = EventTimeZoneResolver.StartOfLocalDate(
                masterEndDate, zone, zone.GetUtcOffset(masterEndDate.ToDateTime(TimeOnly.MinValue)));
            allDayStart = masterStartDate;
            allDayEnd = masterEndDate;
        }
        else
        {
            entity.DtStart = normalizedStart;
            entity.DtEnd = normalizedEnd;
        }

        entity.RRule = request.RRule;
        ApplyAllDayFields(entity, requestedIsAllDay, allDayStart, allDayEnd);
        ApplyTimeZoneFields(entity, normalizedTimeZone.Id, normalizedTimeZone.SourceId);
        entity.UpdatedAt = NextEventUpdatedAt(entity);

        ApplyUnifiedFields(entity, request);

        // PR3: Series / exception handling for updates (bool? handling)
        if (request.IsException == true)
        {
            entity.IsException = true;
            entity.SeriesMasterId = request.SeriesMasterId;
            entity.RecurrenceId = request.RecurrenceId;
            entity.IsSeriesMaster = false;
            entity.RRule = null;
        }
        else if (!string.IsNullOrEmpty(request.RRule))
        {
            entity.IsSeriesMaster = true;
            entity.IsException = false;
            entity.SeriesMasterId = null;
        }
        else
        {
            // If RRule cleared, clear master flag
            if (entity.IsSeriesMaster && string.IsNullOrEmpty(request.RRule))
                entity.IsSeriesMaster = false;
            // Explicit master flag from request (bool? : null => false)
            if (request.IsSeriesMaster == true)
                entity.IsSeriesMaster = true;
        }

        // Update RecurrenceId for exception if provided
        if (request.IsException == true && !string.IsNullOrEmpty(request.RecurrenceId))
            entity.RecurrenceId = request.RecurrenceId;

        await TouchSeriesMasterAsync(entity, ct);
        return await SaveEventAsync(entity, ct, patchOperation);
    }

    public Task<EventResponse> PatchEventAsync(
        Guid id,
        PatchEventRequest patch,
        string? scope,
        string? recurrenceId,
        Guid? originalEventId,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken ct)
    {
        var placeholder = new UpdateEventRequest(
            Guid.Empty, string.Empty, null, null, DateTimeOffset.MinValue, DateTimeOffset.MinValue, null,
            RecurrenceId: recurrenceId);
        var effectiveScope = scope;
        if (string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(scope) && recurrenceId is not null && originalEventId is not null))
            effectiveScope = "this";
        return UpdateEventAsync(
            id, placeholder, effectiveScope, originalEventId, expectedUpdatedAt, ct, patch);
    }

    public async Task<OutlookWriteResult> PatchEventWithOperationAsync(
        Guid id,
        PatchEventRequest patch,
        string? scope,
        string? recurrenceId,
        Guid? originalEventId,
        DateTimeOffset? expectedUpdatedAt,
        Guid clientOperationId,
        string requestHash,
        CancellationToken ct)
    {
        if (clientOperationId == Guid.Empty)
            throw new DomainException(02009, "Client operation ID is required.");
        if (requestHash.Length != 64 || requestHash.Any(character =>
                character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new DomainException(02009, "Invalid calendar write request identity.");

        var now = _timeProvider.GetUtcNow();
        var operation = new OutlookWritebackOperationEntity
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            ClientOperationId = clientOperationId,
            Operation = "update",
            CalendarBindingId = Guid.Empty,
            RequestEventId = id,
            EventId = id,
            Scope = "patch",
            PayloadHash = requestHash,
            RequestHash = requestHash,
            RequestJson = patch.CanonicalJson,
            State = "completed",
            AttemptCount = 1,
            UndoState = "unavailable",
            CreatedAt = now,
            UpdatedAt = now
        };

        var placeholder = new UpdateEventRequest(
            Guid.Empty, string.Empty, null, null,
            DateTimeOffset.MinValue, DateTimeOffset.MinValue, null,
            RecurrenceId: recurrenceId);
        var effectiveScope = scope;
        if (string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(scope)
                && recurrenceId is not null && originalEventId is not null))
            effectiveScope = "this";

        try
        {
            var updated = await UpdateEventAsync(
                id,
                placeholder,
                effectiveScope,
                originalEventId,
                expectedUpdatedAt,
                ct,
                patch,
                operation);
            return new OutlookWriteResult(
                "updated", updated, ClientOperationId: clientOperationId);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await LocalPatchConflictAsync(
                id, effectiveScope, recurrenceId ?? patch.GetRecurrenceId(), originalEventId,
                clientOperationId, operation, ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            var persisted = await _db.Set<OutlookWritebackOperationEntity>()
                .FirstOrDefaultAsync(
                    item => item.UserId == UserId
                        && item.ClientOperationId == clientOperationId,
                    CancellationToken.None);
            if (persisted is null)
                throw;

            if (!string.Equals(persisted.Operation, "update", StringComparison.Ordinal)
                || persisted.RequestEventId != id
                || !string.Equals(persisted.RequestHash, requestHash, StringComparison.Ordinal))
                return LocalPatchIdempotencyConflict(clientOperationId);

            return ReplayLocalPatchReceipt(persisted, clientOperationId);
        }
    }

    private static OutlookWriteResult LocalPatchIdempotencyConflict(Guid clientOperationId)
        => new(
            "conflict",
            ErrorCode: "IDEMPOTENCY_CONFLICT",
            ErrorMessage: "该 clientOperationId 已用于不同的日程修改请求。请使用新的 clientOperationId。",
            ClientOperationId: clientOperationId,
            NoChangesApplied: true);

    private async Task<OutlookWriteResult> LocalPatchConflictAsync(
        Guid eventId,
        string? scope,
        string? recurrenceId,
        Guid? originalEventId,
        Guid clientOperationId,
        OutlookWritebackOperationEntity operation,
        CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var occurrenceId = originalEventId is { } originalId
            && originalId != Guid.Empty && originalId != eventId
                ? originalId
                : eventId;
        if (string.Equals(scope, "series", StringComparison.OrdinalIgnoreCase))
        {
            var storedMasterId = await _db.Set<EventEntity>()
                .AsNoTracking()
                .Where(item => item.Id == eventId
                    && item.Calendar.UserId == UserId
                    && item.IsException)
                .Select(item => item.SeriesMasterId)
                .FirstOrDefaultAsync(ct);
            if (storedMasterId is { } masterId && masterId != Guid.Empty)
                occurrenceId = masterId;
        }
        EventResponse? latestEvent = null;
        try
        {
            latestEvent = await GetEventAsync(
                occurrenceId,
                string.Equals(scope, "this", StringComparison.OrdinalIgnoreCase)
                    ? recurrenceId
                    : null,
                ct);
        }
        catch (DomainException)
        {
            // The addressed row may have been removed while the caller was editing.
        }

        var now = _timeProvider.GetUtcNow();
        var result = new OutlookWriteResult(
            "conflict",
            LatestEvent: latestEvent,
            LatestEtag: latestEvent?.OutlookEtag,
            ErrorCode: "CONFLICT",
            ErrorMessage: "The event changed after it was read. Refresh and retry the update.",
            ClientOperationId: clientOperationId,
            UserMessage: "日程已在读取后发生变化，请刷新后重试。",
            NoChangesApplied: true);
        operation.State = "conflict";
        operation.ResultEventId = latestEvent?.Id;
        operation.ResultStatus = result.Status;
        operation.ResultJson = JsonSerializer.Serialize(result, WriteResultJsonOptions);
        operation.CompletedAt = now;
        operation.UpdatedAt = now;
        if (_db.Entry(operation).State == EntityState.Detached)
            _db.Set<OutlookWritebackOperationEntity>().Add(operation);
        await _db.SaveChangesAsync(CancellationToken.None);
        return result;
    }

    private static OutlookWriteResult ReplayLocalPatchReceipt(
        OutlookWritebackOperationEntity operation,
        Guid clientOperationId)
    {
        var stored = string.IsNullOrWhiteSpace(operation.ResultJson)
            ? null
            : JsonSerializer.Deserialize<OutlookWriteResult>(
                operation.ResultJson, WriteResultJsonOptions);
        if (stored is null)
            return new OutlookWriteResult(
                operation.ResultStatus ?? "error",
                ErrorCode: "OPERATION_OUTCOME_UNKNOWN",
                ErrorMessage: "日程修改回执暂不可用，请使用相同 clientOperationId 重试。",
                ClientOperationId: clientOperationId);

        return stored with
        {
            Event = stored.Event is null
                ? null
                : stored.Event with
                {
                    ClientOperationId = clientOperationId,
                    Replayed = true
                },
            ClientOperationId = clientOperationId,
            Replayed = true
        };
    }

    private static UpdateEventRequest ToUpdateEventRequest(
        CreateEventRequest draft,
        bool timeZoneIdProvided)
        => new UpdateEventRequest(
            CalendarId: draft.CalendarId,
            Title: draft.Title,
            Description: draft.Description,
            Location: draft.Location,
            DtStart: draft.DtStart,
            DtEnd: draft.DtEnd,
            RRule: draft.RRule,
            Uid: draft.Uid,
            IsAllDay: draft.IsAllDay,
            TimeZoneId: draft.TimeZoneId,
            DescriptionFormat: draft.DescriptionFormat,
            ShowAs: draft.ShowAs,
            Importance: draft.Importance,
            Sensitivity: draft.Sensitivity,
            Categories: draft.Categories,
            IsReminderOn: draft.IsReminderOn,
            ReminderMinutesBeforeStart: draft.ReminderMinutesBeforeStart,
            Organizer: draft.Organizer,
            Attendees: draft.Attendees,
            IsOnlineMeeting: draft.IsOnlineMeeting,
            OnlineMeetingProvider: draft.OnlineMeetingProvider,
            OnlineMeetingUrl: draft.OnlineMeetingUrl,
            ExternalLink: draft.ExternalLink,
            AttachmentReferences: draft.AttachmentReferences,
            IsSeriesMaster: draft.IsSeriesMaster,
            IsException: draft.IsException,
            SeriesMasterId: draft.SeriesMasterId,
            RecurrenceId: draft.RecurrenceId,
            IsMuted: draft.IsMuted,
            AllDayStartDate: draft.AllDayStartDate,
            AllDayEndDateExclusive: draft.AllDayEndDateExclusive)
        with { TimeZoneIdProvided = timeZoneIdProvided };

    private ExpandedEvent? ResolveSeriesOccurrence(EventEntity master, string? recurrenceId)
    {
        if (string.IsNullOrWhiteSpace(recurrenceId)
            || !DateTimeOffset.TryParse(
                recurrenceId,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AllowWhiteSpaces
                | System.Globalization.DateTimeStyles.AssumeUniversal
                | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var occurrenceStart))
        {
            return null;
        }

        var duration = master.DtEnd - master.DtStart;
        var windowStart = occurrenceStart.AddTicks(-1);
        var windowEnd = occurrenceStart.Add(duration).AddTicks(1);
        return _recurrence.ExpandEventsV2([master], windowStart, windowEnd)
            .FirstOrDefault(item => string.Equals(item.RecurrenceId, occurrenceStart.ToString("O"), StringComparison.Ordinal));
    }

    public async Task<List<EventEntity>> GetEventEntitiesAsync(
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        if (start >= end)
            return [];

        var candidates = await QueryEventCandidates(start, end)
            .OrderBy(e => e.DtStart)
            .ToListAsync(ct);

        // Open-ended archive exports operate on stored rows without expanding infinite series.
        if (start == DateTimeOffset.MinValue || end == DateTimeOffset.MaxValue)
            return candidates.Where(e => RecurrenceService.EventBoundsOverlap(e, start, end)).ToList();

        // A bounded export selects series by overlapping occurrences, then writes the
        // original DTSTART/RRULE once, even when only a moved override is in the window.
        var selected = new HashSet<Guid>();
        foreach (var occurrence in _recurrence.ExpandEventsV2(candidates, start, end))
        {
            selected.Add(occurrence.Entity.Id);
            if (occurrence.SeriesMasterId is { } masterId)
                selected.Add(masterId);
        }
        return candidates.Where(e => selected.Contains(e.Id)).ToList();
    }

    public async Task DeleteEventAsync(Guid id, CancellationToken ct)
        => await DeleteEventAsync(id, null, null, null, ct);

    public async Task DeleteEventAsync(Guid id, string? scope, CancellationToken ct)
        => await DeleteEventAsync(id, scope, null, null, ct);

    public async Task DeleteEventAsync(Guid id, string? scope, string? recurrenceId, CancellationToken ct)
        => await DeleteEventAsync(id, scope, recurrenceId, null, ct);

    public async Task DeleteEventAsync(Guid id, string? scope, string? recurrenceId, Guid? originalEventId, CancellationToken ct)
    {
        var isScopeThis = string.Equals(scope, "this", StringComparison.OrdinalIgnoreCase);
        var isScopeSeries = string.Equals(scope, "series", StringComparison.OrdinalIgnoreCase);
        EventEntity? entity = null;
        var originalEventIdValue = originalEventId.GetValueOrDefault();
        var hasOriginal = originalEventIdValue != Guid.Empty;
        var syntheticScopeThis = false;
        if (isScopeThis)
        {
            entity = await _db.Set<EventEntity>().IgnoreQueryFilters()
                .FirstOrDefaultAsync(e => e.Id == id && e.Calendar.UserId == UserId, ct);
        }
        if (entity is null && hasOriginal && (isScopeThis || isScopeSeries))
        {
            entity = await _db.Set<EventEntity>().IgnoreQueryFilters()
                .FirstOrDefaultAsync(e => e.Id == originalEventIdValue && e.Calendar.UserId == UserId, ct);
            syntheticScopeThis = isScopeThis && entity is not null && id != entity.Id;
        }
        entity ??= await _db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.Id == id && e.Calendar.UserId == UserId, ct)
            ?? throw new DomainException(02001, "日程不存在");
        if (entity.DeletedAt != null)
            return;

        var normalizedRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(recurrenceId);

        var operationId = Guid.NewGuid();
        var now = _timeProvider.GetUtcNow();

        void EnsureNotOutlook(EventEntity e, Guid calendarId, Guid? bindingId)
        {
            if (bindingId != null)
                throw new DomainException(02009, "Microsoft 日程必须通过确认写回流程删除。");
        }

        async Task EnsureCalendarNotOutlookBound(Guid calendarId)
        {
            var hasBinding = await _db.Set<OutlookCalendarBindingEntity>()
                .AnyAsync(b => b.PimCalendarId == calendarId, ct);
            if (hasBinding)
                throw new DomainException(02009, "Microsoft 日历的日程必须通过确认写回流程删除。");
        }

        // Pre-check for direct entity
        EnsureNotOutlook(entity, entity.CalendarId, entity.OutlookCalendarBindingId);
        await EnsureCalendarNotOutlookBound(entity.CalendarId);

        // If scope=series from exception, also check master binding
        EventEntity? resolvedMaster = null;
        if (entity.IsException && isScopeSeries && entity.SeriesMasterId.HasValue)
        {
            resolvedMaster = await _db.Set<EventEntity>().IgnoreQueryFilters()
                .FirstOrDefaultAsync(e => e.Id == entity.SeriesMasterId.Value && e.Calendar.UserId == UserId, ct);
            if (resolvedMaster != null && resolvedMaster.DeletedAt == null)
            {
                EnsureNotOutlook(resolvedMaster, resolvedMaster.CalendarId, resolvedMaster.OutlookCalendarBindingId);
                await EnsureCalendarNotOutlookBound(resolvedMaster.CalendarId);
            }
        }
        if (isScopeThis)
        {
            var recId = normalizedRecurrenceId;
            if (entity.IsException)
            {
                if (!entity.SeriesMasterId.HasValue)
                    throw new DomainException(02009, "例外缺少系列主事件");

                var exceptionMaster = await _db.Set<EventEntity>()
                    .FirstOrDefaultAsync(master => master.Id == entity.SeriesMasterId.Value
                        && master.Calendar.UserId == UserId, ct);
                if (exceptionMaster is null
                    || (!exceptionMaster.IsSeriesMaster && string.IsNullOrWhiteSpace(exceptionMaster.RRule)))
                    throw new DomainException(02009, "例外所属的系列主事件不存在或已无重复规则");
                if (hasOriginal && originalEventIdValue != exceptionMaster.Id)
                    throw new DomainException(02009, "发生项与指定系列主事件不匹配");
                if (!string.IsNullOrWhiteSpace(recId)
                    && !string.Equals(
                        RecurrenceService.StoredRecurrenceKey(recId),
                        RecurrenceService.StoredRecurrenceKey(entity.RecurrenceId),
                        StringComparison.Ordinal))
                    throw new DomainException(02009, "例外 RecurrenceId 与目标不一致");

                recId = entity.RecurrenceId;
                if (ResolveSeriesOccurrence(exceptionMaster, recId) is null)
                    throw new DomainException(02009, "例外不属于当前有效的重复系列");
            }
            else if (entity.IsSeriesMaster || !string.IsNullOrWhiteSpace(entity.RRule))
            {
                if (hasOriginal && originalEventIdValue != entity.Id)
                    throw new DomainException(02009, "发生项与指定系列主事件不匹配");
                if (string.IsNullOrWhiteSpace(recId))
                    throw new DomainException(02009, "删除单次需指定 RecurrenceId");

                var occurrence = ResolveSeriesOccurrence(entity, recId);
                if (occurrence is null || (syntheticScopeThis && occurrence.OccurrenceId != id))
                    throw new DomainException(02009, "单次删除目标不属于指定系列或重复时间无效");
            }
            else if (hasOriginal)
            {
                throw new DomainException(02009, "originalEventId 必须指向匹配的重复系列主事件");
            }

            if (entity.IsSeriesMaster || !string.IsNullOrWhiteSpace(entity.RRule))
            {
                if (string.IsNullOrEmpty(recId))
                    throw new DomainException(02009, "删除单次需指定 RecurrenceId");
                var existing = (await _db.Set<EventEntity>()
                    .Where(e => e.SeriesMasterId == entity.Id && e.IsException && e.DeletedAt == null
                        && e.Calendar.UserId == UserId)
                    .ToListAsync(ct))
                    .FirstOrDefault(e => string.Equals(
                        RecurrenceService.StoredRecurrenceKey(e.RecurrenceId),
                        recId,
                        StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.Status = "CANCELLED";
                    existing.UpdatedAt = NextEventUpdatedAt(existing);
                    entity.UpdatedAt = NextEventUpdatedAt(entity);
                    await _db.SaveChangesAsync(ct);
                    if (_audit != null)
                        await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", existing.Id,
                            new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "cancel-occurrence", ["affectedCount"] = "1" }, ct);
                    return;
                }
                DateTimeOffset occurrenceStart;
                if (!DateTimeOffset.TryParse(recId, out occurrenceStart))
                    occurrenceStart = entity.DtStart;
                var duration = entity.DtEnd - entity.DtStart;
                var cancelled = new EventEntity
                {
                    CalendarId = entity.CalendarId,
                    Uid = entity.Uid,
                    Title = entity.Title,
                    Description = entity.Description,
                    Location = entity.Location,
                    DtStart = occurrenceStart,
                    DtEnd = occurrenceStart.Add(duration),
                    IsException = true,
                    IsSeriesMaster = false,
                    SeriesMasterId = entity.Id,
                    RecurrenceId = recId,
                    RRule = null,
                    Status = "CANCELLED",
                    Source = entity.Source,
                };
                entity.UpdatedAt = NextEventUpdatedAt(entity);
                _db.Set<EventEntity>().Add(cancelled);
                await _db.SaveChangesAsync(ct);
                if (_audit != null)
                    await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", cancelled.Id,
                        new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "cancel-occurrence", ["affectedCount"] = "1" }, ct);
                return;
            }

            if (entity.IsException)
            {
                entity.Status = "CANCELLED";
                entity.UpdatedAt = NextEventUpdatedAt(entity);
                await TouchSeriesMasterAsync(entity, ct);
                await _db.SaveChangesAsync(ct);
                if (_audit != null)
                    await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", entity.Id,
                        new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "cancel-occurrence", ["affectedCount"] = "1" }, ct);
                return;
            }

            // Non-series entity with scope=this -> soft delete as fallback
            entity.DeletedAt = now;
            entity.DeletedByOperationId = operationId;
            entity.DeletedByOperationKind = "single-event";
            entity.UpdatedAt = NextEventUpdatedAt(entity);
            await _db.SaveChangesAsync(ct);
            if (_audit != null)
                await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", entity.Id,
                    new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "single-event", ["affectedCount"] = "1" }, ct);
            return;
        }

        // scope=series or null: soft-delete cascade
        void MarkDeleted(EventEntity e)
        {
            e.DeletedAt = now;
            e.DeletedByOperationId = operationId;
            e.DeletedByOperationKind = isScopeSeries ? "series" : (e.IsSeriesMaster ? "series" : "single-event");
            e.UpdatedAt = NextEventUpdatedAt(e);
        }

        if (entity.IsException && isScopeSeries)
        {
            if (entity.SeriesMasterId.HasValue)
            {
                var master = resolvedMaster ?? await _db.Set<EventEntity>().IgnoreQueryFilters()
                    .FirstOrDefaultAsync(e => e.Id == entity.SeriesMasterId.Value && e.Calendar.UserId == UserId, ct);
                if (master != null && master.DeletedAt == null)
                {
                    MarkDeleted(master);
                    var exceptions = await _db.Set<EventEntity>()
                        .Where(e => e.SeriesMasterId == master.Id && e.IsException && e.DeletedAt == null
                            && e.Calendar.UserId == UserId)
                        .ToListAsync(ct);
                    foreach (var ex in exceptions) MarkDeleted(ex);
                    if (entity.DeletedAt == null) MarkDeleted(entity);
                    await _db.SaveChangesAsync(ct);
                    if (_audit != null)
                        await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", master.Id,
                            new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "series", ["affectedCount"] = (1 + exceptions.Count).ToString() }, ct);
                    return;
                }
            }
            MarkDeleted(entity);
            await _db.SaveChangesAsync(ct);
            if (_audit != null)
                await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", entity.Id,
                    new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "single-event", ["affectedCount"] = "1" }, ct);
            return;
        }

        MarkDeleted(entity);
        if (entity.IsException)
            await TouchSeriesMasterAsync(entity, ct);
        if (entity.IsSeriesMaster)
        {
            var exceptions = await _db.Set<EventEntity>()
                .Where(e => e.SeriesMasterId == entity.Id && e.IsException && e.DeletedAt == null
                    && e.Calendar.UserId == UserId)
                .ToListAsync(ct);
            foreach (var ex in exceptions) MarkDeleted(ex);
            await _db.SaveChangesAsync(ct);
            if (_audit != null)
                await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", entity.Id,
                    new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "series", ["affectedCount"] = (1 + exceptions.Count).ToString() }, ct);
            return;
        }

        await _db.SaveChangesAsync(ct);
        if (_audit != null)
            await _audit.RecordSuccessAsync(UserId, "calendar.events.delete", "calendar_event", entity.Id,
                new Dictionary<string, string> { ["operationId"] = operationId.ToString(), ["operationKind"] = "single-event", ["affectedCount"] = "1" }, ct);
    }

    public async Task<int> DeleteEventsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var entities = await _db.Set<EventEntity>()
            .Where(e => ids.Contains(e.Id) && e.Calendar.UserId == UserId)
            .ToListAsync(ct);

        foreach (var entity in entities)
        {
            entity.DeletedAt = _timeProvider.GetUtcNow();
            entity.UpdatedAt = NextEventUpdatedAt(entity);
            if (entity.IsException)
                await TouchSeriesMasterAsync(entity, ct);
        }

        if (entities.Count > 0)
            await _db.SaveChangesAsync(ct);

        return entities.Count;
    }

    // --- Tasks ---
    public async Task<List<TaskResponse>> GetTasksAsync(bool? inbox, CancellationToken ct)
    {
        var query = _db.Set<TaskEntity>()
            .Where(t => t.UserId == UserId);

        if (inbox.HasValue)
            query = query.Where(t => t.IsInbox == inbox.Value);

        var tasks = await query.OrderBy(t => t.SortOrder).ToListAsync(ct);
        return tasks.Select(MapTask).ToList();
    }

    public async Task<TaskResponse> GetTaskAsync(Guid id, CancellationToken ct = default)
    {
        var task = await _db.Set<TaskEntity>()
            .AsNoTracking()
            .Include(item => item.SubTasks)
            .FirstOrDefaultAsync(item => item.Id == id && item.UserId == UserId, ct)
            ?? throw new DomainException(40401, "任务不存在");
        return MapTask(task);
    }

    public async Task<PagedResult<TaskResponse>> GetTasksPagedAsync(
        bool? inbox,
        string? search,
        Guid? calendarId,
        IReadOnlyList<string>? statuses,
        int? priority,
        DateTimeOffset? plannedFrom,
        DateTimeOffset? plannedTo,
        DateTimeOffset? dueFrom,
        DateTimeOffset? dueTo,
        Guid? taskBookId = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default,
        string? sortBy = null,
        bool withoutTaskBook = false,
        bool dueToday = false,
        bool plannedToday = false)
    {
        var statusFilter = NormalizeTaskStatusFilter(statuses);
        if (sortBy is not (null or TaskListSort.Due or TaskListSort.Priority))
            throw new DomainException(InvalidTaskQueryErrorCode, "任务排序方式只支持 due 或 priority");
        if (withoutTaskBook && taskBookId.HasValue)
            throw new DomainException(InvalidTaskQueryErrorCode, "未指定任务本与指定任务本不能同时筛选");

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var userId = UserId;
        // 今日已安排需要读取已删除的段。IgnoreQueryFilters 可作用于整条查询，
        // 因此对任务和关联本显式限定账号与有效记录。
        var query = _db.Set<TaskEntity>()
            .Where(t => t.UserId == userId && t.DeletedAt == null);

        // 独立本优先。兼容旧任务簿链接，保留原始 calendarId 查询及响应里的两个来源 ID。
        if (taskBookId.HasValue)
            query = query.Where(t =>
                (t.TaskBookId == taskBookId.Value && t.TaskBook != null
                    && t.TaskBook.UserId == userId && t.TaskBook.DeletedAt == null)
                || (t.TaskBookId == null && t.CalendarId == taskBookId.Value && t.Calendar != null
                    && t.Calendar.UserId == userId && t.Calendar.DeletedAt == null && t.Calendar.Kind == "task"));
        if (withoutTaskBook)
            query = query.Where(t => t.TaskBookId == null && (t.CalendarId == null
                || (t.Calendar != null && t.Calendar.UserId == userId && t.Calendar.DeletedAt == null
                    && t.Calendar.Kind == "calendar")));

        if (inbox.HasValue)
            query = query.Where(t => t.IsInbox == inbox.Value);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(t => t.Title.Contains(search));
        if (calendarId.HasValue)
            query = query.Where(t => t.CalendarId == calendarId.Value);
        if (statusFilter.Count > 0)
            query = query.Where(t => statusFilter.Contains(t.Status));
        if (priority.HasValue)
            query = query.Where(t => t.Priority == priority.Value);
        if (plannedFrom.HasValue)
            query = query.Where(t => t.DtStart >= plannedFrom.Value);
        if (plannedTo.HasValue)
            query = query.Where(t => t.DtStart <= plannedTo.Value);
        if (dueFrom.HasValue)
            query = query.Where(t => t.Due >= dueFrom.Value);
        if (dueTo.HasValue)
            query = query.Where(t => t.Due <= dueTo.Value);

        if (dueToday || plannedToday)
        {
            var day = BusinessDay.GetBusinessDate(_timeProvider.GetUtcNow());
            var (start, end) = BusinessDay.GetRangeUtc(day);
            if (dueToday)
                query = query.Where(t => t.Due >= start && t.Due < end);
            if (plannedToday)
                query = WithPlanInWindow(query, userId, start, end);
        }

        var totalCount = await query.CountAsync(ct);
        var totalPages = (int)Math.Ceiling(totalCount / (double)pageSize);
        if (page > totalPages)
            return new PagedResult<TaskResponse>([], page, pageSize, totalCount, totalPages);

        var ordered = sortBy switch
        {
            TaskListSort.Due => query.OrderBy(t => t.Due == null).ThenBy(t => t.Due)
                .ThenByDescending(t => t.Priority),
            TaskListSort.Priority => query.OrderByDescending(t => t.Priority)
                .ThenBy(t => t.Due == null).ThenBy(t => t.Due),
            // 旧版分页请求仍按完成状态、截止及手动顺序排列。
            _ => query.OrderBy(t => t.Status == TaskStatuses.Completed)
                .ThenBy(t => t.Due == null).ThenBy(t => t.Due).ThenBy(t => t.SortOrder),
        };
        var tasks = await ordered
            .ThenBy(t => t.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResult<TaskResponse>(
            tasks.Select(MapTask).ToList(),
            page,
            pageSize,
            totalCount,
            totalPages);
    }

    private IQueryable<TaskEntity> WithPlanInWindow(
        IQueryable<TaskEntity> tasks, Guid userId, DateTimeOffset start, DateTimeOffset end)
    {
        var history = _db.Set<TaskExecutionSegmentEntity>().IgnoreQueryFilters()
            .Where(s => s.UserId == userId);

        // EXISTS 保持一任务一行。仅历史主计划可回退，删除最后一段后不可重新命中；
        // CreateSegmentAsync 也会把补录的实际段回填到主时间，需排除该副本。
        return tasks.Where(t => history.Any(s => s.TaskId == t.Id && s.DeletedAt == null
                && s.Status == TaskSegmentStatuses.Planned && s.EndsAt > s.StartsAt
                && s.StartsAt < end && s.EndsAt > start)
            || (t.DtStart < end
                && (t.PlannedEnd == null ? t.DtStart >= start : t.PlannedEnd > start && t.PlannedEnd > t.DtStart)
                && !history.Any(s => s.TaskId == t.Id && (s.Status == TaskSegmentStatuses.Planned
                    || (s.StartsAt == t.DtStart && s.EndsAt == t.PlannedEnd)))));
    }

    public Task<TaskResponse> CreateTaskAsync(CreateTaskRequest request, CancellationToken ct)
    {
        if (request.CalendarId is not { } calendarId)
            return CreateTaskCoreAsync(request, ct);

        // A caller that already owns a durable transaction (for example note-task confirmation)
        // must not nest another BeginTransaction: the production retry strategy rejects it.
        // The calendar advisory lock still composes with whole-calendar deletion.
        if (_db.Database.CurrentTransaction is not null)
            return CreateTaskInExistingTransactionAsync(calendarId, request, ct);

        // 复审第 4 轮 I1：建任务时若指定了任务簿，必须与「整本删除」互斥 ——
        // 否则删除方物化任务集合之后新建的任务会逃过整本删除，留下「已删簿 + 活任务 + 在跑的计时」。
        // 锁内重查父簿仍然走软删过滤器，删除已提交时这里会 404（日历不存在）。
        return TaskRowLock.WithCalendarLockAsync(
            _db, calendarId, () => CreateTaskCoreAsync(request, ct), ct);
    }

    private async Task<TaskResponse> CreateTaskInExistingTransactionAsync(
        Guid calendarId, CreateTaskRequest request, CancellationToken ct)
    {
        await TaskRowLock.AcquireCalendarLockAsync(_db, calendarId, ct);
        return await CreateTaskCoreAsync(request, ct);
    }

    private async Task<TaskResponse> CreateTaskCoreAsync(CreateTaskRequest request, CancellationToken ct)
    {
        if (request.CalendarId.HasValue)
        {
            var calendar = await _db.Set<CalendarEntity>()
                .FirstOrDefaultAsync(c => c.Id == request.CalendarId.Value && c.UserId == UserId, ct)
                ?? throw new DomainException(02003, "日历不存在");
        }

        if (request.TaskBookId.HasValue)
        {
            var book = await _db.Set<TaskBookEntity>()
                .FirstOrDefaultAsync(b => b.Id == request.TaskBookId.Value && b.UserId == UserId, ct)
                ?? throw new DomainException(02003, "任务本不存在");
        }

        var due = NormalizeToUtc(request.Due);
        var dtStart = NormalizeToUtc(request.DtStart);
        var plannedEnd = NormalizeToUtc(request.PlannedEnd);
        var estimatedDuration = ParseEstimatedDuration(request.EstimatedDuration);
        var minimumSegment = ParseDuration(request.MinimumSegment);

        ValidateTaskRange(dtStart, plannedEnd);

        ManualDescriptionValidator.EnsureSafe(request.Description);

        // 工单 03 D1.1：CreateTaskRequest.status 此前被**静默忽略**（任何值都不会落库），
        // 而契约里又声明了该字段。现在改为「校验 + 真正写入」：集合外 → 400，
        // 不传 → 仍是历史默认 NEEDS-ACTION。
        var status = request.Status ?? TaskStatuses.NeedsAction;
        ValidateTaskStatus(status);

        var task = new TaskEntity
        {
            UserId = UserId,
            CalendarId = request.CalendarId,
            TaskBookId = request.TaskBookId,
            Uid = Guid.NewGuid().ToString() + "@pim",
            Title = request.Title,
            Description = request.Description,
            Priority = request.Priority,
            PercentComplete = request.PercentComplete ?? 0,
            Due = due,
            EstimatedDuration = estimatedDuration,
            MinimumSegment = minimumSegment,
            IsInbox = request.CalendarId is null && !dtStart.HasValue,
            DtStart = dtStart,
            PlannedEnd = plannedEnd,
            Status = status,
            CompletedAt = status == TaskStatuses.Completed ? _timeProvider.GetUtcNow() : null
        };

        _db.Set<TaskEntity>().Add(task);
        await _db.SaveChangesAsync(ct);
        if (status == TaskStatuses.Completed)
            await NotifyTaskCompletedAsync(task, ct);
        return MapTask(task);
    }

    public async Task<TaskResponse> UpdateTaskAsync(Guid id, UpdateTaskRequest request, CancellationToken ct)
    {
        // 先校验再改写：非法状态在**任何字段被写入之前**就 400（AC-1）。
        if (request.Status is not null)
            ValidateTaskStatus(request.Status);

        // 复审 I2：写状态时与计时动作（timer/start|pause|stop）共用同一把任务级锁，
        // 整个工作单元（读任务 → 改写 → 闭合在跑的段 → 保存）都在锁与同一事务内，
        // 否则会出现「COMPLETED 但 ends_at IS NULL」。不写状态时不加锁（避免无谓事务）。
        // 任务锁**总是**要取（工单 #17 / F3）：
        // 「把任务迁出某本簿」也是对簿成员集合的修改，必须与「整本删除」互斥 ——
        // 删除方会「先锁簿、再锁候选成员、然后重读成员集合」，只有迁出方也持有该任务的锁，
        // 删除方重读时才不会拿到已经迁走的陈旧成员（否则会把已迁出的任务一起软删）。
        // 指定了目标簿时再叠一把簿锁（迁入 = 改簿的成员集合，与整本删除互斥，见 CreateTaskAsync）。
        return await TaskRowLock.WithTaskAndCalendarLocksAsync(
            _db,
            new[] { id },
            request.CalendarId,
            () => UpdateTaskCoreAsync(id, request, ct),
            ct);
    }

    private async Task<TaskResponse> UpdateTaskCoreAsync(Guid id, UpdateTaskRequest request, CancellationToken ct)
    {
        var task = await _db.Set<TaskEntity>()
            .FirstOrDefaultAsync(t => t.Id == id && t.UserId == UserId, ct)
            ?? throw new DomainException(02004, "任务不存在");

        // Validate the merged task before mutating the tracked entity.
        var titleProvided = request.WasProvided(nameof(UpdateTaskRequest.Title));
        if (titleProvided && string.IsNullOrWhiteSpace(request.Title))
            throw new DomainException(InvalidTaskUpdateErrorCode, "任务标题不能为空；如只想修改其他字段，请不要传 title。");
        if (titleProvided && request.Title!.Length > 255)
            throw new DomainException(InvalidTaskUpdateErrorCode, "任务标题不能超过 255 个字符。");
        var priorityProvided = request.WasProvided(nameof(UpdateTaskRequest.Priority));
        if (priorityProvided && request.Priority is null)
            throw new DomainException(InvalidTaskUpdateErrorCode, "priority 不能为 null；省略该字段表示保留原值。");
        var percentCompleteProvided = request.WasProvided(nameof(UpdateTaskRequest.PercentComplete));
        if (percentCompleteProvided && request.PercentComplete is null)
            throw new DomainException(InvalidTaskUpdateErrorCode, "percentComplete 不能为 null；省略该字段表示保留原值。");

        Guid? calendarId = null;
        var calendarIdProvided = request.WasProvided(nameof(UpdateTaskRequest.CalendarId));
        if (calendarIdProvided)
        {
            calendarId = request.CalendarId;
            if (calendarId.HasValue)
            {
                _ = await _db.Set<CalendarEntity>()
                    .FirstOrDefaultAsync(c => c.Id == calendarId.Value && c.UserId == UserId, ct)
                    ?? throw new DomainException(02003, "日历不存在");
            }
        }

        var dueProvided = request.WasProvided(nameof(UpdateTaskRequest.Due));
        var due = dueProvided ? NormalizeToUtc(request.Due) : task.Due;
        var estimatedDurationProvided = request.WasProvided(nameof(UpdateTaskRequest.EstimatedDuration));
        var estimatedDuration = estimatedDurationProvided
            ? ParseEstimatedDuration(request.EstimatedDuration)
            : task.EstimatedDuration;
        var minimumSegmentProvided = request.WasProvided(nameof(UpdateTaskRequest.MinimumSegment));
        var minimumSegment = minimumSegmentProvided ? ParseDuration(request.MinimumSegment) : task.MinimumSegment;

        var dtStartProvided = request.WasProvided(nameof(UpdateTaskRequest.DtStart));
        var finalStart = dtStartProvided ? NormalizeToUtc(request.DtStart) : task.DtStart;
        var plannedEndProvided = request.WasProvided(nameof(UpdateTaskRequest.PlannedEnd));
        var finalEnd = plannedEndProvided
            ? request.PlannedEnd?.ToUniversalTime()
            : task.PlannedEnd;

        ValidateTaskRange(finalStart, finalEnd);

        var descriptionProvided = request.WasProvided(nameof(UpdateTaskRequest.Description));
        if (descriptionProvided)
            ManualDescriptionValidator.EnsureSafe(request.Description);

        var statusProvided = request.WasProvided(nameof(UpdateTaskRequest.Status));
        if (statusProvided && request.Status is not null)
            ValidateTaskStatus(request.Status);

        var taskBookIdProvided = request.WasProvided(nameof(UpdateTaskRequest.TaskBookId));
        if (taskBookIdProvided && request.TaskBookId.HasValue)
        {
            _ = await _db.Set<TaskBookEntity>()
                .FirstOrDefaultAsync(b => b.Id == request.TaskBookId.Value && b.UserId == UserId, ct)
                ?? throw new DomainException(02003, "任务本不存在");
        }

        if (titleProvided)
            task.Title = request.Title!;
        if (descriptionProvided)
            task.Description = request.Description;
        if (priorityProvided)
            task.Priority = request.Priority!.Value;
        task.Due = due;
        task.EstimatedDuration = estimatedDuration;
        task.MinimumSegment = minimumSegment;
        task.DtStart = finalStart;
        if (plannedEndProvided)
            task.PlannedEnd = finalEnd;
        if (calendarIdProvided)
            task.CalendarId = calendarId;
        if (taskBookIdProvided)
            task.TaskBookId = request.TaskBookId;
        if (percentCompleteProvided)
            task.PercentComplete = request.PercentComplete!.Value;
        if ((dtStartProvided && finalStart.HasValue) || (calendarIdProvided && calendarId.HasValue))
            task.IsInbox = false;
        var notifyCompleted = false;
        if (statusProvided && request.Status is not null)
        {
            var statusChangedAt = _timeProvider.GetUtcNow();
            var wasCompleted = task.Status == TaskStatuses.Completed;
            task.Status = request.Status;
            // 与批量更新（BatchUpdateTasksAsync）口径对齐：离开 COMPLETED 时不再留着旧的完成时刻。
            task.CompletedAt = request.Status == TaskStatuses.Completed ? statusChangedAt : null;
            if (TaskStatuses.IsTerminal(request.Status))
            {
                await RunningSegments.CloseAllAsync(
                    _db,
                    new[] { task.Id },
                    SegmentTerminalStatus(request.Status),
                    statusChangedAt,
                    ct);
            }
            if (!wasCompleted && request.Status == TaskStatuses.Completed)
                notifyCompleted = true;
        }
        task.UpdatedAt = _timeProvider.GetUtcNow();

        await _db.SaveChangesAsync(ct);
        if (notifyCompleted)
            await NotifyTaskCompletedAsync(task, ct);
        return MapTask(task);
    }

    public async Task<TaskResponse> PlanTaskAsync(Guid id, PlanTaskRequest request, CancellationToken ct = default)
    {
        var task = await _db.Set<TaskEntity>()
            .FirstOrDefaultAsync(t => t.Id == id && t.UserId == UserId, ct)
            ?? throw new DomainException(02004, "任务不存在");

        var start = request.PlannedStart.ToUniversalTime();
        var end = request.PlannedEnd?.ToUniversalTime();

        ValidateTaskRange(start, end);

        var estimatedDuration = request.EstimatedDuration is not null
            ? ParseEstimatedDuration(request.EstimatedDuration)
            : task.EstimatedDuration;

        task.DtStart = start;
        task.PlannedEnd = end;
        if (request.EstimatedDuration is not null)
            task.EstimatedDuration = estimatedDuration;
        task.IsInbox = false;
        task.UpdatedAt = _timeProvider.GetUtcNow();

        await _db.SaveChangesAsync(ct);
        return MapTask(task);
    }

    public async Task<CalendarOperationResult> BatchUpdateTasksAsync(
        BatchTaskUpdateRequest request,
        CancellationToken ct = default)
    {
        var ids = request.Ids?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList() ?? new List<Guid>();
        var operationId = Guid.NewGuid();

        // 复审 I3：白名单校验必须发生在**所有早期成功返回之前** ——
        // 否则 {"ids":[],"status":"DOING"} 会返回 200「没有更新任务」而不是 02057，
        // 「三个入口非法值一律 400」就不成立。
        if (request.Status is not null)
            ValidateTaskStatus(request.Status);

        // 复审 I2：写状态时在任务级锁内完成「查开放段 → 写状态 → 闭合」（整个工作单元同一事务）。
        // 批量迁入/迁出同样改簿成员集合 → 总是取这些任务的锁；指定目标簿时再叠簿锁
        // （理由见 UpdateTaskAsync 的说明，工单 #17 / F3）。
        return await TaskRowLock.WithTaskAndCalendarLocksAsync(
            _db,
            ids,
            request.CalendarId,
            () => BatchUpdateTasksCoreAsync(request, ids, operationId, ct),
            ct);
    }

    private async Task<CalendarOperationResult> BatchUpdateTasksCoreAsync(
        BatchTaskUpdateRequest request,
        IReadOnlyList<Guid> ids,
        Guid operationId,
        CancellationToken ct)
    {

        if (ids.Count == 0)
        {
            return new CalendarOperationResult(
                "calendar.tasks.batch_update",
                operationId,
                0,
                Array.Empty<Guid>(),
                Array.Empty<CalendarOperationSample>(),
                "没有更新任务");
        }

        if (request.Status is null && !request.Priority.HasValue && !request.CalendarId.HasValue)
        {
            return new CalendarOperationResult(
                "calendar.tasks.batch_update",
                operationId,
                0,
                Array.Empty<Guid>(),
                Array.Empty<CalendarOperationSample>(),
                "没有更新任务");
        }

        CalendarEntity? targetCalendar = null;
        if (request.CalendarId.HasValue)
        {
            targetCalendar = await _db.Set<CalendarEntity>()
                .FirstOrDefaultAsync(c => c.Id == request.CalendarId.Value && c.UserId == UserId, ct)
                ?? throw new DomainException(02003, "日历不存在");
        }

        var tasks = await _db.Set<TaskEntity>()
            .Include(t => t.Calendar)
            .Where(t => t.UserId == UserId && ids.Contains(t.Id))
            .ToListAsync(ct);
        var now = _timeProvider.GetUtcNow();

        if (request.Status is not null && TaskStatuses.IsTerminal(request.Status))
        {
            // 一次闭合本批次所有开放段，保证「段在跑但状态已完成」不可能出现（D3 / AC-8）。
            await RunningSegments.CloseAllAsync(
                _db,
                tasks.Select(t => t.Id).ToList(),
                SegmentTerminalStatus(request.Status),
                now,
                ct);
        }

        var newlyCompleted = new List<TaskEntity>();
        foreach (var task in tasks)
        {
            if (request.Status is not null)
            {
                var wasCompleted = task.Status == TaskStatuses.Completed;
                task.Status = request.Status;
                task.CompletedAt = request.Status == TaskStatuses.Completed ? now : null;
                if (!wasCompleted && request.Status == TaskStatuses.Completed)
                    newlyCompleted.Add(task);
            }

            if (request.Priority.HasValue)
                task.Priority = request.Priority.Value;

            if (request.CalendarId.HasValue)
            {
                task.CalendarId = targetCalendar!.Id;
                task.Calendar = targetCalendar;
                task.IsInbox = false;
            }

            task.UpdatedAt = now;
        }

        if (tasks.Count > 0)
        {
            await _db.SaveChangesAsync(ct);
            foreach (var completed in newlyCompleted)
                await NotifyTaskCompletedAsync(completed, ct);
        }

        if (tasks.Count == 0)
        {
            return new CalendarOperationResult(
                "calendar.tasks.batch_update",
                operationId,
                0,
                Array.Empty<Guid>(),
                Array.Empty<CalendarOperationSample>(),
                "没有更新任务");
        }

        return new CalendarOperationResult(
            "calendar.tasks.batch_update",
            operationId,
            tasks.Count,
            tasks.Select(t => t.Id).ToList(),
            tasks.Take(5).Select(t => new CalendarOperationSample(
                t.Id,
                "task",
                t.Title,
                t.DtStart,
                t.PlannedEnd,
                t.Calendar?.Name)).ToList(),
            "已更新任务");
    }

    public async Task MoveTaskAsync(Guid id, MoveTaskRequest request, CancellationToken ct)
    {
        var task = await _db.Set<TaskEntity>()
            .FirstOrDefaultAsync(t => t.Id == id && t.UserId == UserId, ct)
            ?? throw new DomainException(02004, "任务不存在");

        var newStart = request.ScheduledStart?.ToUniversalTime() ?? task.DtStart;
        DateTimeOffset? newEnd;
        if (request.PlannedEnd.HasValue)
            newEnd = request.PlannedEnd.Value.ToUniversalTime();
        else if (request.Duration.HasValue && request.ScheduledStart.HasValue)
            newEnd = request.ScheduledStart.Value.ToUniversalTime().Add(request.Duration.Value);
        else
            newEnd = task.PlannedEnd;

        if (request.ScheduledStart is not null || request.PlannedEnd is not null)
            ValidateTaskRange(newStart, newEnd);

        if (request.ScheduledStart.HasValue)
        {
            task.DtStart = newStart;
            task.IsInbox = false;
        }

        if (request.NewSortOrder.HasValue)
            task.SortOrder = request.NewSortOrder.Value;

        if (request.PlannedEnd.HasValue)
            task.PlannedEnd = newEnd;
        else if (request.Duration.HasValue && request.ScheduledStart.HasValue)
            task.PlannedEnd = newEnd;

        task.UpdatedAt = _timeProvider.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteTaskAsync(Guid id, CancellationToken ct)
    {
        var task = await _db.Set<TaskEntity>()
            .FirstOrDefaultAsync(t => t.Id == id && t.UserId == UserId, ct)
            ?? throw new DomainException(02004, "任务不存在");

        task.DeletedAt = _timeProvider.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    private static (
        DateTimeOffset Start,
        DateTimeOffset End,
        DateOnly? AllDayStart,
        DateOnly? AllDayEnd) NormalizeEventTimes(
        bool isAllDay,
        DateTimeOffset start,
        DateTimeOffset end,
        DateOnly? allDayStart,
        DateOnly? allDayEnd,
        string? timeZoneId,
        EventEntity? existing)
    {
        if (!isAllDay)
        {
            var startUtc = start.ToUniversalTime();
            var endUtc = end.ToUniversalTime();
            if (endUtc <= startUtc)
                throw new DomainException(02010, "结束时间必须晚于开始时间");
            return (startUtc, endUtc, null, null);
        }

        var existingHasAllDayDates = existing is
            { IsAllDay: true, AllDayStartDate: not null, AllDayEndDateExclusive: not null }
            && (allDayStart ?? existing.AllDayStartDate) == existing.AllDayStartDate
            && (allDayEnd ?? existing.AllDayEndDateExclusive) == existing.AllDayEndDateExclusive;
        var preserveExistingBounds = existingHasAllDayDates
            && SameResolvedTimeZone(timeZoneId, existing!)
            && SameInstant(start, existing!.DtStart)
            && SameInstant(end, existing.DtEnd);

        DateOnly startDate;
        DateOnly endDate;
        if (allDayStart.HasValue || allDayEnd.HasValue)
        {
            if (!allDayStart.HasValue || !allDayEnd.HasValue)
                throw new DomainException(02009, "全天事件必须同时提供 allDayStartDate 与 allDayEndDateExclusive。");
            startDate = allDayStart.Value;
            endDate = allDayEnd.Value;
        }
        else if (existingHasAllDayDates)
        {
            startDate = existing!.AllDayStartDate!.Value;
            endDate = existing.AllDayEndDateExclusive!.Value;
        }
        else if (existing is { IsAllDay: true, AllDayStartDate: null, AllDayEndDateExclusive: null }
                 && !allDayStart.HasValue
                 && !allDayEnd.HasValue
                 && SameResolvedTimeZone(timeZoneId, existing)
                 && SameInstant(start, existing.DtStart)
                 && SameInstant(end, existing.DtEnd))
        {
            return (existing.DtStart, existing.DtEnd, null, null);
        }
        else
        {
            throw new DomainException(02009, "全天事件必须提供 allDayStartDate 与 allDayEndDateExclusive；服务端不从 dtStart/dtEnd 推断日期。");
        }

        if (endDate <= startDate)
            throw new DomainException(02009, "全天事件的排他结束日期必须晚于开始日期。");

        if (preserveExistingBounds)
            return (existing!.DtStart, existing.DtEnd, startDate, endDate);

        // The caller already applied omission semantics. A cleared or unmapped source
        // must use the same display-day boundaries as the subsequent list query.
        var resolvedZone = EventTimeZoneResolver.Resolve(timeZoneId, null).Zone
            ?? EventTimeZoneResolver.DisplayZone;
        var normalizedStart = EventTimeZoneResolver.StartOfLocalDate(
            startDate, resolvedZone, resolvedZone.GetUtcOffset(startDate.ToDateTime(TimeOnly.MinValue)));
        var normalizedEnd = EventTimeZoneResolver.StartOfLocalDate(
            endDate, resolvedZone, resolvedZone.GetUtcOffset(endDate.ToDateTime(TimeOnly.MinValue)));
        return (normalizedStart, normalizedEnd, startDate, endDate);
    }

    private static bool SameInstant(DateTimeOffset value, DateTimeOffset? existing)
        => existing.HasValue && existing.Value.UtcDateTime == value.UtcDateTime;

    private static bool SameResolvedTimeZone(string? requested, EventEntity existing)
    {
        var requestedZone = EventTimeZoneResolver.Resolve(requested, requested);
        var existingZone = EventTimeZoneResolver.Resolve(
            existing.TimeZoneId,
            existing.SourceTimeZoneId,
            existing.OriginalStartTimeZone);
        if (requestedZone.Id is not null && existingZone.Id is not null)
            return string.Equals(requestedZone.Id, existingZone.Id, StringComparison.Ordinal);
        return string.Equals(requestedZone.SourceId, existingZone.SourceId, StringComparison.Ordinal);
    }

    private static (string? Id, string? SourceId) NormalizeEventTimeZone(
        string? raw,
        string? sourceId = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (string.IsNullOrWhiteSpace(sourceId))
                return (null, null);
            raw = sourceId;
        }

        var source = sourceId ?? raw;
        if (source.Length > 100)
            throw new DomainException(02009, "TimeZoneId/sourceTimeZoneId 长度不能超过 100 个字符。");

        var resolved = EventTimeZoneResolver.Resolve(raw, source);
        return (resolved.Id, source);
    }

    private static void ApplyAllDayFields(
        EventEntity entity,
        bool isAllDay,
        DateOnly? start,
        DateOnly? end)
    {
        entity.IsAllDay = isAllDay;
        entity.AllDayStartDate = isAllDay ? start : null;
        entity.AllDayEndDateExclusive = isAllDay ? end : null;
    }

    private static void ApplyTimeZoneFields(
        EventEntity entity,
        string? timeZoneId,
        string? sourceTimeZoneId)
    {
        entity.TimeZoneId = timeZoneId;
        entity.SourceTimeZoneId = sourceTimeZoneId;
    }

    private static void ValidateNativeAttachmentKinds(IReadOnlyList<EventAttachmentReferenceDto>? references)
    {
        if (references?.Any(reference => !string.Equals(reference.Kind, "pimFile", StringComparison.OrdinalIgnoreCase)) == true)
            throw new DomainException(02009, "Outlook 附件引用只能由服务器同步写入。");
    }

    private async Task<EventResponse> SaveEventAsync(
        EventEntity target,
        CancellationToken ct,
        OutlookWritebackOperationEntity? patchOperation = null)
    {
        var response = EventResponseMapper.Map(target);
        if (target.IsException && target.SeriesMasterId is { } responseMasterId)
        {
            var seriesMaster = _db.ChangeTracker.Entries<EventEntity>()
                .Select(entry => entry.Entity)
                .FirstOrDefault(master => master.Id == responseMasterId);
            if (seriesMaster is not null)
                response = response with { UpdatedAt = seriesMaster.UpdatedAt };
        }

        if (patchOperation is not null)
        {
            response = response with { ClientOperationId = patchOperation.ClientOperationId };
            patchOperation.ResultEventId = target.Id;
            patchOperation.ResultStatus = "updated";
            patchOperation.ResultJson = JsonSerializer.Serialize(
                new OutlookWriteResult(
                    "updated", response, ClientOperationId: patchOperation.ClientOperationId),
                WriteResultJsonOptions);
            patchOperation.CompletedAt = _timeProvider.GetUtcNow();
            patchOperation.UpdatedAt = patchOperation.CompletedAt.Value;
            if (_db.Entry(patchOperation).State == EntityState.Detached)
                _db.Set<OutlookWritebackOperationEntity>().Add(patchOperation);
        }

        try
        {
            await _attachments.SaveEventChangesAsync(UserId, ct);
        }
        catch
        {
            // 校验针对实际落库的主项或例外。失败的草稿不能随同一上下文的下一次保存写入。
            _db.Entry(target).State = EntityState.Detached;
            if (target.IsException && target.SeriesMasterId is { } seriesMasterId)
            {
                var masterEntry = _db.ChangeTracker.Entries<EventEntity>()
                    .FirstOrDefault(entry => entry.Entity.Id == seriesMasterId);
                if (masterEntry is not null)
                {
                    var updatedAt = masterEntry.Property(entity => entity.UpdatedAt);
                    updatedAt.CurrentValue = updatedAt.OriginalValue;
                    updatedAt.IsModified = false;
                }
            }
            if (patchOperation is not null
                && _db.Entry(patchOperation).State == EntityState.Added)
                _db.Entry(patchOperation).State = EntityState.Detached;
            throw;
        }
        return response;
    }

    private DateTimeOffset NextEventUpdatedAt(EventEntity entity)
    {
        var now = _timeProvider.GetUtcNow();
        return now > entity.UpdatedAt ? now : entity.UpdatedAt.AddMilliseconds(1);
    }

    private async Task TouchSeriesMasterAsync(EventEntity entity, CancellationToken ct)
    {
        if (!entity.IsException || entity.SeriesMasterId is not { } seriesMasterId)
            return;

        var master = await _db.Set<EventEntity>()
            .FirstOrDefaultAsync(candidate => candidate.Id == seriesMasterId
                && candidate.Calendar.UserId == UserId, ct);
        if (master is not null)
            master.UpdatedAt = NextEventUpdatedAt(master);
    }

    private static void ApplyUnifiedFields(EventEntity entity, CreateEventRequest request)
    {
        entity.DescriptionFormat = request.DescriptionFormat;
        entity.ShowAs = request.ShowAs;
        entity.Importance = request.Importance;
        entity.Sensitivity = request.Sensitivity;
        entity.CategoriesJson = EventFieldCodec.SerializeCategories(request.Categories);
        entity.IsReminderOn = request.IsReminderOn ?? false;
        entity.ReminderMinutesBeforeStart = request.IsReminderOn == true ? request.ReminderMinutesBeforeStart : null;
        entity.OrganizerJson = EventFieldCodec.SerializePerson(request.Organizer);
        entity.AttendeesJson = EventFieldCodec.SerializeAttendees(request.Attendees);
        entity.IsOnlineMeeting = request.IsOnlineMeeting ?? false;
        entity.OnlineMeetingProvider = request.OnlineMeetingProvider;
        entity.OnlineMeetingUrl = request.OnlineMeetingUrl;
        entity.ExternalLink = request.ExternalLink;
        entity.AttachmentReferencesJson = EventFieldCodec.SerializeAttachments(request.AttachmentReferences);
        // 三态整体替换：true/false 是显式设定，null 是「未指定」（生效值取日历本默认）
        entity.IsMuted = request.IsMuted;
    }

    private static void ApplyUnifiedFields(EventEntity entity, UpdateEventRequest request)
    {
        entity.DescriptionFormat = request.DescriptionFormat;
        entity.ShowAs = request.ShowAs;
        entity.Importance = request.Importance;
        entity.Sensitivity = request.Sensitivity;

        if (request.Categories is not null)
            entity.CategoriesJson = EventFieldCodec.SerializeCategories(request.Categories);
        if (request.Attendees is not null)
            entity.AttendeesJson = EventFieldCodec.SerializeAttendees(request.Attendees);
        if (request.AttachmentReferences is not null)
            entity.AttachmentReferencesJson = EventFieldCodec.SerializeAttachments(request.AttachmentReferences);

        if (request.IsReminderOn.HasValue)
        {
            entity.IsReminderOn = request.IsReminderOn.Value;
            entity.ReminderMinutesBeforeStart = request.IsReminderOn.Value
                ? request.ReminderMinutesBeforeStart
                : null;
        }
        else if (request.ReminderMinutesBeforeStart.HasValue)
        {
            entity.ReminderMinutesBeforeStart = request.ReminderMinutesBeforeStart;
        }

        entity.OrganizerJson = EventFieldCodec.SerializePerson(request.Organizer);
        if (request.IsOnlineMeeting.HasValue)
            entity.IsOnlineMeeting = request.IsOnlineMeeting.Value;
        entity.OnlineMeetingProvider = request.OnlineMeetingProvider;
        entity.OnlineMeetingUrl = request.OnlineMeetingUrl;
        entity.ExternalLink = request.ExternalLink;
        // PUT 是整体替换（与 ShowAs/Importance 一致）：省略/null 即回到「未指定」
        entity.IsMuted = request.IsMuted;
    }

    private static string? FormatDuration(TimeSpan? duration) =>
        duration is not null ? duration.Value.ToString("c") : null;

    private static TimeSpan? ParseDuration(string? value)
    {
        if (value is null) return null;
        try { return System.Xml.XmlConvert.ToTimeSpan(value); }
        catch (FormatException) { }
        catch (OverflowException) { }

        if (System.TimeSpan.TryParseExact(value, "c", System.Globalization.CultureInfo.InvariantCulture, out var fallback))
            return fallback;

        throw new DomainException(02009, $"时长格式无效：{value}。请使用 ISO 8601 格式，例如 PT1H30M。");
    }

    private static DateTimeOffset? NormalizeToUtc(DateTimeOffset? dt) =>
        dt?.ToUniversalTime();

    private static void ValidateTaskRange(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start.HasValue && end.HasValue && end.Value <= start.Value)
            throw new DomainException(02010, "结束时间必须晚于开始时间");
    }

    /// <summary>
    /// 工单 03 D1.1：任务状态收敛为受控值域。集合外的值**明确拒绝**（02057 → HTTP 400，
    /// 走既有 <c>ApiResponse</c> 包络），不再静默写入任意 ≤20 字符的字符串。
    /// 错误信息带上允许值，便于 MCP / 脚本调用方自助修正。
    /// </summary>
    private static void ValidateTaskStatus(string status)
    {
        if (!TaskStatuses.IsValid(status))
        {
            throw new DomainException(
                InvalidTaskStatusErrorCode,
                $"任务状态 '{status}' 无效；允许值：{string.Join(", ", TaskStatuses.All)}");
        }
    }

    /// <summary>
    /// R04：任务状态筛选支持 OR 多选。空集合/全空值保持历史「不筛选」；一旦混入
    /// 空元素或任意非法值，整单以 02057 拒绝，绝不部分执行。重复值静默去重。
    /// 大小写与前后空格保持严格匹配，不做 trim。
    /// </summary>
    private static IReadOnlyList<string> NormalizeTaskStatusFilter(IReadOnlyList<string>? statuses)
    {
        if (statuses is null || statuses.Count == 0)
            return Array.Empty<string>();

        var nonBlank = statuses.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (nonBlank.Count == 0)
            return Array.Empty<string>();
        if (nonBlank.Count != statuses.Count)
        {
            throw new DomainException(
                InvalidTaskStatusErrorCode,
                $"任务状态筛选不能混用空值与有效状态；允许值：{string.Join(", ", TaskStatuses.All)}");
        }

        foreach (var status in nonBlank)
            ValidateTaskStatus(status);

        return nonBlank.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 任务终态 → 被中止的执行段状态：任务取消 → 段 cancelled；任务完成 → 段 completed。
    /// 闭合动作本身在 <see cref="RunningSegments.Close"/>（与计时路径共用一份实现）。
    /// </summary>
    internal static string SegmentTerminalStatus(string taskStatus)
        => taskStatus == TaskStatuses.Cancelled
            ? TaskSegmentStatuses.Cancelled
            : TaskSegmentStatuses.Completed;

    private async Task NotifyTaskCompletedAsync(TaskEntity task, CancellationToken ct)
    {
        if (_notificationEvents is null || task.CompletedAt is null) return;
        try
        {
            _ = await _notificationEvents.TryEnqueueAsync(
                task.UserId,
                NotificationEventDrafts.TaskCompleted(
                    task.Id, task.CompletedAt.Value, task.Title),
                ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger?.LogWarning(
                "Task completion notification could not be enqueued ({ErrorType})",
                error.GetType().Name);
        }
    }

    private static TimeSpan? ParseEstimatedDuration(string? value)
    {
        var parsed = ParseDuration(value);
        if (parsed.HasValue && parsed.Value < TimeSpan.FromMinutes(1))
            throw new DomainException(02011, "预计时长至少为 1 分钟");
        return parsed;
    }

    private static TaskResponse MapTask(TaskEntity t) =>
        new(t.Id, t.CalendarId, t.Uid, t.Title, t.Description,
            t.Priority,
            FormatDuration(t.EstimatedDuration),
            FormatDuration(t.MinimumSegment),
            t.DtStart, t.Due, t.Status, t.IsInbox, t.SortOrder,
            t.SubTasks.Select(MapTask).ToList(), t.PlannedEnd, t.TaskBookId, t.PercentComplete,
            t.CreatedAt, t.UpdatedAt);

    // 真库回放修复：确保周期展开按 Asia/Shanghai 本地日期去重，避免跨时区重复
    private static DateTimeOffset NormalizeRecurrenceStart(DateTimeOffset start, TimeZoneInfo? tz = null)
    {
        tz ??= TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        try
        {
            var local = TimeZoneInfo.ConvertTime(start, tz);
            if (tz.IsInvalidTime(local.DateTime))
                local = local.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(local.DateTime, tz);
        }
        catch
        {
            return start;
        }
    }
}
