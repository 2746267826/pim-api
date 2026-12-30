using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Notifications;

public sealed class NotificationPreferenceService(
    PimDbContext db,
    ICurrentUserService currentUser,
    TimeProvider clock)
{
    private Guid UserId => currentUser.UserId ?? throw new DomainException(40101, "请先登录");

    public async Task<NotificationPreferenceDto> GetAsync(string? deviceId, CancellationToken ct)
    {
        var userId = UserId;
        var normalizedDeviceId = NotificationDeviceId.NormalizeOptional(deviceId);
        if (normalizedDeviceId.Length == 0)
        {
            var account = await db.NotificationPreferences
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.UserId == userId, ct);
            return MapAccount(account, clock.GetUtcNow());
        }

        return MapDevice(await NotificationDevicePreferences.LoadAsync(
            db, userId, normalizedDeviceId, ct));
    }

    public async Task<NotificationPreferenceDto> UpdateAsync(
        UpdateNotificationPreferencesRequest request,
        string? deviceId,
        CancellationToken ct)
    {
        var userId = UserId;
        return await UserSessionLock.RunAsync(
            db,
            userId,
            () => UpdateCoreAsync(userId, request, deviceId, ct),
            ct);
    }

    private async Task<NotificationPreferenceDto> UpdateCoreAsync(
        Guid userId,
        UpdateNotificationPreferencesRequest request,
        string? deviceId,
        CancellationToken ct)
    {
        var normalizedDeviceId = NotificationDeviceId.NormalizeOptional(deviceId);
        var now = clock.GetUtcNow();
        if (normalizedDeviceId.Length == 0)
        {
            var account = await db.NotificationPreferences
                .SingleOrDefaultAsync(x => x.UserId == userId, ct)
                ?? AddAccount(userId, now);
            ApplyAccountUpdate(account, request, now);
            await db.SaveChangesAsync(ct);
            return MapAccount(account, now);
        }

        var accountEntity = await db.NotificationPreferences
            .SingleOrDefaultAsync(x => x.UserId == userId, ct)
            ?? AddAccount(userId, now);
        var device = await db.NotificationDevicePreferences
            .SingleOrDefaultAsync(x => x.UserId == userId && x.DeviceId == normalizedDeviceId, ct);
        if (device is null)
        {
            device = new NotificationDevicePreferenceEntity
            {
                UserId = userId,
                DeviceId = normalizedDeviceId,
                NotificationsEnabled = accountEntity.PushEnabled,
                InAppEnabled = accountEntity.InAppEnabled,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.NotificationDevicePreferences.Add(device);
        }

        ApplyDeviceUpdate(accountEntity, device, request, now);
        var disabledCategories = await UpsertCategoryPreferencesAsync(
            userId, normalizedDeviceId, accountEntity, device, request, now, ct);
        await db.SaveChangesAsync(ct);
        var pushSuppressionReason = request.PushEnabled == false
            ? "device_notifications_disabled"
            : request.SystemPermissionGranted == false
                ? "system_permission_disabled"
                : null;
        var suppressionReason = pushSuppressionReason ??
            (request.InAppEnabled == false ? "in_app_disabled" : null);
        await SuppressExistingDeviceEventsAsync(
            userId,
            normalizedDeviceId,
            disabledCategories,
            suppressionReason,
            pushSuppressionReason is not null,
            now,
            ct);
        return MapDevice(await NotificationDevicePreferences.LoadAsync(
            db, userId, normalizedDeviceId, ct));
    }

    private NotificationPreferenceEntity AddAccount(Guid userId, DateTimeOffset now)
    {
        var account = new NotificationPreferenceEntity
        {
            UserId = userId,
            DeviceOverridesJson = "{}",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.NotificationPreferences.Add(account);
        return account;
    }

    private static void ApplyAccountUpdate(
        NotificationPreferenceEntity account,
        UpdateNotificationPreferencesRequest request,
        DateTimeOffset now)
    {
        if (request.InAppEnabled.HasValue) account.InAppEnabled = request.InAppEnabled.Value;
        if (request.PushEnabled.HasValue) account.PushEnabled = request.PushEnabled.Value;
        if (request.TaskCompleted.HasValue) account.TaskCompleted = request.TaskCompleted.Value;
        if (request.NoteTranscriptionCompleted.HasValue)
            account.NoteTranscriptionCompleted = request.NoteTranscriptionCompleted.Value;
        if (request.NoteDerivedCompleted.HasValue)
            account.NoteDerivedCompleted = request.NoteDerivedCompleted.Value;
        if (request.CalendarReminder.HasValue)
            account.CalendarReminder = request.CalendarReminder.Value;
        account.Version = Guid.NewGuid();
        account.UpdatedAt = now;
    }

    private static void ApplyDeviceUpdate(
        NotificationPreferenceEntity account,
        NotificationDevicePreferenceEntity device,
        UpdateNotificationPreferencesRequest request,
        DateTimeOffset now)
    {
        if (request.InAppEnabled.HasValue) device.InAppEnabled = request.InAppEnabled.Value;
        if (request.PushEnabled.HasValue) device.NotificationsEnabled = request.PushEnabled.Value;
        if (request.SystemPermissionGranted.HasValue)
            device.SystemPermissionGranted = request.SystemPermissionGranted.Value;
        if (request.TimeZoneId is not null)
            device.TimeZoneId = NotificationDndSchedule.NormalizeTimeZone(request.TimeZoneId);
        if (request.DndSchedule is not null)
            device.DndScheduleJson = NotificationDevicePreferences.WriteDndSchedule(
                NotificationDndSchedule.Normalize(request.DndSchedule));
        device.LastOnlineAt = now;
        device.UpdatedAt = now;
        account.UpdatedAt = now;
        account.Version = Guid.NewGuid();
    }

    private async Task<IReadOnlyList<string>> UpsertCategoryPreferencesAsync(
        Guid userId,
        string deviceId,
        NotificationPreferenceEntity account,
        NotificationDevicePreferenceEntity device,
        UpdateNotificationPreferencesRequest request,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var updates = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (request.TaskCompleted.HasValue)
            updates[NotificationCategoryKeys.CalendarTaskCompleted] = request.TaskCompleted.Value;
        if (request.NoteTranscriptionCompleted.HasValue)
            updates[NotificationCategoryKeys.NotesTranscriptionAttention] = request.NoteTranscriptionCompleted.Value;
        if (request.NoteDerivedCompleted.HasValue)
        {
            updates[NotificationCategoryKeys.NotesSummaryReady] = request.NoteDerivedCompleted.Value;
            updates[NotificationCategoryKeys.NotesOrganizingReview] = request.NoteDerivedCompleted.Value;
        }
        if (request.CalendarReminder.HasValue)
            updates[NotificationCategoryKeys.CalendarReminderDue] = request.CalendarReminder.Value;
        if (request.Categories is not null)
        {
            foreach (var item in request.Categories)
            {
                if (!NotificationCategoryKeys.Required.Contains(item.Key, StringComparer.Ordinal))
                    throw new DomainException(40001, "通知分类键无效");
                updates[item.Key] = item.Value;
            }
        }
        if (updates.Count == 0) return [];

        var keys = updates.Keys.ToArray();
        var existing = await db.NotificationCategoryPreferences
            .Where(x => x.UserId == userId && x.DeviceId == deviceId && keys.Contains(x.CategoryKey))
            .ToListAsync(ct);
        foreach (var item in updates)
        {
            var row = existing.SingleOrDefault(x => x.CategoryKey == item.Key);
            if (row is null)
            {
                row = new NotificationCategoryPreferenceEntity
                {
                    UserId = userId,
                    DeviceId = deviceId,
                    CategoryKey = item.Key,
                    CreatedAt = now
                };
                db.NotificationCategoryPreferences.Add(row);
            }
            row.Enabled = item.Value;
            row.UpdatedAt = now;
        }

        // Keep the legacy JSON representation in sync for old installations and tests.
        var overrides = NotificationDevicePreferences.Read(account.DeviceOverridesJson);
        var current = overrides.GetValueOrDefault(deviceId)
            ?? new NotificationDevicePreferenceOverride(
                device.NotificationsEnabled,
                account.TaskCompleted,
                account.NoteTranscriptionCompleted,
                account.NoteDerivedCompleted,
                account.CalendarReminder,
                now);
        overrides[deviceId] = current with
        {
            PushEnabled = device.NotificationsEnabled,
            TaskCompleted = updates.TryGetValue(NotificationCategoryKeys.CalendarTaskCompleted, out var task)
                ? task : current.TaskCompleted,
            NoteTranscriptionCompleted = updates.TryGetValue(NotificationCategoryKeys.NotesTranscriptionAttention, out var transcription)
                ? transcription : current.NoteTranscriptionCompleted,
            NoteDerivedCompleted = updates.TryGetValue(NotificationCategoryKeys.NotesSummaryReady, out var derived)
                ? derived : current.NoteDerivedCompleted,
            CalendarReminder = updates.TryGetValue(NotificationCategoryKeys.CalendarReminderDue, out var reminder)
                ? reminder : current.CalendarReminder,
            UpdatedAt = now
        };
        account.DeviceOverridesJson = NotificationDevicePreferences.Write(overrides);
        return updates.Where(item => !item.Value).Select(item => item.Key).ToArray();
    }

    private async Task SuppressExistingDeviceEventsAsync(
        Guid userId,
        string deviceId,
        IReadOnlyCollection<string> disabledCategories,
        string? suppressionReason,
        bool suppressAllPushDeliveries,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (suppressionReason is null && disabledCategories.Count == 0) return;

        var eventQuery = db.NotificationEvents
            .IgnoreQueryFilters()
            .Where(item => item.UserId == userId &&
                           item.CreatedAt >= now.AddDays(-90) &&
                           (item.ExpiresAt == null || item.ExpiresAt > now));
        if (suppressionReason is null)
            eventQuery = eventQuery.Where(item => disabledCategories.Contains(item.CategoryKey));
        var eventInfos = await eventQuery
            .Select(item => new { item.Id, item.CategoryKey })
            .ToListAsync(ct);
        if (eventInfos.Count == 0) return;
        var eventIds = eventInfos.Select(item => item.Id).ToArray();

        var existingStates = await db.NotificationEventDeviceStates
            .IgnoreQueryFilters()
            .Where(item => item.UserId == userId && item.DeviceId == deviceId &&
                           eventIds.Contains(item.EventId))
            .ToDictionaryAsync(item => item.EventId, ct);
        foreach (var eventInfo in eventInfos)
        {
            if (!existingStates.TryGetValue(eventInfo.Id, out var state))
            {
                state = new NotificationEventDeviceStateEntity
                {
                    EventId = eventInfo.Id,
                    UserId = userId,
                    DeviceId = deviceId,
                    CreatedAt = now
                };
                db.NotificationEventDeviceStates.Add(state);
            }

            state.SuppressedAt ??= now;
            var requestedReason = disabledCategories.Contains(eventInfo.CategoryKey)
                ? "category_disabled"
                : suppressionReason;
            if (state.SuppressionReason is null ||
                state.SuppressionReason == "system_permission_disabled" &&
                requestedReason != "system_permission_disabled")
                state.SuppressionReason = requestedReason ?? "category_disabled";
            state.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);

        var deliveryEventIds = suppressAllPushDeliveries
            ? eventIds
            : eventInfos
                .Where(item => disabledCategories.Contains(item.CategoryKey))
                .Select(item => item.Id)
                .ToArray();
        if (deliveryEventIds.Length == 0) return;

        await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Where(item => item.UserId == userId && item.DeviceId == deviceId &&
                           deliveryEventIds.Contains(item.EventId) &&
                           (item.Status == NotificationDeliveryStatuses.Pending ||
                            item.Status == NotificationDeliveryStatuses.Retrying ||
                            item.Status == NotificationDeliveryStatuses.Processing))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, NotificationDeliveryStatuses.Suppressed)
                .SetProperty(item => item.LastErrorCode, suppressionReason ?? "category_disabled")
                .SetProperty(item => item.LastErrorMessage, "当前设备的通知偏好已关闭，事件保留在通知历史中")
                .SetProperty(item => item.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(item => item.LockedBy, (string?)null)
                .SetProperty(item => item.UpdatedAt, now), ct);
    }

    private static NotificationPreferenceDto MapAccount(
        NotificationPreferenceEntity? account,
        DateTimeOffset now) =>
        new(
            account?.InAppEnabled ?? true,
            account?.PushEnabled ?? true,
            account?.TaskCompleted ?? true,
            account?.NoteTranscriptionCompleted ?? true,
            account?.NoteDerivedCompleted ?? true,
            account?.CalendarReminder ?? true,
            account?.UpdatedAt ?? now,
            "",
            true,
            "UTC",
            NotificationDevicePreferences.DefaultCategories(account),
            []);

    private static NotificationPreferenceDto MapDevice(
        NotificationDevicePreferenceSnapshot snapshot) =>
        new(
            snapshot.InAppEnabled,
            snapshot.PushEnabled,
            snapshot.Categories.GetValueOrDefault(NotificationCategoryKeys.CalendarTaskCompleted, true),
            snapshot.Categories.GetValueOrDefault(NotificationCategoryKeys.NotesTranscriptionAttention, true),
            snapshot.Categories.GetValueOrDefault(NotificationCategoryKeys.NotesSummaryReady, true),
            snapshot.Categories.GetValueOrDefault(NotificationCategoryKeys.CalendarReminderDue, true),
            snapshot.UpdatedAt,
            snapshot.DeviceId,
            snapshot.SystemPermissionGranted,
            snapshot.TimeZoneId,
            snapshot.Categories,
            snapshot.DndSchedule);
}
