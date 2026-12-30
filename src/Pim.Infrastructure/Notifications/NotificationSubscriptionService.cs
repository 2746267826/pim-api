using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;

namespace Pim.Infrastructure.Notifications;

public sealed class NotificationSubscriptionService(
    PimDbContext db,
    ICurrentUserService currentUser,
    ISecretProtector protector,
    IEnumerable<INotificationPushTransport> transports,
    IOptions<WebPushOptions> options,
    TimeProvider clock,
    ILogger<NotificationSubscriptionService> logger)
{
    private const int MaxUpsertAttempts = 2;
    private const string EndpointOwnershipConflictMessage =
        "该推送地址已归属其他账号，本版本仅允许原账号继续使用，不支持跨账号换绑";

    private Guid UserId => currentUser.UserId ?? throw new DomainException(40101, "请先登录");
    private IReadOnlyList<INotificationPushTransport> Providers => transports.ToArray();

    public NotificationCapabilitiesDto GetCapabilities()
    {
        var webPush = Providers.FirstOrDefault(p => p.Channel == NotificationChannels.WebPush);
        var fcm = Providers.FirstOrDefault(p => p.Channel == NotificationChannels.Fcm);
        var wns = Providers.FirstOrDefault(p => p.Channel == NotificationChannels.Wns);
        return
        new(
            webPush?.IsConfigured == true,
            webPush?.PublicKey,
            fcm?.IsConfigured == true,
            wns?.IsConfigured == true,
            true,
            NotificationEventTypes.All);
    }

    public async Task<IReadOnlyList<NotificationSubscriptionDto>> ListAsync(CancellationToken ct)
    {
        var userId = UserId;
        var subscriptions = await db.NotificationSubscriptions
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.Status == "Active")
            .ThenByDescending(s => s.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        return subscriptions.Select(Map).ToList();
    }

    public async Task<NotificationSubscriptionDto> UpsertAsync(
        CreateNotificationSubscriptionRequest request,
        CancellationToken ct)
    {
        var userId = UserId;
        var deviceId = NotificationDeviceId.NormalizeRequired(request.DeviceId);
        var channel = request.Channel?.Trim() ?? string.Empty;
        var provider = Providers.FirstOrDefault(p =>
            string.Equals(p.Channel, channel, StringComparison.Ordinal));
        if (provider is null)
            throw new DomainException(40001, "不支持的推送通道");
        var (endpoint, endpointHost, p256Dh, auth) = NormalizeSubscription(request, channel);

        var now = clock.GetUtcNow();
        var endpointHash = HashEndpoint(endpoint);
        for (var attempt = 1; attempt <= MaxUpsertAttempts; attempt++)
        {
            try
            {
                var subscription = await UserSessionLock.RunAsync(
                    db,
                    userId,
                    () => UpsertOnceAsync(
                        userId, deviceId, channel, endpoint, endpointHost, endpointHash, p256Dh, auth, now, ct),
                    ct);
                logger.LogInformation(
                    "Notification subscription {SubscriptionId} upserted",
                    subscription.Id);
                return Map(subscription);
            }
            catch (Exception error) when (IsUniqueViolation(error))
            {
                db.ChangeTracker.Clear();
                if (attempt < MaxUpsertAttempts)
                {
                    // 同一浏览器端点可能被两个并发请求同时插入；唯一键落败方清空跟踪后重试。
                    // 日志只记录账号，不记录 endpoint/hash 等唯一键细节。
                    logger.LogWarning(
                        "Notification subscription upsert hit a unique conflict; retrying for user {UserId}",
                        userId);
                    continue;
                }

                return await ResolveFinalUniqueConflictAsync(userId, channel, endpointHash, ct);
            }
        }

        throw new InvalidOperationException("通知订阅 upsert 重试流程未返回结果");
    }

    private async Task<NotificationSubscriptionDto> ResolveFinalUniqueConflictAsync(
        Guid userId,
        string channel,
        string endpointHash,
        CancellationToken ct)
    {
        var existing = await ResolveExistingAfterUniqueConflictAsync(userId, channel, endpointHash, ct);
        // 同账号并发 upsert 的落败方：另一请求已写入同一 endpoint，按幂等返回现有订阅。
        logger.LogInformation(
            "Notification subscription upsert converged to existing subscription {SubscriptionId}",
            existing.Id);
        return Map(existing);
    }

    private async Task<NotificationSubscriptionEntity> UpsertOnceAsync(
        Guid userId,
        string deviceId,
        string channel,
        string endpoint,
        string endpointHost,
        string endpointHash,
        byte[] p256Dh,
        byte[] auth,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = await db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(
                s => s.Channel == channel && s.EndpointHash == endpointHash,
                ct);

        NotificationSubscriptionEntity subscription;
        if (existing is null)
        {
            subscription = new NotificationSubscriptionEntity
            {
                UserId = userId,
                CreatedAt = now
            };
            if (db.Database.IsNpgsql())
            {
                var inserted = await TryInsertSubscriptionAsync(
                    subscription, userId, deviceId, channel, endpoint, endpointHost, endpointHash, p256Dh, auth, now, ct);
                if (inserted)
                {
                    subscription = await db.NotificationSubscriptions
                        .IgnoreQueryFilters()
                        .SingleOrDefaultAsync(s => s.Id == subscription.Id, ct)
                        ?? throw new DomainException(40906, EndpointOwnershipConflictMessage);
                }
                else
                {
                    subscription = await ResolveExistingAfterUniqueConflictAsync(
                        userId, channel, endpointHash, ct);
                }
            }
            else
            {
                db.NotificationSubscriptions.Add(subscription);
            }
        }
        else
        {
            subscription = existing;
            if (subscription.UserId != userId)
            {
                logger.LogWarning(
                    "Notification subscription endpoint ownership conflict for user {UserId}",
                    userId);
                throw new DomainException(
                    40906,
                    EndpointOwnershipConflictMessage);
            }
        }

        var duplicateIds = await db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.UserId == userId &&
                        s.Channel == channel &&
                        s.DeviceId == deviceId &&
                        s.Id != subscription.Id &&
                        s.Status == "Active")
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .ToListAsync(ct);

        if (db.Database.IsNpgsql())
        {
            // Lock ordering is subscription -> delivery everywhere (worker and revocation
            // follow the same order). Lock every affected subscription in id order before
            // touching any delivery row, otherwise a rebind can deadlock with an in-flight
            // worker that already owns a subscription row lock.
            var lockOrder = duplicateIds
                .Append(subscription.Id)
                .Distinct()
                .OrderBy(id => id)
                .ToList();
            db.ChangeTracker.Clear();
            var locked = new Dictionary<Guid, NotificationSubscriptionEntity>();
            foreach (var id in lockOrder)
            {
                var row = await LockSubscriptionAsync(id, userId, ct);
                if (row is not null) locked[id] = row;
            }
            subscription = locked.TryGetValue(subscription.Id, out var lockedTarget)
                ? lockedTarget
                : throw new DomainException(40906, EndpointOwnershipConflictMessage);
            foreach (var id in duplicateIds)
            {
                if (!locked.TryGetValue(id, out var duplicate)) continue;
                duplicate.Status = "Revoked";
                duplicate.RevokedAt = now;
                duplicate.UpdatedAt = now;
                duplicate.Version = Guid.NewGuid();
                await SuppressPendingDeliveriesAsync(duplicate.Id, "subscription_replaced", ct);
            }
        }
        else
        {
            var otherDeviceSubscriptions = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .Where(s => duplicateIds.Contains(s.Id))
                .ToListAsync(ct);
            foreach (var duplicate in otherDeviceSubscriptions)
            {
                duplicate.Status = "Revoked";
                duplicate.RevokedAt = now;
                duplicate.UpdatedAt = now;
                duplicate.Version = Guid.NewGuid();
                await SuppressPendingDeliveriesAsync(duplicate.Id, "subscription_replaced", ct);
            }
        }

        subscription.DeviceId = deviceId;
        subscription.Channel = channel;
        subscription.EndpointCiphertext = protector.Protect(endpoint);
        subscription.EndpointHash = endpointHash;
        subscription.EndpointHost = endpointHost;
        subscription.P256DhCiphertext = protector.Protect(WebPushCrypto.Base64UrlEncode(p256Dh));
        subscription.AuthCiphertext = protector.Protect(WebPushCrypto.Base64UrlEncode(auth));
        subscription.Status = "Active";
        subscription.RevokedAt = null;
        subscription.LastSeenAt = now;
        subscription.UpdatedAt = now;
        subscription.Version = Guid.NewGuid();
        subscription.LastErrorCode = null;
        subscription.LastErrorMessage = null;

        var devicePreference = await db.NotificationDevicePreferences
            .SingleOrDefaultAsync(x => x.UserId == userId && x.DeviceId == deviceId, ct);
        if (devicePreference is null)
        {
            devicePreference = new NotificationDevicePreferenceEntity
            {
                UserId = userId,
                DeviceId = deviceId,
                Platform = channel switch
                {
                    NotificationChannels.Fcm => "android",
                    NotificationChannels.Wns => "windows",
                    _ => "web"
                },
                CreatedAt = now
            };
            db.NotificationDevicePreferences.Add(devicePreference);
        }
        devicePreference.Platform = channel switch
        {
            NotificationChannels.Fcm => "android",
            NotificationChannels.Wns => "windows",
            _ => "web"
        };
        devicePreference.PushSubscriptionStatus = "Active";
        devicePreference.LastOnlineAt = now;
        devicePreference.LastErrorCode = null;
        devicePreference.LastErrorMessage = null;
        devicePreference.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        return subscription;
    }

    private async Task<NotificationSubscriptionEntity> ResolveExistingAfterUniqueConflictAsync(
        Guid userId,
        string channel,
        string endpointHash,
        CancellationToken ct)
    {
        var existing = await db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(
                s => s.Channel == channel && s.EndpointHash == endpointHash,
                ct);
        if (existing is not null && existing.UserId == userId)
            return existing;

        // 跨账号冲突，或最终仍无法确认归属：都收敛为安全的 40906，不让 23505 冒泡成 500。
        logger.LogWarning(
            "Notification subscription endpoint ownership conflict for user {UserId}",
            userId);
        throw new DomainException(40906, EndpointOwnershipConflictMessage);
    }

    private async Task<bool> TryInsertSubscriptionAsync(
        NotificationSubscriptionEntity subscription,
        Guid userId,
        string deviceId,
        string channel,
        string endpoint,
        string endpointHost,
        string endpointHash,
        byte[] p256Dh,
        byte[] auth,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var endpointCiphertext = protector.Protect(endpoint);
        var p256DhCiphertext = protector.Protect(WebPushCrypto.Base64UrlEncode(p256Dh));
        var authCiphertext = protector.Protect(WebPushCrypto.Base64UrlEncode(auth));
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct);

        // 原生 INSERT 不经过 EF SaveChanges，避免并发首插落败时 EF 以 Error 级别
        // 记录含 endpoint_hash 的唯一键异常；ON CONFLICT 让正常并发首插无需抛错。
        await using var command = new NpgsqlCommand("""
            INSERT INTO notification_subscriptions
                (id, user_id, device_id, channel, endpoint_ciphertext, endpoint_hash,
                 endpoint_host, p256dh_ciphertext, auth_ciphertext, status, version,
                 created_at, updated_at, last_seen_at, revoked_at, last_error_code, last_error_message)
            VALUES
                (@id, @user_id, @device_id, @channel, @endpoint_ciphertext, @endpoint_hash,
                 @endpoint_host, @p256dh_ciphertext, @auth_ciphertext, @status, @version,
                 @created_at, @updated_at, @last_seen_at, NULL, NULL, NULL)
            ON CONFLICT (channel, endpoint_hash) DO NOTHING
            """, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("id", subscription.Id);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("device_id", deviceId);
        command.Parameters.AddWithValue("channel", channel);
        command.Parameters.AddWithValue("endpoint_ciphertext", endpointCiphertext);
        command.Parameters.AddWithValue("endpoint_hash", endpointHash);
        command.Parameters.AddWithValue("endpoint_host", endpointHost);
        command.Parameters.AddWithValue("p256dh_ciphertext", p256DhCiphertext);
        command.Parameters.AddWithValue("auth_ciphertext", authCiphertext);
        command.Parameters.AddWithValue("status", "Active");
        command.Parameters.AddWithValue("version", subscription.Version);
        command.Parameters.AddWithValue("created_at", now);
        command.Parameters.AddWithValue("updated_at", now);
        command.Parameters.AddWithValue("last_seen_at", now);
        if (db.Database.CurrentTransaction is { } transaction)
            command.Transaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<NotificationSubscriptionDto?> RevokeAsync(Guid id, CancellationToken ct)
    {
        var userId = UserId;
        if (!db.Database.IsNpgsql())
        {
            var subscription = await db.NotificationSubscriptions
                .SingleOrDefaultAsync(s => s.Id == id && s.UserId == userId, ct);
            if (subscription is null) return null;
            await RevokeTrackedAsync([subscription], "subscription_revoked", ct);
            await db.SaveChangesAsync(ct);
            return Map(subscription);
        }

        return await UserSessionLock.RunAsync(db, userId, async () =>
        {
            var subscription = await LockSubscriptionAsync(id, userId, ct);
            if (subscription is null) return null;
            await RevokeTrackedAsync([subscription], "subscription_revoked", ct);
            await db.SaveChangesAsync(ct);
            return Map(subscription);
        }, ct);
    }

    public async Task<NotificationSubscriptionRevokeResponse> RevokeCurrentAsync(
        RevokeCurrentNotificationSubscriptionRequest request,
        CancellationToken ct)
    {
        var userId = UserId;
        var deviceId = NotificationDeviceId.NormalizeOptional(request.DeviceId);
        string? endpointHash = null;
        if (TryNormalizeEndpointForRevocation(request.Endpoint, out var endpoint))
            endpointHash = HashEndpoint(endpoint.AbsoluteUri);
        else if (!string.IsNullOrWhiteSpace(request.Endpoint) && deviceId.Length == 0)
            throw new DomainException(40001, "推送地址无效");
        if (deviceId.Length == 0 && endpointHash is null)
            throw new DomainException(40001, "至少提供设备标识或推送地址");

        if (!db.Database.IsNpgsql())
        {
            var candidates = await FindCurrentSubscriptionsAsync(
                userId, deviceId, endpointHash, ct);
            if (candidates.Count == 0)
                return new NotificationSubscriptionRevokeResponse(0);
            await RevokeTrackedAsync(candidates, "logout_revoked", ct);
            await db.SaveChangesAsync(ct);
            return new NotificationSubscriptionRevokeResponse(candidates.Count);
        }

        return await UserSessionLock.RunAsync(db, userId, async () =>
        {
            var candidates = await FindCurrentSubscriptionsAsync(
                userId, deviceId, endpointHash, ct);
            db.ChangeTracker.Clear();
            var locked = new List<NotificationSubscriptionEntity>(candidates.Count);
            foreach (var candidate in candidates.OrderBy(s => s.Id))
            {
                var subscription = await LockSubscriptionAsync(candidate.Id, userId, ct);
                if (subscription is { Status: "Active" })
                    locked.Add(subscription);
            }

            if (locked.Count == 0)
                return new NotificationSubscriptionRevokeResponse(0);

            await RevokeTrackedAsync(locked, "logout_revoked", ct);
            await db.SaveChangesAsync(ct);
            return new NotificationSubscriptionRevokeResponse(locked.Count);
        }, ct);
    }

    private async Task<List<NotificationSubscriptionEntity>> FindCurrentSubscriptionsAsync(
        Guid userId,
        string deviceId,
        string? endpointHash,
        CancellationToken ct)
    {
        var query = db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.Status == "Active");
        if (endpointHash is not null && deviceId.Length > 0)
        {
            query = query.Where(s =>
                s.EndpointHash == endpointHash || s.DeviceId == deviceId);
        }
        else if (endpointHash is not null)
        {
            query = query.Where(s => s.Channel == NotificationChannels.WebPush &&
                                     s.EndpointHash == endpointHash);
        }
        else
        {
            query = query.Where(s => s.DeviceId == deviceId);
        }

        return await query.OrderBy(s => s.Id).ToListAsync(ct);
    }

    private async Task<NotificationSubscriptionEntity?> LockSubscriptionAsync(
        Guid id,
        Guid userId,
        CancellationToken ct) =>
        await db.NotificationSubscriptions
            .FromSqlInterpolated($"""
                SELECT * FROM notification_subscriptions
                WHERE id = {id} AND user_id = {userId}
                FOR UPDATE
                """)
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(ct);

    private async Task RevokeTrackedAsync(
        IReadOnlyCollection<NotificationSubscriptionEntity> subscriptions,
        string errorCode,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var subscription in subscriptions)
        {
            if (subscription.Status == "Revoked") continue;
            subscription.Status = "Revoked";
            subscription.RevokedAt = now;
            subscription.UpdatedAt = now;
            subscription.Version = Guid.NewGuid();
        }

        foreach (var subscription in subscriptions)
            await SuppressPendingDeliveriesAsync(subscription.Id, errorCode, ct);
    }

    private static bool TryNormalizeEndpointForRevocation(
        string? value,
        out Uri endpoint)
    {
        endpoint = null!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Fragment) ||
            parsed.Port != 443)
            return false;
        endpoint = parsed;
        return true;
    }

    private async Task SuppressPendingDeliveriesAsync(
        Guid subscriptionId,
        string errorCode,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (db.Database.IsRelational())
        {
            await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Where(d => d.SubscriptionId == subscriptionId &&
                            (d.Status == NotificationDeliveryStatuses.Pending ||
                             d.Status == NotificationDeliveryStatuses.Retrying ||
                             d.Status == NotificationDeliveryStatuses.Processing))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.Status, NotificationDeliveryStatuses.Suppressed)
                    .SetProperty(d => d.LastErrorCode, errorCode)
                    .SetProperty(d => d.LastErrorMessage, "推送订阅已撤销或转移，未发送")
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(d => d.LockedBy, (string?)null)
                    .SetProperty(d => d.UpdatedAt, now), ct);
            return;
        }

        var deliveries = await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Where(d => d.SubscriptionId == subscriptionId &&
                        (d.Status == NotificationDeliveryStatuses.Pending ||
                         d.Status == NotificationDeliveryStatuses.Retrying ||
                         d.Status == NotificationDeliveryStatuses.Processing))
            .ToListAsync(ct);
        foreach (var delivery in deliveries)
        {
            delivery.Status = NotificationDeliveryStatuses.Suppressed;
            delivery.LastErrorCode = errorCode;
            delivery.LastErrorMessage = "推送订阅已撤销或转移，未发送";
            delivery.LockedUntil = null;
            delivery.LockedBy = null;
            delivery.UpdatedAt = now;
        }
    }

    private static NotificationSubscriptionDto Map(NotificationSubscriptionEntity entity) =>
        new(
            entity.Id,
            entity.DeviceId,
            entity.Channel,
            entity.EndpointHost,
            entity.Status,
            entity.CreatedAt,
            entity.LastSeenAt,
            entity.RevokedAt);

    private (string Endpoint, string EndpointHost, byte[] P256Dh, byte[] Auth)
        NormalizeSubscription(CreateNotificationSubscriptionRequest request, string channel)
    {
        if (channel == NotificationChannels.WebPush)
        {
            if (!WebPushEndpointValidator.TryValidate(
                    request.Endpoint,
                    options.Value.AllowedEndpointHosts,
                    out var endpoint,
                    out var endpointError))
                throw new DomainException(40001, $"推送地址无效：{endpointError}");

            return (
                endpoint.AbsoluteUri,
                endpoint.IdnHost.ToLowerInvariant(),
                DecodeKey(request.Keys?.P256Dh, 65, "p256dh"),
                DecodeKey(request.Keys?.Auth, 16, "auth"));
        }

        if (request.Keys is not null)
            throw new DomainException(40001, "原生推送通道不接受 Web Push 密钥");

        var value = request.Endpoint?.Trim() ?? string.Empty;
        if (channel == NotificationChannels.Fcm)
        {
            if (value.Length is < 20 or > 4096 ||
                value.Any(character => character < 0x21 || character > 0x7e))
                throw new DomainException(40001, "FCM registration token 无效");
            return (value, "fcm", [], []);
        }

        if (channel == NotificationChannels.Wns)
        {
            if (value.Length > 8192 ||
                !Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != Uri.UriSchemeHttps ||
                endpoint.Port != 443 ||
                !string.IsNullOrEmpty(endpoint.UserInfo) ||
                !string.IsNullOrEmpty(endpoint.Fragment) ||
                !(endpoint.IdnHost.Equals("notify.windows.com", StringComparison.OrdinalIgnoreCase) ||
                  endpoint.IdnHost.EndsWith(".notify.windows.com", StringComparison.OrdinalIgnoreCase)))
                throw new DomainException(40001, "WNS channel URI 无效");
            return (endpoint.AbsoluteUri, endpoint.IdnHost.ToLowerInvariant(), [], []);
        }

        throw new DomainException(40001, "不支持的推送通道");
    }

    private static byte[] DecodeKey(string? value, int expectedLength, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512)
            throw new DomainException(40001, $"推送订阅密钥 {name} 无效");
        try
        {
            var bytes = WebPushCrypto.Base64UrlDecode(value);
            if (bytes.Length != expectedLength)
                throw new DomainException(40001, $"推送订阅密钥 {name} 长度无效");
            return bytes;
        }
        catch (FormatException)
        {
            throw new DomainException(40001, $"推送订阅密钥 {name} 编码无效");
        }
    }

    private static string HashEndpoint(string endpoint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))).ToLowerInvariant();

    private static bool IsUniqueViolation(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: "23505" }) return true;
        }
        return false;
    }
}
