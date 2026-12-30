using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Notifications;

public sealed class NotificationQueryService(
    PimDbContext db,
    ICurrentUserService currentUser,
    TimeProvider clock)
{
    private Guid UserId => currentUser.UserId ?? throw new DomainException(40101, "请先登录");

    public async Task<NotificationListResponse> ListAsync(
        int limit,
        long? beforeCursor,
        CancellationToken ct,
        string? deviceId = null)
    {
        var userId = UserId;
        var normalizedDeviceId = NotificationDeviceId.NormalizeOptional(deviceId);
        string[]? enabledCategoryKeys = null;
        if (normalizedDeviceId.Length > 0)
        {
            var device = await NotificationDevicePreferences.LoadAsync(
                db, userId, normalizedDeviceId, ct);
            if (!device.InAppEnabled || !device.NotificationsEnabled)
                return new NotificationListResponse([], 0);
            enabledCategoryKeys = device.Categories
                .Where(item => item.Value)
                .Select(item => item.Key)
                .ToArray();
        }
        limit = Math.Clamp(limit, 1, 100);
        var now = clock.GetUtcNow();
        var retentionCutoff = now.AddDays(-90);
        var query = db.NotificationEvents
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.InAppVisible &&
                        e.CreatedAt >= retentionCutoff &&
                        (e.ExpiresAt == null || e.ExpiresAt > now));
        if (enabledCategoryKeys is not null)
            query = query.Where(e => enabledCategoryKeys.Contains(e.CategoryKey));
        if (beforeCursor is > 0)
            query = query.Where(e => e.Sequence < beforeCursor.Value);
        var entities = await query
            .OrderByDescending(e => e.Sequence)
            .Take(limit)
            .ToListAsync(ct);
        var states = normalizedDeviceId.Length == 0
            ? new Dictionary<Guid, NotificationEventDeviceStateEntity>()
            : await db.NotificationEventDeviceStates
                .AsNoTracking()
                .Where(x => x.UserId == userId && x.DeviceId == normalizedDeviceId &&
                            entities.Select(e => e.Id).Contains(x.EventId))
                .ToDictionaryAsync(x => x.EventId, ct);
        var items = entities
            .Where(entity => !states.TryGetValue(entity.Id, out var state) ||
                             state.DismissedAt is null)
            .Select(entity => Map(
                entity,
                states.TryGetValue(entity.Id, out var state) && state.DismissedAt is not null))
            .ToList();
        var unreadQuery = db.NotificationEvents
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.InAppVisible && e.ReadAt == null &&
                        e.CreatedAt >= retentionCutoff &&
                        (e.ExpiresAt == null || e.ExpiresAt > now));
        if (enabledCategoryKeys is not null)
            unreadQuery = unreadQuery.Where(e => enabledCategoryKeys.Contains(e.CategoryKey));
        if (normalizedDeviceId.Length > 0)
        {
            var visibleEventIds = await unreadQuery.Select(e => e.Id).ToListAsync(ct);
            var hiddenEventIds = await db.NotificationEventDeviceStates
                .AsNoTracking()
                .Where(state => state.UserId == userId && state.DeviceId == normalizedDeviceId &&
                                visibleEventIds.Contains(state.EventId) &&
                                state.DismissedAt != null)
                .Select(state => state.EventId)
                .ToListAsync(ct);
            unreadQuery = unreadQuery.Where(item => !hiddenEventIds.Contains(item.Id));
        }
        var unread = await unreadQuery.CountAsync(ct);
        return new NotificationListResponse(items, unread);
    }

    public async Task<NotificationDto?> GetAsync(
        Guid id,
        string? deviceId,
        CancellationToken ct)
    {
        var userId = UserId;
        var now = clock.GetUtcNow();
        var entity = await db.NotificationEvents
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id &&
                                         item.UserId == userId &&
                                         item.CreatedAt >= now.AddDays(-90) &&
                                         (item.ExpiresAt == null || item.ExpiresAt > now), ct);
        if (entity is null) return null;

        var normalizedDeviceId = NotificationDeviceId.NormalizeOptional(deviceId);
        if (normalizedDeviceId.Length == 0) return Map(entity);

        var preferences = await NotificationDevicePreferences.LoadAsync(
            db, userId, normalizedDeviceId, ct);
        var state = await db.NotificationEventDeviceStates
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId &&
                                          item.DeviceId == normalizedDeviceId &&
                                          item.EventId == id, ct);
        var dismissed = state?.DismissedAt is not null;
        var suppressed = !preferences.AllowsSystemPush(entity.EventType) ||
                         (state?.SuppressedAt is not null &&
                          state.SuppressionReason != "in_app_disabled");
        return Map(entity, dismissed, suppressed);
    }

    public async Task<NotificationReadResponse> MarkReadAsync(Guid id, CancellationToken ct)
    {
        var userId = UserId;
        var entity = await db.NotificationEvents
            .SingleOrDefaultAsync(e => e.Id == id && e.UserId == userId, ct)
            ?? throw new DomainException(40401, "通知不存在");
        if (entity.ReadAt is null)
        {
            entity.ReadAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
            await SuppressPendingDeliveriesAsync(entity.UserId, [entity.Id], "account_read", "账号已读，其他设备不再弹出", ct);
        }
        return new NotificationReadResponse(entity.Id, entity.ReadAt);
    }

    public async Task<NotificationReadAllResponse> MarkAllReadAsync(CancellationToken ct)
    {
        var userId = UserId;
        var now = clock.GetUtcNow();
        if (db.Database.IsNpgsql())
        {
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var command = connection.CreateCommand();
                command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                command.CommandText = $"""
                WITH marked AS (
                    UPDATE notification_events
                    SET read_at = @now
                    WHERE user_id = @user_id
                      AND in_app_visible
                      AND read_at IS NULL
                    RETURNING id
                ), suppressed AS (
                    UPDATE notification_deliveries AS delivery
                    SET status = @suppressed_status,
                        last_error_code = @error_code,
                        last_error_message = @error_message,
                        updated_at = @now
                    FROM marked
                    WHERE delivery.user_id = @user_id
                      AND delivery.event_id = marked.id
                      AND delivery.status IN (@pending_status, @retrying_status)
                    RETURNING delivery.id
                )
                SELECT COUNT(*)::integer
                FROM marked
                """;
                AddParameter(command, "now", now);
                AddParameter(command, "user_id", userId);
                AddParameter(command, "suppressed_status", NotificationDeliveryStatuses.Suppressed);
                AddParameter(command, "error_code", "account_read");
                AddParameter(command, "error_message", "账号已读，其他设备不再弹出");
                AddParameter(command, "pending_status", NotificationDeliveryStatuses.Pending);
                AddParameter(command, "retrying_status", NotificationDeliveryStatuses.Retrying);

                var result = await command.ExecuteScalarAsync(ct);
                return new NotificationReadAllResponse(Convert.ToInt32(result));
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        if (db.Database.IsRelational())
        {
            var eventIds = await db.NotificationEvents
                .Where(e => e.UserId == userId && e.InAppVisible && e.ReadAt == null)
                .Select(e => e.Id)
                .ToArrayAsync(ct);
            var updated = await db.NotificationEvents
                .Where(e => e.UserId == userId && e.InAppVisible && e.ReadAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.ReadAt, now), ct);
            await SuppressPendingDeliveriesAsync(
                userId,
                eventIds,
                "account_read",
                "账号已读，其他设备不再弹出",
                ct);
            return new NotificationReadAllResponse(updated);
        }

        var items = await db.NotificationEvents
            .Where(e => e.UserId == userId && e.InAppVisible && e.ReadAt == null)
            .ToListAsync(ct);
        foreach (var item in items) item.ReadAt = now;
        await db.SaveChangesAsync(ct);
        await SuppressPendingDeliveriesAsync(
            userId,
            items.Select(x => x.Id).ToArray(),
            "account_read",
            "账号已读，其他设备不再弹出",
            ct);
        return new NotificationReadAllResponse(items.Count);
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private async Task SuppressPendingDeliveriesAsync(
        Guid userId,
        IReadOnlyCollection<Guid> eventIds,
        string errorCode,
        string message,
        CancellationToken ct)
    {
        if (eventIds.Count == 0) return;
        var now = clock.GetUtcNow();
        if (db.Database.IsRelational())
        {
            await db.NotificationDeliveries
                .Where(x => x.UserId == userId && eventIds.Contains(x.EventId) &&
                            (x.Status == NotificationDeliveryStatuses.Pending ||
                             x.Status == NotificationDeliveryStatuses.Retrying))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, NotificationDeliveryStatuses.Suppressed)
                    .SetProperty(x => x.LastErrorCode, errorCode)
                    .SetProperty(x => x.LastErrorMessage, message)
                    .SetProperty(x => x.UpdatedAt, now), ct);
            return;
        }

        var deliveries = await db.NotificationDeliveries
            .Where(x => x.UserId == userId && eventIds.Contains(x.EventId) &&
                        (x.Status == NotificationDeliveryStatuses.Pending ||
                         x.Status == NotificationDeliveryStatuses.Retrying))
            .ToListAsync(ct);
        foreach (var delivery in deliveries)
        {
            delivery.Status = NotificationDeliveryStatuses.Suppressed;
            delivery.LastErrorCode = errorCode;
            delivery.LastErrorMessage = message;
            delivery.UpdatedAt = now;
        }
        if (deliveries.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task<NotificationDismissResponse> DismissAsync(
        Guid id,
        string? deviceId,
        CancellationToken ct)
    {
        var userId = UserId;
        var normalizedDeviceId = NotificationDeviceId.NormalizeRequired(deviceId);
        var notification = await db.NotificationEvents
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct)
            ?? throw new DomainException(40401, "通知不存在");
        var now = clock.GetUtcNow();
        var state = await db.NotificationEventDeviceStates
            .SingleOrDefaultAsync(x => x.EventId == id && x.DeviceId == normalizedDeviceId, ct);
        if (state is null)
        {
            state = new NotificationEventDeviceStateEntity
            {
                EventId = notification.Id,
                UserId = userId,
                DeviceId = normalizedDeviceId,
                CreatedAt = now
            };
            db.NotificationEventDeviceStates.Add(state);
        }
        state.DismissedAt ??= now;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await db.NotificationDeliveries
            .Where(x => x.EventId == id && x.UserId == userId && x.DeviceId == normalizedDeviceId &&
                        (x.Status == NotificationDeliveryStatuses.Pending ||
                         x.Status == NotificationDeliveryStatuses.Retrying))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, NotificationDeliveryStatuses.Suppressed)
                .SetProperty(x => x.LastErrorCode, "device_dismissed")
                .SetProperty(x => x.LastErrorMessage, "用户关闭了当前设备上的通知")
                .SetProperty(x => x.UpdatedAt, now), ct);
        return new NotificationDismissResponse(id, normalizedDeviceId, state.DismissedAt.Value);
    }

    public async Task<NotificationClickedResponse> MarkClickedAsync(
        Guid id,
        string? deviceId,
        CancellationToken ct)
    {
        var userId = UserId;
        var normalizedDeviceId = NotificationDeviceId.NormalizeRequired(deviceId);
        var notification = await db.NotificationEvents
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (notification is null)
            throw new DomainException(40401, "通知不存在");

        var now = clock.GetUtcNow();
        var state = await db.NotificationEventDeviceStates
            .SingleOrDefaultAsync(
                x => x.EventId == id && x.UserId == userId && x.DeviceId == normalizedDeviceId,
                ct);
        if (state is null)
        {
            state = new NotificationEventDeviceStateEntity
            {
                EventId = id,
                UserId = userId,
                DeviceId = normalizedDeviceId,
                CreatedAt = now
            };
            db.NotificationEventDeviceStates.Add(state);
        }

        state.ClickedAt ??= now;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new NotificationClickedResponse(id, normalizedDeviceId, state.ClickedAt.Value);
    }

    public async Task<NotificationLocalPostAcceptedResponse> MarkLocalPostAcceptedAsync(
        Guid id,
        string? deviceId,
        CancellationToken ct)
    {
        var userId = UserId;
        var normalizedDeviceId = NotificationDeviceId.NormalizeRequired(deviceId);
        var now = clock.GetUtcNow();
        if (!db.Database.IsRelational())
            return await MarkLocalPostAcceptedInTransactionAsync(
                id, userId, normalizedDeviceId, now, ct);

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // Npgsql retries reject transactions started outside their execution strategy.
            // Clear tracked state before a replay so a committed/unknown first attempt cannot
            // leave stale notification or device-state entities in the next attempt.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var response = await MarkLocalPostAcceptedInTransactionAsync(
                id, userId, normalizedDeviceId, now, ct);
            await transaction.CommitAsync(ct);
            return response;
        });
    }

    private async Task<NotificationLocalPostAcceptedResponse> MarkLocalPostAcceptedInTransactionAsync(
        Guid id,
        Guid userId,
        string normalizedDeviceId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var notification = await db.NotificationEvents
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct)
            ?? throw new DomainException(40401, "通知不存在");
        var localPostAcceptedAt = await RecordLocalPostAcceptedAsync(
            notification.Id, userId, normalizedDeviceId, now, ct);
        var categoryKey = string.IsNullOrWhiteSpace(notification.CategoryKey)
            ? NotificationCategories.ForEventType(notification.EventType)
            : notification.CategoryKey;
        var isServerClassifiedWebDevice = categoryKey == NotificationCategoryKeys.NotesSummaryReady &&
            await db.NotificationDevicePreferences
                .AsNoTracking()
                .AnyAsync(preference => preference.UserId == userId &&
                                        preference.DeviceId == normalizedDeviceId &&
                                        preference.Platform == "web", ct);
        if (isServerClassifiedWebDevice)
            await MarkSummaryReadAndSuppressPendingAsync(notification, userId, now, ct);

        return new NotificationLocalPostAcceptedResponse(
            notification.Id, normalizedDeviceId, localPostAcceptedAt);
    }

    private async Task<DateTimeOffset> RecordLocalPostAcceptedAsync(
        Guid eventId,
        Guid userId,
        string deviceId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notification_event_device_states
                    (id, event_id, user_id, device_id, local_post_accepted_at, created_at, updated_at)
                VALUES ({Guid.NewGuid()}, {eventId}, {userId}, {deviceId}, {now}, {now}, {now})
                ON CONFLICT (event_id, device_id) DO NOTHING
                """, ct);
            await db.NotificationEventDeviceStates
                .Where(state => state.EventId == eventId &&
                                state.UserId == userId &&
                                state.DeviceId == deviceId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(
                        state => state.LocalPostAcceptedAt,
                        state => state.LocalPostAcceptedAt ?? now)
                    .SetProperty(state => state.UpdatedAt, now), ct);
            return await db.NotificationEventDeviceStates
                .AsNoTracking()
                .Where(state => state.EventId == eventId &&
                                state.UserId == userId &&
                                state.DeviceId == deviceId)
                .Select(state => state.LocalPostAcceptedAt!.Value)
                .SingleAsync(ct);
        }

        var state = await db.NotificationEventDeviceStates
            .SingleOrDefaultAsync(item => item.EventId == eventId &&
                                          item.UserId == userId &&
                                          item.DeviceId == deviceId, ct);
        if (state is null)
        {
            state = new NotificationEventDeviceStateEntity
            {
                EventId = eventId,
                UserId = userId,
                DeviceId = deviceId,
                LocalPostAcceptedAt = now,
                CreatedAt = now
            };
            db.NotificationEventDeviceStates.Add(state);
        }
        else
        {
            state.LocalPostAcceptedAt ??= now;
        }
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return state.LocalPostAcceptedAt!.Value;
    }

    private async Task MarkSummaryReadAndSuppressPendingAsync(
        NotificationEventEntity notification,
        Guid userId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH accepted_event AS (
                    UPDATE notification_events
                    SET read_at = COALESCE(read_at, {now}),
                        updated_at = CASE WHEN read_at IS NULL THEN {now} ELSE updated_at END
                    WHERE id = {notification.Id} AND user_id = {userId}
                    RETURNING id
                )
                UPDATE notification_deliveries AS delivery
                SET status = {NotificationDeliveryStatuses.Suppressed},
                    last_error_code = {"account_read"},
                    last_error_message = {"账号已读，其他设备不再弹出"},
                    updated_at = {now}
                FROM accepted_event
                WHERE delivery.user_id = {userId}
                  AND delivery.event_id = accepted_event.id
                  AND delivery.status IN ({NotificationDeliveryStatuses.Pending},
                                           {NotificationDeliveryStatuses.Retrying})
                """, ct);
            return;
        }

        notification.ReadAt ??= now;
        notification.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        var pendingDeliveries = db.NotificationDeliveries
            .Where(delivery => delivery.UserId == userId &&
                               delivery.EventId == notification.Id &&
                               (delivery.Status == NotificationDeliveryStatuses.Pending ||
                                delivery.Status == NotificationDeliveryStatuses.Retrying));
        if (db.Database.IsRelational())
        {
            await pendingDeliveries.ExecuteUpdateAsync(setters => setters
                .SetProperty(delivery => delivery.Status, NotificationDeliveryStatuses.Suppressed)
                .SetProperty(delivery => delivery.LastErrorCode, "account_read")
                .SetProperty(delivery => delivery.LastErrorMessage, "账号已读，其他设备不再弹出")
                .SetProperty(delivery => delivery.UpdatedAt, now), ct);
            return;
        }

        var deliveries = await pendingDeliveries.ToListAsync(ct);
        foreach (var delivery in deliveries)
        {
            delivery.Status = NotificationDeliveryStatuses.Suppressed;
            delivery.LastErrorCode = "account_read";
            delivery.LastErrorMessage = "账号已读，其他设备不再弹出";
            delivery.UpdatedAt = now;
        }
        if (deliveries.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task<NotificationResolveResponse> ResolveAsync(Guid id, CancellationToken ct)
    {
        var userId = UserId;
        var entity = await db.NotificationEvents
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct)
            ?? throw new DomainException(40401, "通知不存在");
        var now = clock.GetUtcNow();
        entity.ResolvedAt ??= now;
        entity.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new NotificationResolveResponse(id, entity.ResolvedAt.Value);
    }

    public async Task<NotificationDeliveryListResponse> ListDeliveriesAsync(
        int limit,
        string? status,
        CancellationToken ct)
    {
        var userId = UserId;
        limit = Math.Clamp(limit, 1, 100);
        var query = db.NotificationDeliveries
            .AsNoTracking()
            .Where(d => d.UserId == userId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim();
            if (!NotificationDeliveryStatuses.All.Contains(normalized, StringComparer.Ordinal))
                throw new DomainException(40001, "投递状态筛选无效");
            query = query.Where(d => d.Status == normalized);
        }

        var items = await query
            .OrderByDescending(d => d.CreatedAt)
            .Take(limit)
            .Select(d => new NotificationDeliveryDto(
                d.Id,
                d.EventId,
                d.Event.EventType,
                d.Event.Title,
                d.Channel,
                d.DeviceId,
                d.Status,
                d.AttemptCount,
                d.NextAttemptAt,
                d.LastErrorCode,
                d.LastErrorMessage,
                d.CreatedAt,
                d.DeliveredAt,
                d.DeadLetteredAt))
            .ToListAsync(ct);
        return new NotificationDeliveryListResponse(items);
    }

    public async Task<NotificationDeliveryDto> RetryDeliveryAsync(Guid id, CancellationToken ct)
    {
        var userId = UserId;
        var now = clock.GetUtcNow();
        if (!db.Database.IsNpgsql())
            return await RetryDeliveryTrackedAsync(id, userId, now, ct);

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var current = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(d => d.Id == id && d.UserId == userId)
                .Select(d => new
                {
                    d.EventId,
                    d.SubscriptionId,
                    d.Status
                })
                .SingleOrDefaultAsync(ct)
                ?? throw new DomainException(40401, "投递记录不存在");

            var notification = await db.NotificationEvents
                .FromSqlInterpolated($"""
                    SELECT * FROM notification_events
                    WHERE id = {current.EventId}
                      AND user_id = {userId}
                    FOR SHARE
                    """)
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(ct)
                ?? throw new DomainException(40401, "通知不存在");

            if (notification.CreatedAt < now.AddDays(-90) ||
                notification.ExpiresAt is { } expiry && expiry <= now)
                throw new DomainException(40901, "通知超过 90 天留存期限，不能重新投递");
            if (notification.ResolvedAt is not null)
                throw new DomainException(40901, "通知对应的问题已解决，不能重新投递");

            // A worker claim can land between the read above and the write below. Retry only
            // flips a row that is still DeadLetter/Skipped; once claimed or accepted by a
            // provider the conditional update matches nothing, so Processing/ProviderAccepted can never be
            // rewritten to Pending.
            if (current.Status is NotificationDeliveryStatuses.Pending
                or NotificationDeliveryStatuses.Retrying
                or NotificationDeliveryStatuses.Processing)
                return await CommitAndLoadAsync(transaction, id, userId, ct);
            if (current.Status != NotificationDeliveryStatuses.DeadLetter &&
                current.Status != NotificationDeliveryStatuses.Skipped)
                throw new DomainException(40901, "仅失败或跳过的投递可以重试");

            // Lock the event before subscription and delivery, matching worker dispatch and
            // attention resolution so a resolved event cannot be reopened after a stale read.
            var activeSubscription = await db.NotificationSubscriptions
                .FromSqlInterpolated($"""
                    SELECT * FROM notification_subscriptions
                    WHERE id = {current.SubscriptionId}
                      AND user_id = {userId}
                      AND status = 'Active'
                    FOR SHARE
                    """)
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(ct);
            if (activeSubscription is null)
                throw new DomainException(40901, "推送订阅已失效，请在通知设置中重新启用该设备通知");

            var reopened = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE notification_deliveries
                SET status = {NotificationDeliveryStatuses.Pending},
                    attempt_count = 0,
                    next_attempt_at = {now},
                    locked_until = NULL,
                    locked_by = NULL,
                    last_error_code = NULL,
                    last_error_message = NULL,
                    dead_lettered_at = NULL,
                    updated_at = {now}
                WHERE id = {id}
                  AND user_id = {userId}
                  AND status IN ({NotificationDeliveryStatuses.DeadLetter},
                                 {NotificationDeliveryStatuses.Skipped})
                """, ct);
            if (reopened == 0)
            {
                // Lost the race to a worker claim or another retry: report the real state
                // instead of pretending this call reopened the delivery.
                db.ChangeTracker.Clear();
                var latest = await db.NotificationDeliveries
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(d => d.Id == id && d.UserId == userId)
                    .Select(d => d.Status)
                    .SingleOrDefaultAsync(ct);
                if (latest is NotificationDeliveryStatuses.Pending
                    or NotificationDeliveryStatuses.Retrying
                    or NotificationDeliveryStatuses.Processing)
                    return await CommitAndLoadAsync(transaction, id, userId, ct);
                throw new DomainException(40901, "仅失败或跳过的投递可以重试");
            }

            return await CommitAndLoadAsync(transaction, id, userId, ct);
        });
    }

    public async Task<NotificationDto> RetryEventAsync(Guid id, CancellationToken ct)
    {
        var userId = UserId;
        var now = clock.GetUtcNow();
        NotificationEventEntity eventEntity;
        if (db.Database.IsNpgsql())
        {
            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var retryTransaction = await db.Database.BeginTransactionAsync(ct);
                var lockedEvent = await db.NotificationEvents
                    .FromSqlInterpolated($"""
                        SELECT * FROM notification_events
                        WHERE id = {id}
                          AND user_id = {userId}
                        FOR UPDATE
                        """)
                    .IgnoreQueryFilters()
                    .SingleOrDefaultAsync(ct)
                    ?? throw new DomainException(40401, "通知不存在");
                ValidateEventRetry(lockedEvent, now);
                ReopenEventFanout(lockedEvent, now);
                await db.SaveChangesAsync(ct);
                var result = Map(lockedEvent);
                await retryTransaction.CommitAsync(ct);
                return result;
            });
        }

        eventEntity = await db.NotificationEvents
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct)
            ?? throw new DomainException(40401, "通知不存在");
        ValidateEventRetry(eventEntity, now);
        ReopenEventFanout(eventEntity, now);
        await db.SaveChangesAsync(ct);
        return Map(eventEntity);
    }

    private static void ValidateEventRetry(NotificationEventEntity eventEntity, DateTimeOffset now)
    {
        if (eventEntity.CreatedAt < now.AddDays(-90) ||
            eventEntity.ExpiresAt is { } expiry && expiry <= now)
            throw new DomainException(40901, "通知超过 90 天留存期限，不能重新投递");
        if (eventEntity.ResolvedAt is not null)
            throw new DomainException(40901, "通知对应的问题已解决，不能重新投递");
        if (eventEntity.FanoutStatus is not ("DeadLetter" or "Failed"))
            throw new DomainException(40901, "仅分发死信可以重试");
        if (eventEntity.ReadAt is not null || eventEntity.InvalidatedAt is not null)
            throw new DomainException(40901, "已读或失效通知不能重新投递");
    }

    private static void ReopenEventFanout(NotificationEventEntity eventEntity, DateTimeOffset now)
    {
        eventEntity.FanoutStatus = "Pending";
        eventEntity.FanoutAttempts = 0;
        eventEntity.NextFanoutAt = now;
        eventEntity.LockedUntil = null;
        eventEntity.LastErrorCode = null;
        eventEntity.LastErrorMessage = null;
        eventEntity.FanoutCompletedAt = null;
        eventEntity.UpdatedAt = now;
    }

    private async Task<NotificationDeliveryDto> CommitAndLoadAsync(
        IDbContextTransaction transaction,
        Guid id,
        Guid userId,
        CancellationToken ct)
    {
        // Load while the transaction is still owned by this scope: EF attaches the
        // CurrentTransaction to every command, and a completed transaction is unusable.
        var result = await LoadDeliveryAsync(id, userId, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<NotificationDeliveryDto> RetryDeliveryTrackedAsync(
        Guid id,
        Guid userId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var delivery = await db.NotificationDeliveries
            .Include(d => d.Event)
            .SingleOrDefaultAsync(d => d.Id == id && d.UserId == userId, ct)
            ?? throw new DomainException(40401, "投递记录不存在");
        if (delivery.Event.CreatedAt < now.AddDays(-90) ||
            delivery.Event.ExpiresAt is { } expiry && expiry <= now)
            throw new DomainException(40901, "通知超过 90 天留存期限，不能重新投递");
        if (delivery.Event.ResolvedAt is not null)
            throw new DomainException(40901, "通知对应的问题已解决，不能重新投递");
        if (delivery.Status is NotificationDeliveryStatuses.Pending
            or NotificationDeliveryStatuses.Retrying
            or NotificationDeliveryStatuses.Processing)
            return MapDelivery(delivery);
        if (delivery.Status != NotificationDeliveryStatuses.DeadLetter &&
            delivery.Status != NotificationDeliveryStatuses.Skipped)
            throw new DomainException(40901, "仅失败或跳过的投递可以重试");

        var subscription = await db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == delivery.SubscriptionId, ct);
        if (subscription is null || subscription.Status != "Active" ||
            subscription.UserId != userId)
            throw new DomainException(40901, "推送订阅已失效，请在通知设置中重新启用该设备通知");

        delivery.Status = NotificationDeliveryStatuses.Pending;
        delivery.AttemptCount = 0;
        delivery.NextAttemptAt = now;
        delivery.LockedUntil = null;
        delivery.LockedBy = null;
        delivery.LastErrorCode = null;
        delivery.LastErrorMessage = null;
        delivery.DeadLetteredAt = null;
        delivery.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return MapDelivery(delivery);
    }

    private async Task<NotificationDeliveryDto> LoadDeliveryAsync(
        Guid id,
        Guid userId,
        CancellationToken ct)
    {
        var delivery = await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Include(d => d.Event)
            .AsNoTracking()
            .SingleAsync(d => d.Id == id && d.UserId == userId, ct);
        return MapDelivery(delivery);
    }

    public async Task<IReadOnlyList<NotificationDto>> ReadStreamBatchAsync(
        Guid userId,
        long afterCursor,
        int limit,
        CancellationToken ct,
        string? deviceId = null)
    {
        var normalizedDeviceId = NotificationDeviceId.NormalizeOptional(deviceId);
        string[]? enabledCategoryKeys = null;
        if (normalizedDeviceId.Length > 0)
        {
            var device = await NotificationDevicePreferences.LoadAsync(
                db, userId, normalizedDeviceId, ct);
            if (!device.InAppEnabled || !device.NotificationsEnabled) return [];
            enabledCategoryKeys = device.Categories
                .Where(item => item.Value)
                .Select(item => item.Key)
                .ToArray();
        }
        limit = Math.Clamp(limit, 1, 100);
        var now = clock.GetUtcNow();
        var query = db.NotificationEvents
            .AsNoTracking()
            .Where(e => e.UserId == userId &&
                        e.InAppVisible &&
                        e.CreatedAt >= now.AddDays(-90) &&
                        (e.ExpiresAt == null || e.ExpiresAt > now) &&
                        e.Sequence > afterCursor);
        if (enabledCategoryKeys is not null)
            query = query.Where(e => enabledCategoryKeys.Contains(e.CategoryKey));
        var entities = await query
            .OrderBy(e => e.Sequence)
            .Take(limit)
            .ToListAsync(ct);
        if (normalizedDeviceId.Length == 0) return entities.Select(entity => Map(entity)).ToList();
        var hidden = await db.NotificationEventDeviceStates
            .AsNoTracking()
            .Where(x => x.UserId == userId && x.DeviceId == normalizedDeviceId &&
                        entities.Select(e => e.Id).Contains(x.EventId) &&
                        (x.DismissedAt != null || x.SuppressedAt != null))
            .Select(x => x.EventId)
            .ToListAsync(ct);
        return entities.Where(x => !hidden.Contains(x.Id)).Select(entity => Map(entity)).ToList();
    }

    public async Task<long> LatestCursorAsync(Guid userId, CancellationToken ct) =>
        await db.NotificationEvents
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.InAppVisible &&
                        e.CreatedAt >= clock.GetUtcNow().AddDays(-90) &&
                        (e.ExpiresAt == null || e.ExpiresAt > clock.GetUtcNow()))
            .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

    private static NotificationDto Map(
        NotificationEventEntity entity,
        bool dismissed = false,
        bool deviceSuppressed = false) =>
        new(
            entity.Id,
            entity.Sequence,
            entity.EventType,
            entity.Title,
            entity.Body,
            entity.DetailUrl,
            entity.ReadAt is not null,
            entity.CreatedAt,
            entity.ReadAt,
            string.IsNullOrWhiteSpace(entity.CategoryKey)
                ? NotificationCategories.ForEventType(entity.EventType)
                : entity.CategoryKey,
            dismissed,
            entity.InvalidatedAt is not null,
            entity.ResolvedAt,
            entity.SourceNoteId,
            entity.SourceRunId,
            entity.SourceVersionId,
            entity.SourceObjectId,
            deviceSuppressed);

    private static NotificationDeliveryDto MapDelivery(NotificationDeliveryEntity delivery) =>
        new(
            delivery.Id,
            delivery.EventId,
            delivery.Event.EventType,
            delivery.Event.Title,
            delivery.Channel,
            delivery.DeviceId,
            delivery.Status,
            delivery.AttemptCount,
            delivery.NextAttemptAt,
            delivery.LastErrorCode,
            delivery.LastErrorMessage,
            delivery.CreatedAt,
            delivery.DeliveredAt,
            delivery.DeadLetteredAt);
}
