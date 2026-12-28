using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Pim.Core.Notifications;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;

namespace Pim.Infrastructure.Notifications;

public sealed class NotificationDeliveryWorker(
    PimDbContext db,
    IEnumerable<INotificationPushTransport> transports,
    ISecretProtector protector,
    IOptions<NotificationDispatcherOptions> options,
    TimeProvider clock,
    ILogger<NotificationDeliveryWorker> logger)
{
    public sealed record DeliveryClaim(Guid Id, string Owner);

    private NotificationDispatcherOptions Options => options.Value;
    private INotificationPushTransport? TransportFor(string channel) =>
        transports.FirstOrDefault(transport => transport.Channel == channel);

    public async Task RunOnceAsync(CancellationToken ct)
    {
        await FanoutOnceAsync(ct);
        await DeliverOnceAsync(ct);
    }

    public async Task PurgeExpiredEventsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now.AddDays(-90);
        while (true)
        {
            var expiredIds = await db.NotificationEvents
                .IgnoreQueryFilters()
                .Where(item => item.CreatedAt < cutoff || item.ExpiresAt <= now)
                .OrderBy(item => item.CreatedAt)
                .Select(item => item.Id)
                .Take(500)
                .ToArrayAsync(ct);
            if (expiredIds.Length == 0) return;

            await db.NotificationEvents
                .IgnoreQueryFilters()
                .Where(item => expiredIds.Contains(item.Id))
                .ExecuteDeleteAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    public async Task FanoutOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var claimed = await ClaimEventsAsync(now, ct);
        foreach (var eventId in claimed)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var notification = await db.NotificationEvents
                    .IgnoreQueryFilters()
                    .SingleOrDefaultAsync(e => e.Id == eventId, ct);
                if (notification is null) continue;
                if ((notification.ExpiresAt is { } expiry && expiry <= now) ||
                    notification.CreatedAt < now.AddDays(-90))
                {
                    await db.NotificationEvents
                        .Where(item => item.Id == eventId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.FanoutStatus, "Completed")
                            .SetProperty(item => item.FanoutCompletedAt, now)
                            .SetProperty(item => item.LockedUntil, (DateTimeOffset?)null)
                            .SetProperty(item => item.LastErrorCode, (string?)null)
                            .SetProperty(item => item.LastErrorMessage, (string?)null), ct);
                    continue;
                }
                if (notification.ResolvedAt is not null)
                {
                    await db.NotificationEvents
                        .Where(item => item.Id == eventId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.FanoutStatus, "Completed")
                            .SetProperty(item => item.FanoutCompletedAt, now)
                            .SetProperty(item => item.LockedUntil, (DateTimeOffset?)null)
                            .SetProperty(item => item.LastErrorCode, (string?)null)
                            .SetProperty(item => item.LastErrorMessage, (string?)null), ct);
                    continue;
                }

                var subscriptions = new List<NotificationSubscriptionEntity>();
                if (notification.PushEligible)
                {
                    var snapshot = NotificationEventSnapshot.Read(
                        notification.EligibleSubscriptionIdsJson);
                    if (snapshot is null || snapshot.Length > 0)
                    {
                        var query = db.NotificationSubscriptions
                            .IgnoreQueryFilters()
                            .AsNoTracking()
                            .Where(s => s.UserId == notification.UserId &&
                                        s.Status == "Active");
                        if (snapshot is not null)
                            query = query.Where(s => snapshot.Contains(s.Id));
                        subscriptions = await query.ToListAsync(ct);
                    }
                }
                var suppressedDeviceIds = (await db.NotificationEventDeviceStates
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(state => state.EventId == eventId && state.SuppressedAt != null &&
                                    state.SuppressionReason != "in_app_disabled")
                    .Select(state => state.DeviceId)
                    .ToListAsync(ct))
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var subscription in subscriptions)
                {
                    if (suppressedDeviceIds.Contains(subscription.DeviceId)) continue;
                    var snapshot = await NotificationDevicePreferences.LoadAsync(
                        db, notification.UserId, subscription.DeviceId, ct);
                    if (!snapshot.AllowsSystemPush(notification.EventType))
                        continue;
                    var nextAttemptAt = snapshot.IsInDnd(now)
                        ? snapshot.NextAllowedAt(now)
                        : now;
                    await InsertDeliveryAsync(notification, subscription, nextAttemptAt, ct);
                }

                await db.NotificationEvents
                    .Where(e => e.Id == eventId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(e => e.FanoutStatus, "Completed")
                        .SetProperty(e => e.FanoutCompletedAt, now)
                        .SetProperty(e => e.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(e => e.LastErrorCode, (string?)null)
                        .SetProperty(e => e.LastErrorMessage, (string?)null), ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await MarkFanoutFailureAsync(eventId, error, ct);
            }
        }
    }

    public async Task DeliverOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var owner = NewOwnerToken();
        var claimed = await ClaimDeliveriesAsync(now, owner, ct);
        await DeliverClaimedAsync(claimed, ct);
    }

    public async Task DeliverClaimedAsync(
        IReadOnlyList<DeliveryClaim> claimed,
        CancellationToken ct)
    {
        foreach (var claim in claimed)
        {
            ct.ThrowIfCancellationRequested();
            await DeliverOneAsync(claim, ct);
        }
    }

    private async Task DeliverOneAsync(DeliveryClaim claim, CancellationToken ct)
    {
        var deliveryId = claim.Id;
        if (!db.Database.IsNpgsql())
        {
            var delivery = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Include(d => d.Event)
                .SingleOrDefaultAsync(d => d.Id == deliveryId, ct);
            if (delivery is null) return;
            if (!OwnsClaim(delivery, claim)) return;
            var subscription = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(s => s.Id == delivery.SubscriptionId, ct);
            await DeliverLoadedAsync(delivery, subscription, ct);
            return;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var target = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(d => d.Id == deliveryId)
                .Select(d => new { d.EventId, d.SubscriptionId, d.UserId })
                .SingleOrDefaultAsync(ct);
            if (target is null)
            {
                await transaction.CommitAsync(ct);
                return;
            }

            // Lock the event before the subscription and delivery. Mark-all-read
            // updates event rows before suppressing deliveries, so it either wins
            // before this send or waits until the bounded provider call commits.
            var notification = await db.NotificationEvents
                .FromSqlInterpolated($"""
                    SELECT * FROM notification_events
                    WHERE id = {target.EventId}
                    FOR UPDATE
                    """)
                .IgnoreQueryFilters()
                .SingleOrDefaultAsync(ct);
            if (notification is null || notification.UserId != target.UserId)
            {
                await transaction.CommitAsync(ct);
                return;
            }

            // Revocation uses subscription -> delivery ordering.
            var subscription = await db.NotificationSubscriptions
                .FromSqlInterpolated($"""
                    SELECT * FROM notification_subscriptions
                    WHERE id = {target.SubscriptionId}
                    FOR UPDATE
                    """)
                .IgnoreQueryFilters()
                .SingleOrDefaultAsync(ct);
            var delivery = await db.NotificationDeliveries
                .FromSqlInterpolated($"""
                    SELECT * FROM notification_deliveries
                    WHERE id = {deliveryId}
                    FOR UPDATE
                    """)
                .IgnoreQueryFilters()
                .SingleOrDefaultAsync(ct);
            if (delivery is null)
            {
                await transaction.CommitAsync(ct);
                return;
            }
            delivery.Event = notification;
            // A worker that lost its lease (for example because the batch ran longer than the
            // lease) must not send after another worker has re-claimed the row.
            if (!OwnsClaim(delivery, claim))
            {
                await transaction.CommitAsync(ct);
                return;
            }
            await DeliverLoadedAsync(delivery, subscription, ct);
            await transaction.CommitAsync(ct);
        });
    }

    private bool OwnsClaim(NotificationDeliveryEntity delivery, DeliveryClaim claim) =>
        delivery.Status == NotificationDeliveryStatuses.Processing &&
        string.Equals(delivery.LockedBy, claim.Owner, StringComparison.Ordinal) &&
        delivery.LockedUntil > clock.GetUtcNow();

    private async Task DeliverLoadedAsync(
        NotificationDeliveryEntity delivery,
        NotificationSubscriptionEntity? subscription,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        try
        {
            if (delivery.Status != NotificationDeliveryStatuses.Processing)
                return;
            if ((delivery.Event.ExpiresAt is { } expiry && expiry <= now) ||
                delivery.Event.CreatedAt < now.AddDays(-90))
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.Suppressed,
                    "event_expired",
                    "通知超过 90 天留存期限，未发送",
                    now,
                    ct);
                return;
            }

            if (subscription is null ||
                subscription.Status != "Active" ||
                subscription.UserId != delivery.UserId)
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.Suppressed,
                    "subscription_revoked",
                    "推送订阅已撤销或转移，未发送",
                    now,
                    ct);
                return;
            }

            if (delivery.Event.ReadAt is not null || delivery.Event.InvalidatedAt is not null)
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.Suppressed,
                    delivery.Event.InvalidatedAt is not null ? "event_invalidated" : "account_read",
                    delivery.Event.InvalidatedAt is not null
                        ? "通知已失效，未发送"
                        : "账号已读，未发送",
                    now,
                    ct);
                return;
            }
            if (delivery.Event.ResolvedAt is not null)
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.Suppressed,
                    "event_resolved",
                    "问题已解决，未发送通知",
                    now,
                    ct);
                return;
            }

            var devicePreferences = await NotificationDevicePreferences.LoadAsync(
                db, delivery.UserId, delivery.DeviceId, ct);
            if (!devicePreferences.AllowsSystemPush(delivery.Event.EventType))
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.Suppressed,
                    "device_notifications_disabled",
                    "当前设备通知权限或分类开关已关闭，事件仍保留在账号收件箱",
                    now,
                    ct);
                return;
            }
            if (devicePreferences.IsInDnd(now))
            {
                delivery.Status = NotificationDeliveryStatuses.Retrying;
                delivery.NextAttemptAt = devicePreferences.NextAllowedAt(now);
                delivery.LockedUntil = null;
                delivery.LockedBy = null;
                delivery.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                return;
            }

            var transport = TransportFor(subscription.Channel);
            if (transport is null || !transport.IsConfigured)
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.Skipped,
                    "provider_not_configured",
                    "服务端未配置该推送通道，站内通知已保留",
                    now,
                    ct);
                return;
            }

            if (delivery.AttemptCount > Math.Max(1, Options.MaxAttempts))
            {
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.DeadLetter,
                    "retry_exhausted",
                    "多次重试仍未送达，已进入死信",
                    now,
                    ct,
                    deadLetter: true);
                return;
            }

            PushSubscriptionSecret secret;
            try
            {
                secret = new PushSubscriptionSecret(
                    protector.Unprotect(subscription.EndpointCiphertext),
                    subscription.Channel == NotificationChannels.WebPush
                        ? WebPushCrypto.Base64UrlDecode(protector.Unprotect(subscription.P256DhCiphertext))
                        : [],
                    subscription.Channel == NotificationChannels.WebPush
                        ? WebPushCrypto.Base64UrlDecode(protector.Unprotect(subscription.AuthCiphertext))
                        : []);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                subscription.Status = "Invalid";
                subscription.RevokedAt = now;
                subscription.UpdatedAt = now;
                subscription.LastErrorCode = "subscription_unreadable";
                subscription.LastErrorMessage = "推送订阅凭据无法解密，请重新启用该设备通知";
                await db.SaveChangesAsync(ct);
                await SetDeliveryStateAsync(
                    delivery,
                    NotificationDeliveryStatuses.DeadLetter,
                    "subscription_unreadable",
                    "推送订阅凭据无法解密，请重新启用该设备通知",
                    now,
                    ct,
                    deadLetter: true);
                return;
            }

            PushSendResult result;
            var sendTimeout = TimeSpan.FromSeconds(Math.Max(1, Options.ProviderTimeoutSeconds));
            using var sendBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<PushSendResult>? sendTask = null;
            try
            {
                // Bounded provider call while the delivery transaction holds
                // event → subscription → delivery locks. CancelAfter lets a cooperative provider
                // stop; WaitAsync also bounds a provider that ignores its token, so a hung
                // transport cannot hold revocation locks indefinitely.
                sendBudget.CancelAfter(sendTimeout);
                var pushContent = NotificationPushContent.For(delivery.Event);
                sendTask = transport.SendAsync(
                    secret,
                    new PushNotificationMessage(
                        pushContent.Title,
                        pushContent.Body,
                        delivery.Event.DetailUrl,
                        delivery.Event.Id,
                        delivery.Event.EventType,
                        delivery.DeviceId,
                        delivery.Event.SourceNoteId,
                        delivery.Event.SourceRunId,
                        delivery.Event.EventType == NotificationEventTypes.NoteDerivedCompleted &&
                        delivery.DeliveredAt is not null),
                    sendBudget.Token);
                result = await sendTask.WaitAsync(sendTimeout, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is OperationCanceledException or TimeoutException)
            {
                // Our own send budget expired, not a shutdown: retry instead of
                // dead-lettering a healthy delivery or failing the whole batch.
                logger.LogWarning(
                    "Push delivery {DeliveryId} exceeded the provider time budget",
                    delivery.Id);
                sendBudget.Cancel();
                if (sendTask is not null)
                    _ = sendTask.ContinueWith(
                        static task => _ = task.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                result = PushSendResult.Retryable("push_transport_timeout");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(
                    "Push delivery {DeliveryId} raised {ErrorType}",
                    delivery.Id, error.GetType().Name);
                result = PushSendResult.Retryable("push_transport_error");
            }

            switch (result.Outcome)
            {
                case PushSendOutcome.Delivered:
                    delivery.Status = NotificationDeliveryStatuses.Delivered;
                    delivery.DeliveredAt = now;
                    delivery.ProviderMessageId = result.ProviderMessageId;
                    delivery.LastErrorCode = null;
                    delivery.LastErrorMessage = null;
                    delivery.LockedUntil = null;
                    delivery.LockedBy = null;
                    delivery.UpdatedAt = now;
                    await db.SaveChangesAsync(ct);
                    await UpsertDeviceStateAsync(
                        delivery.EventId,
                        delivery.UserId,
                        delivery.DeviceId,
                        deliveredAt: now,
                        ct);
                    break;
                case PushSendOutcome.SubscriptionGone:
                {
                    var goneCode = SafeErrorCode(result.ErrorCode);
                    await MarkSubscriptionGoneAsync(subscription, goneCode, now, ct);
                    await SetDeliveryStateAsync(
                        delivery,
                        NotificationDeliveryStatuses.Suppressed,
                        goneCode,
                        SafeMessage(PushSendOutcome.SubscriptionGone),
                        now,
                        ct);
                    break;
                }
                case PushSendOutcome.PermanentFailure:
                    await SetDeliveryStateAsync(
                        delivery,
                        NotificationDeliveryStatuses.DeadLetter,
                        SafeErrorCode(result.ErrorCode),
                        SafeMessage(PushSendOutcome.PermanentFailure),
                        now,
                        ct,
                        deadLetter: true);
                    break;
                default:
                    if (delivery.AttemptCount >= Math.Max(1, Options.MaxAttempts))
                    {
                        await SetDeliveryStateAsync(
                            delivery,
                            NotificationDeliveryStatuses.DeadLetter,
                            "retry_exhausted",
                            "多次重试仍未送达，已进入死信",
                            now,
                            ct,
                            deadLetter: true);
                    }
                    else
                    {
                        delivery.Status = NotificationDeliveryStatuses.Retrying;
                        delivery.NextAttemptAt = now.Add(Backoff(delivery.AttemptCount, delivery.Id));
                        delivery.LockedUntil = null;
                        delivery.LockedBy = null;
                        delivery.LastErrorCode = SafeErrorCode(result.ErrorCode);
                        delivery.LastErrorMessage = SafeMessage(PushSendOutcome.RetryableFailure);
                        delivery.UpdatedAt = now;
                        await db.SaveChangesAsync(ct);
                    }
                    break;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(
                "Push delivery {DeliveryId} failed internally ({ErrorType})",
                delivery.Id, error.GetType().Name);
            await SetDeliveryStateAsync(
                delivery,
                NotificationDeliveryStatuses.DeadLetter,
                "internal_error",
                "投递处理失败，请联系管理员",
                now,
                ct,
                deadLetter: true);
        }
    }

    private async Task SetDeliveryStateAsync(
        NotificationDeliveryEntity delivery,
        string status,
        string errorCode,
        string safeMessage,
        DateTimeOffset now,
        CancellationToken ct,
        bool deadLetter = false)
    {
        delivery.Status = status;
        delivery.LastErrorCode = errorCode;
        delivery.LastErrorMessage = safeMessage;
        delivery.LockedUntil = null;
        delivery.LockedBy = null;
        delivery.UpdatedAt = now;
        if (deadLetter) delivery.DeadLetteredAt = now;
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkSubscriptionGoneAsync(
        NotificationSubscriptionEntity subscription,
        string errorCode,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await db.NotificationSubscriptions
            .Where(s => s.Id == subscription.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, "Revoked")
                .SetProperty(s => s.RevokedAt, now)
                .SetProperty(s => s.UpdatedAt, now)
                .SetProperty(s => s.LastErrorCode, errorCode)
                .SetProperty(s => s.LastErrorMessage, "推送服务报告订阅已失效")
                .SetProperty(s => s.Version, Guid.NewGuid()), ct);
        await db.NotificationDeliveries
            .Where(d => d.SubscriptionId == subscription.Id &&
                        d.Id != Guid.Empty &&
                        (d.Status == NotificationDeliveryStatuses.Pending ||
                         d.Status == NotificationDeliveryStatuses.Retrying ||
                         d.Status == NotificationDeliveryStatuses.Processing))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(d => d.Status, NotificationDeliveryStatuses.Suppressed)
                .SetProperty(d => d.LastErrorCode, errorCode)
                .SetProperty(d => d.LastErrorMessage, "推送订阅已失效")
                .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(d => d.LockedBy, (string?)null)
                .SetProperty(d => d.UpdatedAt, now), ct);
    }

    private async Task UpsertDeviceStateAsync(
        Guid eventId,
        Guid userId,
        string deviceId,
        DateTimeOffset? deliveredAt,
        CancellationToken ct)
    {
        var state = await db.NotificationEventDeviceStates
            .SingleOrDefaultAsync(x => x.EventId == eventId && x.DeviceId == deviceId, ct);
        var now = clock.GetUtcNow();
        if (state is null)
        {
            state = new NotificationEventDeviceStateEntity
            {
                EventId = eventId,
                UserId = userId,
                DeviceId = deviceId,
                CreatedAt = now
            };
            db.NotificationEventDeviceStates.Add(state);
        }
        if (deliveredAt is not null) state.DeliveredAt = deliveredAt;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    private async Task InsertDeliveryAsync(
        NotificationEventEntity notification,
        NotificationSubscriptionEntity subscription,
        DateTimeOffset nextAttemptAt,
        CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH unread_event AS MATERIALIZED (
                SELECT e.id, e.user_id
                FROM notification_events e
                WHERE e.id = {notification.Id}
                  AND e.user_id = {notification.UserId}
                  AND e.read_at IS NULL
                  AND e.invalidated_at IS NULL
                  AND e.resolved_at IS NULL
                FOR UPDATE
            ), active_subscription AS MATERIALIZED (
                SELECT e.id AS event_id, s.id AS subscription_id, s.device_id
                FROM unread_event e
                JOIN notification_subscriptions s ON s.user_id = e.user_id
                WHERE s.id = {subscription.Id}
                  AND s.status = 'Active'
                FOR SHARE OF s
            )
            INSERT INTO notification_deliveries
                (id, event_id, subscription_id, user_id, channel, device_id, status,
                 attempt_count, next_attempt_at, created_at, updated_at)
            SELECT
                {id}, a.event_id, a.subscription_id, {notification.UserId},
                {subscription.Channel}, a.device_id,
                {NotificationDeliveryStatuses.Pending}, 0, {nextAttemptAt}, {nextAttemptAt}, {nextAttemptAt}
            FROM active_subscription a
            ON CONFLICT (event_id, subscription_id) DO NOTHING
            """, ct);
    }

    private async Task<List<Guid>> ClaimEventsAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return await ClaimEventsNonRelationalAsync(now, ct);

        var ids = new List<Guid>();
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            UPDATE notification_events
            SET fanout_status = 'Processing',
                locked_until = @locked_until,
                fanout_attempts = fanout_attempts + 1
            WHERE id IN (
                SELECT id FROM notification_events
                WHERE (fanout_status IN ('Pending', 'Retrying')
                       OR (fanout_status = 'Processing' AND locked_until < @now))
                  AND resolved_at IS NULL
                  AND next_fanout_at <= @now
                ORDER BY next_fanout_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("locked_until", now.AddSeconds(Math.Max(10, Options.LockSeconds)));
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("limit", Math.Max(1, Options.FanoutBatchSize));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
        if (ids.Count > 0) db.ChangeTracker.Clear();
        return ids;
    }

    private async Task<List<Guid>> ClaimEventsNonRelationalAsync(
        DateTimeOffset now,
        CancellationToken ct)
    {
        // SQLite (used by the relational-provider tests) cannot translate
        // DateTimeOffset comparisons; keep the time window and ordering in memory.
        var candidates = await db.NotificationEvents
            .IgnoreQueryFilters()
            .Where(e => e.ResolvedAt == null &&
                        (e.FanoutStatus == "Pending" || e.FanoutStatus == "Retrying"))
            .ToListAsync(ct);
        var items = candidates
            .Where(e => e.NextFanoutAt <= now)
            .OrderBy(e => e.NextFanoutAt)
            .Take(Math.Max(1, Options.FanoutBatchSize))
            .ToList();
        foreach (var item in items)
        {
            item.FanoutStatus = "Processing";
            item.LockedUntil = now.AddSeconds(Math.Max(10, Options.LockSeconds));
            item.FanoutAttempts++;
        }
        await db.SaveChangesAsync(ct);
        return items.Select(e => e.Id).ToList();
    }

    public async Task<IReadOnlyList<DeliveryClaim>> ClaimDeliveriesAsync(
        DateTimeOffset now,
        string owner,
        CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return await ClaimDeliveriesNonRelationalAsync(now, owner, ct);

        var ids = new List<DeliveryClaim>();
        var lockedUntil = now.Add(Options.DeliveryClaimLease);
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            UPDATE notification_deliveries
            SET status = 'Processing',
                locked_until = @locked_until,
                locked_by = @locked_by,
                attempt_count = attempt_count + 1,
                updated_at = @now
            WHERE id IN (
                SELECT id FROM notification_deliveries
                WHERE (status IN ('Pending', 'Retrying')
                       OR (status = 'Processing' AND locked_until < @now))
                  AND next_attempt_at <= @now
                ORDER BY next_attempt_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("locked_until", lockedUntil);
        command.Parameters.AddWithValue("locked_by", owner);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("limit", Math.Max(1, Options.DeliveryBatchSize));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(new DeliveryClaim(reader.GetGuid(0), owner));
        if (ids.Count > 0) db.ChangeTracker.Clear();
        return ids;
    }

    private async Task<List<DeliveryClaim>> ClaimDeliveriesNonRelationalAsync(
        DateTimeOffset now,
        string owner,
        CancellationToken ct)
    {
        // See ClaimEventsNonRelationalAsync: SQLite cannot translate DateTimeOffset
        // comparisons, so only the status predicate runs in SQL and the due-time
        // window is applied after materialization.
        var candidates = await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Where(d => d.Status == NotificationDeliveryStatuses.Pending ||
                        d.Status == NotificationDeliveryStatuses.Retrying)
            .ToListAsync(ct);
        var items = candidates
            .Where(d => d.NextAttemptAt <= now)
            .OrderBy(d => d.NextAttemptAt)
            .Take(Math.Max(1, Options.DeliveryBatchSize))
            .ToList();
        foreach (var item in items)
        {
            item.Status = NotificationDeliveryStatuses.Processing;
            item.LockedUntil = now.Add(Options.DeliveryClaimLease);
            item.LockedBy = owner;
            item.AttemptCount++;
            item.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return items.Select(d => new DeliveryClaim(d.Id, owner)).ToList();
    }

    private static string NewOwnerToken() => Guid.NewGuid().ToString("N")[..16];

    private async Task MarkFanoutFailureAsync(
        Guid eventId,
        Exception error,
        CancellationToken ct)
    {
        logger.LogWarning(
            "Notification fanout {EventId} failed ({ErrorType})",
            eventId, error.GetType().Name);
        var now = clock.GetUtcNow();
        var entity = await db.NotificationEvents
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(e => e.Id == eventId, ct);
        if (entity is null) return;
        var exhausted = entity.FanoutAttempts >= Math.Max(1, Options.MaxAttempts);
        entity.FanoutStatus = exhausted ? "DeadLetter" : "Retrying";
        entity.NextFanoutAt = now.Add(Backoff(entity.FanoutAttempts, entity.Id));
        entity.LockedUntil = null;
        entity.LastErrorCode = "fanout_failed";
        entity.LastErrorMessage = exhausted
            ? "通知分发多次失败，已停止"
            : "通知分发失败，稍后自动重试";
        await db.SaveChangesAsync(ct);
    }

    private TimeSpan Backoff(int attempt, Guid id)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 10);
        var baseSeconds = Math.Max(0, Options.BaseDelaySeconds);
        var seconds = Math.Min(
            Math.Max(0, Options.MaxDelaySeconds),
            baseSeconds * Math.Pow(2, exponent));
        var jitter = (id.GetHashCode() & 0x7fffffff) % Math.Max(1, (int)Math.Ceiling(seconds * 0.25));
        return TimeSpan.FromSeconds(seconds + jitter);
    }

    private static string SafeMessage(PushSendOutcome outcome) =>
        outcome switch
        {
            PushSendOutcome.SubscriptionGone => "推送订阅已失效，请在通知设置中重新启用该设备通知",
            PushSendOutcome.PermanentFailure => "推送服务拒绝了该条通知",
            _ => "推送服务暂时不可用，稍后自动重试"
        };

    private static string SafeErrorCode(string? code)
    {
        var value = code?.Trim() ?? string.Empty;
        if (value.Length is < 1 or > 80 ||
            value.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')))
            return "push_error";
        return value;
    }
}
