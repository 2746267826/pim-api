using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

public sealed class OutlookCalendarSyncService
{
    private const string AttachmentHydrationPendingState = "attachments-pending";
    private const string AttachmentHydratedEmptyState = "attachments-hydrated-empty";

    /// <summary>
    /// 跟随删除（远端日历消失）使用的操作类型。与手动删除日历的 <c>calendar-book</c> 区分开，
    /// 便于回收站/审计区分数据来源（#309 需求 4 的"留痕"）。
    /// </summary>
    public const string MirrorDeleteOperationKind = "outlook-remote-missing";

    private static readonly Dictionary<string, string> GraphColorToHex = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lightBlue"] = "#69AFE5",
        ["lightYellow"] = "#F9D859",
        ["lightOrange"] = "#E8912D",
        ["lightGreen"] = "#51A351",
        ["lightGray"] = "#A0A0A0",
        ["lightRed"] = "#D14C4C",
        ["lightBrown"] = "#C08A53",
        ["lightTeal"] = "#45B39D",
        ["lightPink"] = "#F5A9C7",
        ["lightCoral"] = "#E68A8A",
        ["auto"] = "#3B82F6"
    };

    private readonly PimDbContext _db;
    private readonly GraphCalendarClient _graph;
    private readonly EventAttachmentService _attachments;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutlookCalendarSyncService> _logger;

    public OutlookCalendarSyncService(
        PimDbContext db,
        GraphCalendarClient graph,
        TimeProvider timeProvider,
        ILogger<OutlookCalendarSyncService> logger)
        : this(db, graph, new EventAttachmentService(db, graph), timeProvider, logger)
    {
    }

    public OutlookCalendarSyncService(
        PimDbContext db,
        GraphCalendarClient graph,
        EventAttachmentService attachments,
        TimeProvider timeProvider,
        ILogger<OutlookCalendarSyncService> logger)
    {
        _db = db;
        _graph = graph;
        _attachments = attachments;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyList<OutlookCalendarBindingResponse>> DiscoverAsync(Guid userId, CancellationToken ct)
    {
        var connection = await _db.Set<OutlookConnectionEntity>()
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new DomainException(02005, "Outlook is not connected.");

        var allItems = await CollectAllRemoteCalendarsAsync(connection.Id, ct);
        var deduped = DeduplicateItems(allItems);

        var now = _timeProvider.GetUtcNow();
        var existingBindings = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id)
            .ToListAsync(ct);

        var existingCalendarIds = existingBindings.Select(b => b.PimCalendarId).ToHashSet();
        var existingCalendars = await _db.Set<CalendarEntity>()
            .IgnoreQueryFilters()
            .Where(c => existingCalendarIds.Contains(c.Id))
            .ToListAsync(ct);
        var calendarById = existingCalendars.ToDictionary(c => c.Id);

        var seenBindingIds = new HashSet<Guid>();

        foreach (var (graphId, groupId, groupName, item) in deduped)
        {
            var binding = existingBindings.FirstOrDefault(b => b.GraphCalendarId == graphId);

            if (binding is null)
            {
                var calendar = new CalendarEntity
                {
                    UserId = userId,
                    Name = ReadString(item, "name") ?? graphId,
                    Color = MapGraphColor(ReadString(item, "color")),
                    Kind = "calendar",
                    Source = "outlook",
                    IsVisible = true
                };
                _db.Set<CalendarEntity>().Add(calendar);

                binding = new OutlookCalendarBindingEntity
                {
                    ConnectionId = connection.Id,
                    PimCalendarId = calendar.Id,
                    GraphCalendarId = graphId,
                    GraphGroupId = groupId,
                    GraphGroupName = groupName,
                    Name = ReadString(item, "name") ?? graphId,
                    Color = ReadString(item, "color"),
                    OwnerName = ReadOwnerName(item),
                    OwnerAddress = ReadOwnerAddress(item),
                    IsDefaultCalendar = ReadBool(item, "isDefaultCalendar"),
                    CanEdit = ReadBool(item, "canEdit"),
                    CanViewPrivateItems = ReadBool(item, "canViewPrivateItems"),
                    IsSelected = true,
                    RemoteState = "active",
                    LastDiscoveryAt = now,
                    UpdatedAt = now
                };
                _db.Set<OutlookCalendarBindingEntity>().Add(binding);
            }
            else
            {
                binding.GraphGroupId = groupId;
                binding.GraphGroupName = groupName;
                binding.Name = ReadString(item, "name") ?? binding.Name;
                binding.Color = ReadString(item, "color");
                binding.OwnerName = ReadOwnerName(item);
                binding.OwnerAddress = ReadOwnerAddress(item);
                binding.IsDefaultCalendar = ReadBool(item, "isDefaultCalendar");
                binding.CanEdit = ReadBool(item, "canEdit");
                binding.CanViewPrivateItems = ReadBool(item, "canViewPrivateItems");
                binding.RemoteState = "active";
                binding.LastErrorCode = null;
                binding.LastErrorMessage = null;
                binding.LastDiscoveryAt = now;
                binding.UpdatedAt = now;

                if (calendarById.TryGetValue(binding.PimCalendarId, out var existingCal))
                {
                    if (existingCal.DeletedAt is not null)
                    {
                        var replacement = new CalendarEntity
                        {
                            UserId = userId,
                            Name = ReadString(item, "name") ?? graphId,
                            Color = MapGraphColor(ReadString(item, "color")),
                            Kind = "calendar",
                            Source = "outlook",
                            IsVisible = binding.IsSelected
                        };
                        _db.Set<CalendarEntity>().Add(replacement);
                        binding.PimCalendarId = replacement.Id;
                        calendarById[replacement.Id] = replacement;
                    }
                    else
                    {
                        existingCal.Name = ReadString(item, "name") ?? existingCal.Name;
                        existingCal.Color = MapGraphColor(ReadString(item, "color"));
                        existingCal.IsVisible = binding.IsSelected;
                        existingCal.UpdatedAt = now;
                    }
                }
            }
            seenBindingIds.Add(binding.Id);
        }

        // #309：本轮发现中没出现的绑定即"远端已删除"。发现是列全量日历（不是分页窗口），
        // 未见即确认缺失，按镜像语义连同日程移入回收站；绑定行一并删除，条目不再残留在
        // 「日历选择」列表里。DiscoverAsync 全程成功才会走到这里（失败会抛异常回滚），
        // 因此不存在"部分结果导致误删"的风险。
        //
        // 需求 4 的「留痕」要求两条确认路径都留下同步历史。发现路径原先没有任何记录，
        // 用户只会看到日历"凭空消失"（#312 评审指出）。这里补一条 status=mirror-deleted
        // 的批次，字段口径与 404 路径一致，前端因此能原样渲染提示。
        var mirrorDeleted = new List<(OutlookCalendarBindingEntity Binding, int EventCount)>();
        var operationId = Guid.NewGuid();
        foreach (var existing in existingBindings)
        {
            if (!seenBindingIds.Contains(existing.Id))
            {
                var eventCount = await MirrorDeleteCalendarAsync(existing, operationId, now, ct);
                mirrorDeleted.Add((existing, eventCount));
            }
        }

        if (mirrorDeleted.Count > 0)
        {
            var steps = mirrorDeleted
                .Select(m => new OutlookSyncStep(
                    m.Binding.GraphCalendarId,
                    "mirror-deleted",
                    $"{m.Binding.Name}：已随 Outlook 删除，移入回收站 {m.EventCount} 条日程",
                    now))
                .ToList();

            var perCalendar = mirrorDeleted
                .Select(m => (object)new
                {
                    bindingId = m.Binding.Id.ToString(),
                    calendarName = m.Binding.Name,
                    status = "completed",
                    mirrorDeleted = true,
                    readCount = 0,
                    createdCount = 0,
                    updatedCount = 0,
                    deletedCount = m.EventCount,
                    failureCount = 0,
                    changes = Array.Empty<object>(),
                    failures = Array.Empty<object>(),
                    retryOfBatchId = (string?)null
                })
                .ToList();

            _db.Set<OutlookSyncBatchEntity>().Add(new OutlookSyncBatchEntity
            {
                UserId = userId,
                ConnectionId = connection.Id,
                Mode = "discover",
                Status = "completed",
                ReadCount = 0,
                CreatedCount = 0,
                UpdatedCount = 0,
                ConflictCount = 0,
                ConfirmationCount = 0,
                FailureCount = 0,
                StartedAt = now,
                FinishedAt = now,
                UpdatedAt = now,
                RequestedWindowStart = null,
                RequestedWindowEnd = null,
                RequestedCalendarIdsJson = JsonSerializer.Serialize(
                    mirrorDeleted.Select(m => m.Binding.Id.ToString()).ToList()),
                StepsJson = JsonSerializer.Serialize(steps),
                PerCalendarJson = JsonSerializer.Serialize(perCalendar),
                ErrorsJson = "[]",
            });
        }

        await _db.SaveChangesAsync(ct);

        return await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id)
            .OrderBy(b => b.GraphCalendarId)
            .Select(b => new OutlookCalendarBindingResponse(
                b.Id, b.PimCalendarId, b.GraphCalendarId,
                b.GraphGroupId, b.GraphGroupName, b.Name, b.Color,
                b.OwnerName, b.OwnerAddress,
                b.IsDefaultCalendar, b.CanEdit, b.IsSelected, b.RemoteState,
                b.LastSyncedAt, b.LastErrorMessage))
            .ToListAsync(ct);
    }

    public async Task SetSelectionAsync(Guid userId, IReadOnlyCollection<Guid> selectedBindingIds, CancellationToken ct)
    {
        var connection = await _db.Set<OutlookConnectionEntity>()
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new DomainException(02005, "Outlook is not connected.");

        var userBindingIds = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id)
            .Select(b => b.Id)
            .ToListAsync(ct);
        var userBindingIdSet = userBindingIds.ToHashSet();

        foreach (var id in selectedBindingIds)
        {
            if (!userBindingIdSet.Contains(id))
                throw new DomainException(02005, "One or more calendar bindings do not belong to the current user.");
        }

        var allBindings = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id)
            .ToListAsync(ct);

        foreach (var binding in allBindings)
        {
            binding.IsSelected = selectedBindingIds.Contains(binding.Id);
            binding.UpdatedAt = _timeProvider.GetUtcNow();
        }

        var calendarIds = allBindings.Select(b => b.PimCalendarId).ToHashSet();
        var calendars = await _db.Set<CalendarEntity>()
            .Where(c => calendarIds.Contains(c.Id))
            .ToListAsync(ct);
        var calById = calendars.ToDictionary(c => c.Id);

        foreach (var binding in allBindings)
        {
            if (calById.TryGetValue(binding.PimCalendarId, out var cal))
            {
                cal.IsVisible = binding.IsSelected;
            }
        }

        await _db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<OutlookCalendarBindingResponse>> ListCalendarsAsync(Guid userId, CancellationToken ct)
    {
        var connection = await _db.Set<OutlookConnectionEntity>()
            .FirstOrDefaultAsync(c => c.UserId == userId, ct);

        if (connection is null)
            return Array.Empty<OutlookCalendarBindingResponse>();

        return await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id)
            .OrderBy(b => b.GraphCalendarId)
            .Select(b => new OutlookCalendarBindingResponse(
                b.Id, b.PimCalendarId, b.GraphCalendarId,
                b.GraphGroupId, b.GraphGroupName, b.Name, b.Color,
                b.OwnerName, b.OwnerAddress,
                b.IsDefaultCalendar, b.CanEdit, b.IsSelected, b.RemoteState,
                b.LastSyncedAt, b.LastErrorMessage))
            .ToListAsync(ct);
    }

    private async Task<List<(string GraphId, string? GroupId, string? GroupName, JsonElement Item)>>
        CollectAllRemoteCalendarsAsync(Guid connectionId, CancellationToken ct)
    {
        var groups = new List<(string Id, string Name)>();

        var groupPages = _graph.GetCalendarGroupsAsync(connectionId, ct);
        await foreach (var page in groupPages)
        {
            foreach (var item in page.Items)
            {
                var id = item.GetProperty("id").GetString()!;
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                groups.Add((id, name ?? ""));
            }
        }

        var allItems = new List<(string GraphId, string? GroupId, string? GroupName, JsonElement Item)>();

        foreach (var (groupId, groupName) in groups)
        {
            var calPages = _graph.GetGroupCalendarsAsync(connectionId, groupId, ct);
            await foreach (var page in calPages)
            {
                foreach (var cal in page.Items)
                {
                    var graphId = cal.GetProperty("id").GetString()!;
                    allItems.Add((graphId, groupId, groupName, cal));
                }
            }
        }

        var rootPages = _graph.GetCalendarsAsync(connectionId, ct);
        await foreach (var page in rootPages)
        {
            foreach (var cal in page.Items)
            {
                var graphId = cal.GetProperty("id").GetString()!;
                allItems.Add((graphId, null, null, cal));
            }
        }

        return allItems;
    }

    private static List<(string GraphId, string? GroupId, string? GroupName, JsonElement Item)> DeduplicateItems(
        List<(string GraphId, string? GroupId, string? GroupName, JsonElement Item)> items)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(string GraphId, string? GroupId, string? GroupName, JsonElement Item)>();

        foreach (var item in items)
        {
            if (seenIds.Add(item.GraphId))
                result.Add(item);
        }

        return result;
    }

    internal static string MapGraphColor(string? graphColor)
    {
        if (graphColor is null)
            return "#3B82F6";

        if (GraphColorToHex.TryGetValue(graphColor, out var hex))
            return hex;

        return "#3B82F6";
    }

    private static string? ReadString(JsonElement item, string property)
        => item.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool ReadBool(JsonElement item, string property)
        => item.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.True;

    private static string? ReadOwnerName(JsonElement item)
    {
        if (!item.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.Object)
            return null;
        return owner.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
    }

    private static string? ReadOwnerAddress(JsonElement item)
    {
        if (!item.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.Object)
            return null;
        return owner.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.String
            ? addr.GetString()
            : null;
    }

    // ===== Connection-level lock =====
    //
    // 这是**单进程内**的互斥：同一 connection 的并发同步会被串行化，避免两个同步同时
    // 读到同一批绑定再各自写回。同步与 #309 的存量清理都在这个锁内执行。
    //
    // 已知限制（#309 评审确认，非本次引入）：它是进程内静态对象，跨 API 实例不生效，
    // 理论上多实例部署时可能出现「实例 A 正在同步某绑定，实例 B 把它当存量清理」。
    // 消除它需要数据库级行锁（SELECT ... FOR UPDATE）或持久化同步锁，属于既有的并发
    // 模型改动，超出本 issue 范围；当前部署为单实例 API。本实现已尽量收窄窗口：存量清理
    // 只处理进入同步时读到的、且不在本次显式请求内的绑定。

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> ConnectionLocks = new();

    public async Task<IReadOnlyList<Guid>> ListRunnableUsersAsync(CancellationToken ct)
    {
        var userIds = await _db.Set<OutlookConnectionEntity>()
            .Where(c => c.Status == "connected")
            .Join(
                _db.Set<OutlookCalendarBindingEntity>(),
                c => c.Id,
                b => b.ConnectionId,
                (c, b) => new { c.UserId, b.IsSelected, b.RemoteState })
            .Where(x => x.IsSelected && x.RemoteState == "active")
            .Select(x => x.UserId)
            .Distinct()
            .ToListAsync(ct);
        return userIds;
    }

    // ===== SyncAsync =====

    private static readonly string[] AllowedModes = ["normal", "full-resources", "range-instances"];

    public async Task<OutlookSyncBatchResponse> SyncAsync(Guid userId, OutlookSyncRequest request, CancellationToken ct)
    {
        if (!AllowedModes.Contains(request.Mode))
            throw new DomainException(02009, "不支持的 Microsoft 同步模式。");

        if (request.Mode == "range-instances")
        {
            if (request.RangeStart is null || request.RangeEnd is null || request.RangeStart >= request.RangeEnd)
                throw new DomainException(02009, "无效的同步时间范围。");
        }

        var connection = await _db.Set<OutlookConnectionEntity>()
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new DomainException(02005, "Outlook is not connected.");

        if (connection.Status != "connected")
            throw new DomainException(02005, "Outlook 未连接。");

        Guid? retryOfBatchId = null;
        if (request.RetryOfBatchId is not null)
        {
            var originalBatch = await _db.Set<OutlookSyncBatchEntity>()
                .FirstOrDefaultAsync(b => b.Id == request.RetryOfBatchId && b.UserId == userId && b.ConnectionId == connection.Id, ct)
                ?? throw new DomainException(02009, "原始同步批次不存在或无法访问。");

            if (originalBatch.Status is "running" or null)
                throw new DomainException(02009, "原始同步批次仍在运行。");

            if (originalBatch.Mode != request.Mode)
                throw new DomainException(02009, "重试模式必须与原始批次一致。");

            var retryableIds = ParseRetryableBindingIds(originalBatch.PerCalendarJson);

            if (request.CalendarBindingIds is { Count: > 0 })
            {
                var requestedSet = request.CalendarBindingIds.ToHashSet();
                if (!requestedSet.IsSubsetOf(retryableIds.ToHashSet()))
                    throw new DomainException(02009, "指定的日历绑定 ID 不可重试。");
                retryableIds = requestedSet.ToList();
            }

            if (retryableIds.Count == 0)
                throw new DomainException(02009, "没有可重试的日历绑定。");

            retryOfBatchId = originalBatch.Id;
            request = request with { CalendarBindingIds = retryableIds };
        }

        // A plain sync only walks active bindings. An explicitly requested binding is the
        // user asking for that very calendar again ("重试", 深度同步 after restoring it on the
        // Outlook side), so a legacy remote-missing one must stay reachable - otherwise the
        // request is rejected with 02009 and a calendar the user just restored on the Outlook
        // side could never be picked back up.
        //
        // Since #309 a binding is no longer parked in remote-missing: a confirmed-missing
        // calendar is mirror-deleted (binding row removed) in the same round. The exemption
        // below therefore only matters for stock written by older versions, and it is what
        // lets requirement 5 skip those rows when the user is explicitly asking for them.
        //
        // Only remote-missing is exempt: it is the one state with a defined recovery path.
        // Paused/unknown states (and anything added later) stay excluded, so an explicit id
        // cannot be used to sync a binding that is deliberately switched off.
        var explicitlyRequestedIds = request.CalendarBindingIds is { Count: > 0 }
            ? request.CalendarBindingIds.ToList()
            : null;

        var bindings = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id && b.IsSelected
                && (b.RemoteState == "active"
                    || (b.RemoteState == "remote-missing"
                        && explicitlyRequestedIds != null
                        && explicitlyRequestedIds.Contains(b.Id))))
            .OrderBy(b => b.Id)
            .ToListAsync(ct);

        if (explicitlyRequestedIds is not null)
        {
            var bindingIds = bindings.Select(b => b.Id).ToHashSet();
            foreach (var id in explicitlyRequestedIds)
            {
                if (!bindingIds.Contains(id))
                    throw new DomainException(02009, "指定的日历绑定 ID 无效或未选中。");
            }
            bindings = bindings.Where(b => explicitlyRequestedIds.Contains(b.Id)).ToList();
        }

        var semaphore = ConnectionLocks.GetOrAdd(connection.Id, _ => new SemaphoreSlim(1, 1));

        if (!await semaphore.WaitAsync(0, ct))
        {
            var running = await _db.Set<OutlookSyncBatchEntity>()
                .Where(b => b.ConnectionId == connection.Id && b.Status == "running")
                .OrderByDescending(b => b.StartedAt)
                .FirstOrDefaultAsync(ct);
            if (running is not null)
                return MapBatch(running);

            throw new DomainException(02008, "已有同步任务正在运行（running），请稍后再试。");
        }

        try
        {
            return await RunSyncInternalAsync(userId, connection, bindings, request.Mode, request.RangeStart, request.RangeEnd, retryOfBatchId, ct);
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>
    /// A 404 during event sync is not proof that the calendar was deleted: it can come from a
    /// single failed page/skiptoken while the calendar itself is fine. Ask Graph for the
    /// calendar resource before acting on the 404; only a confirmed absence triggers the
    /// #309 mirror-delete (calendar + all its events into the recycle bin).
    ///
    /// This runs inside the <c>catch (GraphRequestException)</c> handler, so it must not leak
    /// new exception types: a reauth thrown here would bypass the sibling catch clauses and
    /// leave the batch stuck in <c>running</c>. Anything we cannot confirm keeps the binding
    /// active, which is exactly the pre-existing behaviour.
    /// </summary>
    private async Task<bool> IsCalendarConfirmedMissingAsync(
        OutlookConnectionEntity connection,
        OutlookCalendarBindingEntity binding,
        CancellationToken ct)
    {
        try
        {
            var calendar = await _graph.GetCalendarAsync(connection.Id, binding.GraphCalendarId, ct);
            if (calendar is not null)
                return false;

            _logger.LogWarning(
                "确认绑定 {BindingId} 的远端日历 {GraphCalendarId} 已不存在，标记为 remote-missing。",
                binding.Id,
                binding.GraphCalendarId);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Cannot confirm - stay conservative and keep the binding active. Reauth is
            // intentionally swallowed here; the next Graph call reports it through the
            // normal path instead of corrupting this batch's bookkeeping.
            _logger.LogWarning(
                ex,
                "无法确认绑定 {BindingId} 的远端日历状态，保持 active。",
                binding.Id);
            return false;
        }
    }

    private sealed record EventChangeSummary(string EventId, string? Title, string Action);

    private sealed record SyncFailureSummary(string? EventId, string? Title, string Code, string Message);

    private sealed class BindingSyncState
    {
        public OutlookCalendarBindingEntity Binding { get; }
        public int Read { get; set; }
        public int Created { get; set; }
        public int Updated { get; set; }
        public int Deleted { get; set; }
        public int Failure { get; set; }
        public int SuccessfulPages { get; set; }
        public string Status { get; set; } = "running";
        public bool ProgressMade { get; set; }

        /// <summary>
        /// #309：该日历被确认为远端缺失，本地日历连同全部日程已移入回收站。
        /// 与 <see cref="Failure"/> 互斥——这是一次成功的跟随删除，不是失败。
        /// </summary>
        public bool MirrorDeleted { get; set; }
        public int MirrorDeletedEventCount { get; set; }

        public List<EventChangeSummary> Changes { get; } = new();
        public List<SyncFailureSummary> Failures { get; } = new();
        public List<OutlookSyncStep> Steps { get; } = new();

        public BindingSyncState(OutlookCalendarBindingEntity binding) => Binding = binding;
    }

    /// <summary>
    /// 跟随删除（镜像删除）：Outlook 端已确认删除的日历，连同其下全部日程一起移入回收站。
    ///
    /// #309 明确变更了 #272 的取舍——PIM 展示的 Outlook 日程必须是 Outlook 的镜像，源头
    /// 删除即跟随删除（回收站兜底可恢复）。这里刻意不做任何例外判断：只读日历（生日/节假日）、
    /// 在 PIM 有过本地改动或有附件引用的日程，同样一并删除（issue 需求 2）。
    ///
    /// 同时把日程与 Outlook 脱钩（清空 binding/connection/event id）：这样回收站恢复出来的
    /// 是一份普通的本地日程，Outlook 端之后重建同名日历也不会与这些旧数据回链（需求 6）。
    /// </summary>
    private async Task<int> MirrorDeleteCalendarAsync(
        OutlookCalendarBindingEntity binding,
        Guid operationId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // IgnoreQueryFilters：必须连**已经软删**的日程一起处理。它们同样挂着 Outlook
        // 标识，而绑定行马上要被删除——留着就是指向已删绑定的悬空引用（#312 评审指出）。
        var events = await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Where(e => e.CalendarId == binding.PimCalendarId)
            .ToListAsync(ct);

        var newlyDeleted = 0;
        foreach (var evt in events)
        {
            // 早已在回收站里的日程（用户之前单独删过）不重写它的删除归属：
            // 覆盖会把它挪进本次操作，破坏用户原回收站条目的语义与单独恢复能力。
            // 但 Outlook 标识必须清掉——否则单独恢复出来仍是一个"半脱钩"的日程。
            if (evt.DeletedAt is null)
            {
                evt.DeletedAt = now;
                evt.DeletedByOperationId = operationId;
                evt.DeletedByOperationKind = MirrorDeleteOperationKind;
                newlyDeleted++;
            }

            evt.UpdatedAt = now;
            evt.OutlookCalendarBindingId = null;
            evt.OutlookConnectionId = null;
            evt.OutlookEventId = null;
            evt.OutlookSeriesMasterId = null;
            evt.OutlookChangeKey = null;
            evt.OutlookEtag = null;
            evt.OutlookSyncState = null;
            evt.LastSeenSyncGeneration = null;
            if (evt.Source.StartsWith("outlook", StringComparison.OrdinalIgnoreCase))
                evt.Source = "manual";
        }

        var calendar = await _db.Set<CalendarEntity>()
            .FirstOrDefaultAsync(c => c.Id == binding.PimCalendarId, ct);
        if (calendar is not null)
        {
            calendar.DeletedAt = now;
            calendar.DeletedByOperationId = operationId;
            calendar.DeletedByOperationKind = MirrorDeleteOperationKind;
            calendar.UpdatedAt = now;
        }

        // 绑定行本身要删掉：否则「日历选择」会继续残留一条「缺失」条目（需求 4）。
        _db.Set<OutlookCalendarBindingEntity>().Remove(binding);

        _logger.LogWarning(
            "日历 {CalendarName}（绑定 {BindingId}）在 Outlook 端已确认删除，已连同 {EventCount} 条日程移入回收站。",
            binding.Name,
            binding.Id,
            newlyDeleted);

        return newlyDeleted;
    }

    private async Task<OutlookSyncBatchResponse> RunSyncInternalAsync(
        Guid userId,
        OutlookConnectionEntity connection,
        IReadOnlyList<OutlookCalendarBindingEntity> bindings,
        string mode,
        DateTimeOffset? requestWindowStart,
        DateTimeOffset? requestWindowEnd,
        Guid? retryOfBatchId,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();

        DateTimeOffset? windowStart, windowEnd;
        if (mode == "normal")
        {
            windowStart = now.AddDays(-90);
            windowEnd = now.AddDays(365);
        }
        else if (mode == "range-instances")
        {
            windowStart = requestWindowStart;
            windowEnd = requestWindowEnd;
        }
        else
        {
            windowStart = null;
            windowEnd = null;
        }

        var generation = Guid.NewGuid();

        // Interrupt old running non-writeback batches
        var runningBatches = await _db.Set<OutlookSyncBatchEntity>()
            .Where(b => b.ConnectionId == connection.Id && b.Status == "running" && b.Mode != "writeback")
            .ToListAsync(ct);
        foreach (var rb in runningBatches)
        {
            rb.Status = "interrupted";
            rb.ConfirmationCount = 0;
            rb.FinishedAt = now;
            rb.UpdatedAt = now;
        }
        if (runningBatches.Count > 0)
            await _db.SaveChangesAsync(ct);

        // Create batch (empty bindings still persist a window + [] + ConfirmationCount=0)
        var batch = new OutlookSyncBatchEntity
        {
            UserId = userId,
            ConnectionId = connection.Id,
            Mode = mode,
            RequestedWindowStart = windowStart,
            RequestedWindowEnd = windowEnd,
            RequestedCalendarIdsJson = JsonSerializer.Serialize(bindings.Select(b => b.Id.ToString()).ToList()),
            ConfirmationCount = 0,
            Status = "running",
            StartedAt = now,
            UpdatedAt = now
        };
        _db.Set<OutlookSyncBatchEntity>().Add(batch);
        await _db.SaveChangesAsync(ct);

        var states = new List<BindingSyncState>();
        var reauthEncountered = false;
        var canceled = false;

        // #309 需求 5：清理存量。旧策略下已被标记为 remote-missing 的绑定（生产上为
        // 「课程表26-27秋」138 条与「兼容性测试」262 条）不会被常规同步选中（筛选只取
        // active），因此必须在这里单独收口，否则它们会永远留在库里。
        //
        // 这些绑定早前已经过确认缺失，无需再向 Graph 复核。显式请求（重试/深度同步）里的
        // 绑定不在此处处理：那是用户在主动确认该日历是否回来了，交给下面的常规流程
        // ——成功则转回 active，失败则走 404 复核后跟随删除。
        var explicitIds = bindings.Select(b => b.Id).ToHashSet();
        var legacyMissing = (await _db.Set<OutlookCalendarBindingEntity>()
                .Where(b => b.ConnectionId == connection.Id && b.RemoteState == "remote-missing")
                .ToListAsync(ct))
            .Where(b => !explicitIds.Contains(b.Id))
            .ToList();

        try
        {
            if (legacyMissing.Count > 0)
            {
                var mirrorDeletedAt = _timeProvider.GetUtcNow();
                var legacyOperationId = Guid.NewGuid();
                foreach (var stale in legacyMissing)
                {
                    var mirroredEvents = await MirrorDeleteCalendarAsync(stale, legacyOperationId, mirrorDeletedAt, ct);
                    var staleState = new BindingSyncState(stale)
                    {
                        MirrorDeleted = true,
                        MirrorDeletedEventCount = mirroredEvents,
                        Status = "completed"
                    };
                    staleState.Deleted += mirroredEvents;
                    staleState.Steps.Add(new OutlookSyncStep(
                        stale.Id.ToString(),
                        "mirror-deleted",
                        $"已随 Outlook 删除，移入回收站 {mirroredEvents} 条日程",
                        mirrorDeletedAt));
                    states.Add(staleState);
                }
                await _db.SaveChangesAsync(ct);
            }

            foreach (var binding in bindings)
            {
                if (reauthEncountered)
                    break;

                var state = new BindingSyncState(binding);
                states.Add(state);

                try
                {
                    await ProcessSingleBindingAsync(
                        connection, binding, state, batch, windowStart, windowEnd, generation, now, mode, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    canceled = true;
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    throw;
                }
                catch (OutlookReauthenticationRequiredException)
                {
                    connection.Status = "reauth-required";
                    connection.TokenHealth = "interaction-required";
                    connection.LastError = "Microsoft 需要重新验证。请使用检查连接重新授权。";
                    connection.UpdatedAt = now;
                    reauthEncountered = true;
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    state.Steps.Add(new OutlookSyncStep(binding.Id.ToString(), "reauth", "需要重新验证", now));
                    state.Failure = 1;
                }
                catch (GraphRequestException ex)
                {
                    var code = ex.StatusCode is { } statusCode
                        ? ((int)statusCode).ToString()
                        : "graph-error";
                    var msg = $"Graph {code}";
                    _logger.LogWarning("同步 binding {BindingId} 失败: {Code}", binding.Id, code);
                    state.Failure = 1;
                    state.Failures.Add(new SyncFailureSummary(null, null, code, msg));
                    state.Steps.Add(new OutlookSyncStep(binding.Id.ToString(), "failed", msg, now));
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    binding.LastErrorCode = code;
                    binding.LastErrorMessage = msg;
                    binding.UpdatedAt = now;

                    if (ex.StatusCode == HttpStatusCode.NotFound
                        && await IsCalendarConfirmedMissingAsync(connection, binding, ct))
                    {
                        // #309：确认缺失即跟随删除。这不是一次同步失败——用户要的结果
                        // （日历从 PIM 消失、进回收站）已经达成，因此清掉失败计数，
                        // 否则批次会被判成 partial/failed 并提示用户"重试无效"。
                        var mirroredEvents = await MirrorDeleteCalendarAsync(binding, batch.Id, now, ct);
                        state.MirrorDeleted = true;
                        state.MirrorDeletedEventCount = mirroredEvents;
                        state.Failure = 0;
                        state.Failures.Clear();
                        state.Deleted += mirroredEvents;
                        state.Status = "completed";
                        state.Steps[^1] = new OutlookSyncStep(
                            binding.Id.ToString(),
                            "mirror-deleted",
                            $"已随 Outlook 删除，移入回收站 {mirroredEvents} 条日程",
                            now);
                    }
                }
                catch (Exception ex)
                {
                    var (code, message) = MapSafeSyncError(ex);
                    _logger.LogWarning(
                        "同步 binding {BindingId} 时出错: {ErrorType} {SafeCode}",
                        binding.Id,
                        ex.GetType().Name,
                        code);
                    state.Failure = 1;
                    state.Failures.Add(new SyncFailureSummary(null, null, code, message));
                    state.Steps.Add(new OutlookSyncStep(binding.Id.ToString(), "failed", message, now));
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    binding.LastErrorCode = code;
                    binding.LastErrorMessage = message;
                    binding.UpdatedAt = now;
                }

                if (state.Status == "canceled")
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !canceled)
        {
            canceled = true;
        }
        catch (OperationCanceledException) when (canceled)
        {
            // Already recorded; swallow rethrow path.
        }

        // Unmatched legacy pass (full-resources only, all bindings completed)
        if (mode == "full-resources" && !reauthEncountered && !canceled && states.Count > 0 && states.All(s => s.Status == "completed"))
        {
            await MarkUnmatchedLegacyEventsAsync(connection, now, ct);
        }

        // Aggregate batch counters from per-binding states
        batch.ReadCount = states.Sum(s => s.Read);
        batch.CreatedCount = states.Sum(s => s.Created);
        batch.UpdatedCount = states.Sum(s => s.Updated);
        batch.FailureCount = states.Count(s => s.Failure > 0);
        batch.ConfirmationCount = 0;

        var stepsList = new List<OutlookSyncStep>();
        var errorsList = new List<object>();
        var calEntries = new List<object>();
        var anyProgress = false;
        var allFailedNoProgress = states.Count > 0;

        foreach (var s in states)
        {
            stepsList.AddRange(s.Steps);
            if (s.ProgressMade)
                anyProgress = true;
            if (s.ProgressMade || s.Status != "failed")
                allFailedNoProgress = false;

            foreach (var f in s.Failures)
            {
                errorsList.Add(new
                {
                    bindingId = s.Binding.Id.ToString(),
                    eventId = f.EventId,
                    title = f.Title,
                    code = f.Code,
                    message = f.Message
                });
            }

            calEntries.Add(new
            {
                bindingId = s.Binding.Id.ToString(),
                calendarName = s.Binding.Name,
                status = s.Status,
                // #309：前端据此把「跟随删除」与普通同步结果区分开，文案才说得清楚
                // （只靠 status 区分不了——跟随删除是一次 completed）。
                mirrorDeleted = s.MirrorDeleted,
                readCount = s.Read,
                createdCount = s.Created,
                updatedCount = s.Updated,
                deletedCount = s.Deleted,
                failureCount = s.Failure,
                changes = s.Changes.Select(c => new { id = c.EventId, title = c.Title, action = c.Action }),
                failures = s.Failures.Select(f => new
                {
                    eventId = f.EventId,
                    title = f.Title,
                    code = f.Code,
                    message = f.Message
                }),
                retryOfBatchId = retryOfBatchId?.ToString()
            });
        }

        batch.FinishedAt = now;
        batch.UpdatedAt = now;
        batch.StepsJson = JsonSerializer.Serialize(stepsList);
        batch.PerCalendarJson = JsonSerializer.Serialize(calEntries);
        batch.ErrorsJson = JsonSerializer.Serialize(errorsList);

        if (states.Count == 0)
        {
            errorsList = new List<object>();
            batch.ErrorsJson = JsonSerializer.Serialize(errorsList);
            batch.ErrorSummary = null;
        }
        else if (errorsList.Count > 0)
        {
            batch.ErrorSummary = $"部分日历同步失败，失败日历数 {batch.FailureCount}";
        }
        else
        {
            batch.ErrorSummary = null;
        }

        // Batch status (canceled/reauth preserved first)
        var anyCanceled = states.Any(s => s.Status == "canceled");
        if (canceled || anyCanceled)
        {
            if (anyCanceled)
                batch.CancelRequested = true;
            batch.Status = "canceled";
        }
        else if (reauthEncountered)
        {
            batch.Status = anyProgress ? "partial" : "failed";
        }
        else if (allFailedNoProgress)
        {
            batch.Status = "failed";
        }
        else if (batch.FailureCount > 0)
        {
            batch.Status = "partial";
        }
        else
        {
            batch.Status = "completed";
        }

        // Connection status (reauth not overridden)
        if (!reauthEncountered && !canceled && !anyCanceled)
        {
            if (batch.Status == "completed")
            {
                connection.LastSyncedAt = now;
                connection.LastError = null;
            }
            else if (batch.Status == "partial")
            {
                connection.LastSyncedAt = now;
                connection.LastError = batch.ErrorSummary ?? "部分同步失败";
            }
            else if (batch.Status == "failed")
            {
                connection.LastError = batch.ErrorSummary ?? "同步失败";
            }
            connection.UpdatedAt = now;
        }

        var saveCt = ct.IsCancellationRequested ? CancellationToken.None : ct;
        await _db.SaveChangesAsync(saveCt);

        return MapBatch(batch);
    }

    private async Task ProcessSingleBindingAsync(
        OutlookConnectionEntity connection,
        OutlookCalendarBindingEntity binding,
        BindingSyncState state,
        OutlookSyncBatchEntity batch,
        DateTimeOffset? windowStart,
        DateTimeOffset? windowEnd,
        Guid generation,
        DateTimeOffset now,
        string mode,
        CancellationToken ct)
    {
        IAsyncEnumerable<GraphPage> pages;
        HashSet<string>? seenIds = null;

        if (mode == "full-resources")
        {
            pages = _graph.GetEventsAsync(connection.Id, binding.GraphCalendarId, ct);
        }
        else if (mode == "range-instances")
        {
            pages = GetRangeViewPagesAsync(connection.Id, binding.GraphCalendarId, windowStart!.Value, windowEnd!.Value, ct);
            seenIds = new HashSet<string>(StringComparer.Ordinal);
        }
        else
        {
            pages = _graph.GetCalendarViewAsync(connection.Id, binding.GraphCalendarId, windowStart!.Value, windowEnd!.Value, ct);
        }

        var pagesCompleted = false;
        var cancelRequested = false;

        try
        {
            await using var enumerator = pages.GetAsyncEnumerator(ct);
            while (true)
            {
                var dbCancel = await _db.Set<OutlookSyncBatchEntity>()
                    .AsNoTracking()
                    .Where(b => b.Id == batch.Id)
                    .Select(b => b.CancelRequested)
                    .FirstOrDefaultAsync(ct);
                if (dbCancel)
                {
                    batch.CancelRequested = true;
                    state.Status = "canceled";
                    cancelRequested = true;
                    break;
                }

                if (!await enumerator.MoveNextAsync())
                {
                    pagesCompleted = true;
                    break;
                }

                await ProcessPageAsync(connection, binding, state, enumerator.Current, generation, now, seenIds, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OutlookReauthenticationRequiredException)
        {
            throw;
        }
        catch (GraphRequestException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var (code, _) = MapSafeSyncError(ex);
            _logger.LogWarning(
                "同步 binding {BindingId} 分页处理出错: {ErrorType} {SafeCode}",
                binding.Id,
                ex.GetType().Name,
                code);
            throw;
        }

        if (pagesCompleted && !ct.IsCancellationRequested && !cancelRequested && mode == "normal")
        {
            await RunMissingVerificationAsync(
                connection, binding, state, batch, windowStart!.Value, windowEnd!.Value, generation, now, ct);
        }

        if (!ct.IsCancellationRequested)
        {
            var detail = $"读取:{state.Read} 新建:{state.Created} 更新:{state.Updated} 删除:{state.Deleted}";
            if (state.Status == "running")
                state.Status = "completed";

            if (state.Status == "completed")
            {
                binding.LastErrorCode = null;
                binding.LastErrorMessage = null;
                // The calendar answered again, so it exists remotely: leave remote-missing,
                // otherwise it stays excluded from every later sync and stays labelled 缺失.
                if (binding.RemoteState == "remote-missing")
                    binding.RemoteState = "active";
                binding.UpdatedAt = now;
            }

            state.Steps.Add(new OutlookSyncStep(binding.Id.ToString(), state.Status, detail, now));
        }
    }

    private async Task ProcessPageAsync(
        OutlookConnectionEntity connection,
        OutlookCalendarBindingEntity binding,
        BindingSyncState state,
        GraphPage page,
        Guid generation,
        DateTimeOffset now,
        HashSet<string>? seenIds,
        CancellationToken ct)
    {
        var pageAdded = new List<EventEntity>();
        var pageModified = new List<EventEntity>();
        var pendingReferences = new Dictionary<EventEntity, string>();
        var pageRead = 0;
        var pageCreated = 0;
        var pageUpdated = 0;
        var pageChanges = new List<EventChangeSummary>();

        try
        {
            foreach (var graphEvent in page.Items)
            {
                var eventId = graphEvent.GetProperty("id").GetString()!;
                if (seenIds is not null && !seenIds.Add(eventId))
                    continue;

                var existing = await _db.Set<EventEntity>()
                    .IgnoreQueryFilters()
                    .Where(e => e.OutlookConnectionId == connection.Id && e.OutlookEventId == eventId)
                    .FirstOrDefaultAsync(ct);

                var wasLegacyRebind = false;
                if (existing is null)
                {
                    existing = await TryRebindLegacyEventAsync(
                        connection, graphEvent, eventId, pageModified, ct);
                    wasLegacyRebind = existing is not null;
                }

                var isNew = existing is null;
                var target = existing ?? new EventEntity();
                var oldChangeKey = target.OutlookChangeKey;

                // Track existing targets for page rollback before any field
                // mutation (ApplyGraphEvent / hydration) so an escaped exception
                // restores them even though they never reached pageModified later.
                if (!isNew && !pageModified.Contains(target))
                    pageModified.Add(target);

                target.CalendarId = binding.PimCalendarId;
                target.OutlookCalendarBindingId = binding.Id;
                target.DeletedAt = null;
                target.DeletedByOperationId = null;
                target.DeletedByOperationKind = null;
                if (wasLegacyRebind)
                    target.OutlookSyncState = null;

                OutlookEventMapper.ApplyGraphEvent(
                    target, graphEvent, binding.Id, binding.PimCalendarId, connection.Id, generation);
                // Resolve SeriesMasterId GUID for exception via OutlookSeriesMasterId lookup
                if (target.IsException && target.SeriesMasterId == null && !string.IsNullOrEmpty(target.OutlookSeriesMasterId))
                {
                    var master = await _db.Set<EventEntity>()
                        .Where(e => e.OutlookEventId == target.OutlookSeriesMasterId && e.OutlookCalendarBindingId == binding.Id)
                        .Select(e => new { e.Id })
                        .FirstOrDefaultAsync(ct);
                    if (master != null)
                        target.SeriesMasterId = master.Id;
                    else
                    {
                        // fallback: try by OutlookConnectionId + OutlookEventId
                        var master2 = await _db.Set<EventEntity>()
                            .Where(e => e.OutlookEventId == target.OutlookSeriesMasterId && e.OutlookConnectionId == connection.Id)
                            .Select(e => new { e.Id })
                            .FirstOrDefaultAsync(ct);
                        if (master2 != null) target.SeriesMasterId = master2.Id;
                    }
                    // Ensure RecurrenceId normalized to O if still missing (mapper should have set)
                    if (string.IsNullOrEmpty(target.RecurrenceId))
                    {
                        // fallback: use DtStart O
                        target.RecurrenceId = target.DtStart.ToString("O");
                    }
                    else if (DateTimeOffset.TryParse(target.RecurrenceId, out var parsedRec))
                    {
                        target.RecurrenceId = parsedRec.ToString("O");
                    }
                }
                await HydrateAttachmentReferencesAsync(
                    connection, binding, state, target, graphEvent, eventId,
                    isNew, oldChangeKey, pendingReferences, now, ct);

                if (isNew)
                {
                    target.CreatedAt = now;
                    target.DtStamp = now;
                    _db.Set<EventEntity>().Add(target);
                    pageAdded.Add(target);
                    pageCreated++;
                }
                else
                {
                    pageUpdated++;
                }

                target.UpdatedAt = now;

                pageRead++;
                pageChanges.Add(new EventChangeSummary(
                    eventId,
                    graphEvent.GetProperty("subject").GetString(),
                    isNew ? "created" : "updated"));
            }

            await SaveHydratedEventsAsync(connection.UserId, pendingReferences, ct);
        }
        catch
        {
            foreach (var added in pageAdded)
                _db.Entry(added).State = EntityState.Detached;
            foreach (var modified in pageModified)
            {
                var entry = _db.Entry(modified);
                if (entry.State == EntityState.Modified)
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                entry.State = EntityState.Unchanged;
            }
            throw;
        }

        state.Read += pageRead;
        state.Created += pageCreated;
        state.Updated += pageUpdated;
        state.Changes.AddRange(pageChanges);
        state.SuccessfulPages++;
        state.ProgressMade = true;
    }

    private Task SaveHydratedEventsAsync(Guid userId, Dictionary<EventEntity, string> pendingReferences,
        CancellationToken ct)
    {
        // 后续 Graph 读取可能在同一 DbContext 保存授权状态。附件合并结果留到本页最后
        // 一次性应用，避免它们绕开日程快照检查，被中途的 SaveChanges 提前提交。
        foreach (var (target, json) in pendingReferences)
            target.AttachmentReferencesJson = json;
        return _attachments.SaveEventChangesAsync(userId, ct);
    }

    private async Task HydrateAttachmentReferencesAsync(
        OutlookConnectionEntity connection,
        OutlookCalendarBindingEntity binding,
        BindingSyncState state,
        EventEntity target,
        JsonElement graphEvent,
        string eventId,
        bool isNew,
        string? oldChangeKey,
        Dictionary<EventEntity, string> pendingReferences,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var hasAttachmentsProperty = graphEvent.TryGetProperty("hasAttachments", out var hasAttachmentsValue)
            && hasAttachmentsValue.ValueKind is JsonValueKind.True or JsonValueKind.False;
        var hasAttachments = hasAttachmentsProperty && hasAttachmentsValue.ValueKind == JsonValueKind.True;

        var oldReferencesJson = pendingReferences.GetValueOrDefault(target, target.AttachmentReferencesJson);
        var existingReferences = EventFieldCodec.DeserializeAttachments(oldReferencesJson);
        var pimFileReferences = existingReferences
            .Where(reference => string.Equals(reference.Kind, "pimFile", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Explicit hasAttachments=false owns only the outlook entries: keep pimFile
        // references, drop outlook ones, and never issue an attachment list request.
        if (hasAttachmentsProperty && !hasAttachments)
        {
            pendingReferences[target] = EventFieldCodec.SerializeAttachments(pimFileReferences);
            if (target.OutlookSyncState is AttachmentHydrationPendingState or AttachmentHydratedEmptyState)
                target.OutlookSyncState = null;
            return;
        }

        // Omitted hasAttachments is treated conservatively: preserve existing
        // references as-is instead of silently clearing them.
        if (!hasAttachmentsProperty)
            return;

        var hasOutlookReferences = existingReferences
            .Any(reference => string.Equals(reference.Kind, "outlook", StringComparison.OrdinalIgnoreCase));
        var needsHydration = isNew
            || !string.Equals(oldChangeKey, target.OutlookChangeKey, StringComparison.Ordinal)
            || (!hasOutlookReferences && target.OutlookSyncState != AttachmentHydratedEmptyState)
            || target.OutlookSyncState == AttachmentHydrationPendingState;
        if (!needsHydration)
            return;

        try
        {
            var references = await _attachments.GetOutlookAttachmentReferencesAsync(
                connection.Id, binding.GraphCalendarId, eventId, ct);
            var merged = pimFileReferences.Concat(references).ToList();
            pendingReferences[target] = EventFieldCodec.SerializeAttachments(merged);
            // A successful run owns the attachment state: an empty result is
            // authoritative too, so later unchanged syncs do not refetch.
            if (target.OutlookSyncState != "legacy-unbound")
                target.OutlookSyncState = references.Count == 0
                    ? AttachmentHydratedEmptyState
                    : null;
        }
        catch (OutlookReauthenticationRequiredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (target.OutlookSyncState != "legacy-unbound")
                target.OutlookSyncState = AttachmentHydrationPendingState;
            var (code, message) = ex is GraphRequestException graphException
                ? (graphException.StatusCode is { } statusCode ? ((int)statusCode).ToString() : "graph-error",
                    "Graph attachment metadata request failed.")
                : MapSafeSyncError(ex);

            state.Failure = 1;
            state.Status = "partial";
            state.Failures.Add(new SyncFailureSummary(eventId, target.Title, code, message));
            state.Steps.Add(new OutlookSyncStep(binding.Id.ToString(), "partial", message, now));
            binding.LastErrorCode = code;
            binding.LastErrorMessage = message;
            binding.UpdatedAt = now;
            _logger.LogWarning(
                ex,
                "Outlook attachment metadata hydration failed for binding {BindingId}, event {EventId}: {Code}",
                binding.Id,
                eventId,
                code);
        }
    }

    private async Task<EventEntity?> TryRebindLegacyEventAsync(
        OutlookConnectionEntity connection,
        JsonElement graphEvent,
        string eventId,
        List<EventEntity> pageModified,
        CancellationToken ct)
    {
        var userCalendarIds = await _db.Set<CalendarEntity>()
            .Where(c => c.UserId == connection.UserId)
            .Select(c => c.Id)
            .ToListAsync(ct);

        if (userCalendarIds.Count == 0)
            return null;

        // 1. Prefer exact Graph event ID match (includes soft-deleted legacy candidates)
        var byGraphId = await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Where(e => userCalendarIds.Contains(e.CalendarId)
                && e.Source == "outlook-ics"
                && e.OutlookEventId == eventId)
            .ToListAsync(ct);

        if (byGraphId.Count == 1)
            return byGraphId[0];

        // 2. Try iCalUId match
        var iCalUId = graphEvent.TryGetProperty("iCalUId", out var ical) && ical.ValueKind == JsonValueKind.String
            ? ical.GetString()
            : null;

        if (!string.IsNullOrEmpty(iCalUId))
        {
            var byIcal = await _db.Set<EventEntity>()
                .IgnoreQueryFilters()
                .Where(e => userCalendarIds.Contains(e.CalendarId)
                    && e.Source == "outlook-ics"
                    && (e.SourceUid == iCalUId || e.Uid == iCalUId))
                .ToListAsync(ct);

            if (byIcal.Count == 1)
                return byIcal[0];

            // 3. Duplicate iCalUId: mark all ambiguous and rebind none
            if (byIcal.Count > 1)
            {
                foreach (var evt in byIcal)
                {
                    evt.OutlookSyncState = "legacy-unbound";
                    pageModified.Add(evt);
                }
            }
        }

        return null;
    }

    private async Task MarkUnmatchedLegacyEventsAsync(
        OutlookConnectionEntity connection,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var userCalendarIds = await _db.Set<CalendarEntity>()
            .Where(c => c.UserId == connection.UserId)
            .Select(c => c.Id)
            .ToListAsync(ct);

        if (userCalendarIds.Count == 0)
            return;

        var unmatched = await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Where(e => userCalendarIds.Contains(e.CalendarId)
                && e.Source == "outlook-ics"
                && e.DeletedAt == null
                && e.OutlookSyncState == null)
            .ToListAsync(ct);

        foreach (var evt in unmatched)
        {
            evt.OutlookSyncState = "legacy-unbound";
            evt.UpdatedAt = now;
        }
    }

    private async IAsyncEnumerable<GraphPage> GetRangeViewPagesAsync(
        Guid connectionId, string calendarId,
        DateTimeOffset rangeStart, DateTimeOffset rangeEnd,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var current = rangeStart;
        while (current < rangeEnd)
        {
            var next = current.AddDays(180);
            if (next > rangeEnd) next = rangeEnd;

            var pages = _graph.GetCalendarViewAsync(connectionId, calendarId, current, next, ct);
            await foreach (var page in pages)
            {
                yield return page;
            }

            current = next;
        }
    }

    private async Task RunMissingVerificationAsync(
        OutlookConnectionEntity connection,
        OutlookCalendarBindingEntity binding,
        BindingSyncState state,
        OutlookSyncBatchEntity batch,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        Guid generation,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var missing = await _db.Set<EventEntity>()
            .IgnoreQueryFilters()
            .Where(e => e.OutlookCalendarBindingId == binding.Id
                && e.DeletedAt == null
                && e.DtStart < windowEnd
                && e.DtEnd > windowStart
                && e.LastSeenSyncGeneration != generation)
            .ToListAsync(ct);

        var modified = new List<EventEntity>();
        var pendingReferences = new Dictionary<EventEntity, string>();
        var pendingDeleted = 0;
        var pendingUpdated = 0;
        var pendingChanges = new List<EventChangeSummary>();

        try
        {
            foreach (var local in missing)
            {
                if (local.OutlookEventId is null)
                    continue;

                ct.ThrowIfCancellationRequested();

                JsonElement? remote;
                try
                {
                    remote = await _graph.GetEventAsync(
                        connection.Id, binding.GraphCalendarId, local.OutlookEventId, ct);
                }
                catch (OutlookReauthenticationRequiredException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    state.Failures.Add(new SyncFailureSummary(local.OutlookEventId, local.Title, "timeout", "Graph 读取超时"));
                    state.Failure = 1;
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    continue;
                }
                catch (GraphRequestException ex)
                {
                    // 403, 429, 5xx, etc.: keep the local event, record a safe failure.
                    var code = ex.StatusCode is { } statusCode
                        ? ((int)statusCode).ToString()
                        : "graph-error";
                    state.Failures.Add(new SyncFailureSummary(local.OutlookEventId, local.Title, code, "Graph 读取失败"));
                    state.Failure = 1;
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    continue;
                }
                catch (HttpRequestException)
                {
                    state.Failures.Add(new SyncFailureSummary(local.OutlookEventId, local.Title, "network", "网络错误"));
                    state.Failure = 1;
                    state.Status = state.ProgressMade ? "partial" : "failed";
                    _logger.LogWarning("Missing verification 网络错误，保留事件 {EventId}", local.OutlookEventId);
                    continue;
                }

                modified.Add(local);
                if (remote is null)
                {
                    local.DeletedAt = now;
                    local.DeletedByOperationId = batch.Id;
                    local.DeletedByOperationKind = "outlook-sync";
                    local.UpdatedAt = now;
                    pendingDeleted++;
                    pendingChanges.Add(new EventChangeSummary(local.OutlookEventId, local.Title, "deleted"));
                }
                else
                {
                    var oldChangeKey = local.OutlookChangeKey;
                    OutlookEventMapper.ApplyGraphEvent(
                        local, remote.Value, binding.Id, binding.PimCalendarId, connection.Id, generation);
                    await HydrateAttachmentReferencesAsync(
                        connection, binding, state, local, remote.Value, local.OutlookEventId!,
                        isNew: false, oldChangeKey, pendingReferences, now, ct);
                    local.UpdatedAt = now;
                    pendingUpdated++;
                    pendingChanges.Add(new EventChangeSummary(local.OutlookEventId, local.Title, "restored"));
                }
            }

            if (modified.Count > 0)
                await SaveHydratedEventsAsync(connection.UserId, pendingReferences, ct);
        }
        catch
        {
            foreach (var entity in modified)
            {
                var entry = _db.Entry(entity);
                if (entry.State == EntityState.Modified)
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                entry.State = EntityState.Unchanged;
            }
            throw;
        }

        state.Deleted += pendingDeleted;
        state.Updated += pendingUpdated;
        state.Changes.AddRange(pendingChanges);
    }

    private static List<Guid> ParseRetryableBindingIds(string perCalendarJson)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(perCalendarJson);
        }
        catch (JsonException)
        {
            throw new DomainException(02009, "无效的同步历史记录格式。");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                throw new DomainException(02009, "无效的同步历史记录格式。");

            var result = new List<Guid>();
            var seenIds = new HashSet<Guid>();
            foreach (var entry in root.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new DomainException(02009, "无效的同步历史记录格式。");

                if (!entry.TryGetProperty("bindingId", out var bindingIdProp)
                    || bindingIdProp.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(bindingIdProp.GetString(), out var bindingId))
                    throw new DomainException(02009, "无效的同步历史记录格式。");

                if (!entry.TryGetProperty("status", out var statusProp)
                    || statusProp.ValueKind != JsonValueKind.String)
                    throw new DomainException(02009, "无效的同步历史记录格式。");

                var knownStatuses = new HashSet<string>(StringComparer.Ordinal)
                    { "failed", "partial", "completed", "canceled" };
                var status = statusProp.GetString()!;
                if (!knownStatuses.Contains(status))
                    throw new DomainException(02009, "无效的同步历史记录格式。");

                if (!seenIds.Add(bindingId))
                    throw new DomainException(02009, "无效的同步历史记录格式。");

                if (status == "failed" || status == "partial")
                    result.Add(bindingId);
            }

            if (result.Count == 0)
                throw new DomainException(02009, "没有可重试的日历绑定。");

            return result;
        }
    }

    private static OutlookSyncBatchResponse MapBatch(OutlookSyncBatchEntity batch)
    {
        var steps = string.IsNullOrEmpty(batch.StepsJson) || batch.StepsJson == "[]"
            ? Array.Empty<OutlookSyncStep>()
            : JsonSerializer.Deserialize<OutlookSyncStep[]>(batch.StepsJson) ?? Array.Empty<OutlookSyncStep>();

        return new OutlookSyncBatchResponse(
            batch.Id,
            batch.Provider,
            batch.Status,
            batch.ReadCount,
            batch.CreatedCount,
            batch.UpdatedCount,
            batch.ConflictCount,
            batch.ConfirmationCount,
            batch.FailureCount,
            steps,
            batch.ErrorSummary,
            batch.StartedAt,
            batch.FinishedAt,
            batch.Mode,
            batch.RequestedWindowStart,
            batch.RequestedWindowEnd,
            batch.PerCalendarJson,
            batch.CancelRequested);
    }

    private static (string code, string message) MapSafeSyncError(Exception ex)
    {
        if (ex.Message == "Invalid nextLink rejected")
            return ("invalid-next-link", "分页链接校验失败");

        return ("unknown", "未知错误");
    }
}
