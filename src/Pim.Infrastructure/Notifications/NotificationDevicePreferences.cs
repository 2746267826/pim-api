using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Notifications;

internal static class NotificationDeviceId
{
    public static string NormalizeOptional(string? value)
    {
        var deviceId = value?.Trim() ?? string.Empty;
        if (deviceId.Length == 0) return string.Empty;
        if (deviceId.Length > 160 ||
            deviceId.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '-' or '_' or '.' or ':')))
            throw new DomainException(40001, "设备标识无效");
        return deviceId;
    }

    public static string NormalizeRequired(string? value)
    {
        var deviceId = NormalizeOptional(value);
        if (deviceId.Length == 0) throw new DomainException(40001, "设备标识无效");
        return deviceId;
    }
}

internal sealed record NotificationDevicePreferenceOverride(
    bool PushEnabled,
    bool TaskCompleted,
    bool NoteTranscriptionCompleted,
    bool NoteDerivedCompleted,
    bool CalendarReminder,
    DateTimeOffset UpdatedAt);

internal sealed record NotificationDevicePreferenceSnapshot(
    string DeviceId,
    bool NotificationsEnabled,
    bool InAppEnabled,
    bool PushEnabled,
    bool SystemPermissionGranted,
    string TimeZoneId,
    IReadOnlyDictionary<string, bool> Categories,
    IReadOnlyList<NotificationDndWindowDto> DndSchedule,
    DateTimeOffset UpdatedAt)
{
    public bool AllowsCategory(string eventType) =>
        NotificationsEnabled &&
        NotificationPreferencePolicy.IsCategoryKeyEnabled(
            NotificationCategories.ForEventType(eventType),
            Categories);

    public bool AllowsSystemPush(string eventType) =>
        AllowsCategory(eventType) && SystemPermissionGranted && PushEnabled;

    public bool IsInDnd(DateTimeOffset utcNow) =>
        NotificationDndSchedule.IsInDnd(utcNow, TimeZoneId, DndSchedule);

    public DateTimeOffset NextAllowedAt(DateTimeOffset utcNow) =>
        NotificationDndSchedule.NextAllowedAt(utcNow, TimeZoneId, DndSchedule);
}

internal static class NotificationDevicePreferences
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxDevices = 20;

    public static IReadOnlyDictionary<string, bool> DefaultCategories(
        NotificationPreferenceEntity? account = null)
    {
        var defaults = NotificationCategoryKeys.Required
            .ToDictionary(key => key, _ => true, StringComparer.Ordinal);
        defaults[NotificationCategoryKeys.CalendarTaskCompleted] = account?.TaskCompleted ?? true;
        defaults[NotificationCategoryKeys.CalendarReminderDue] =
            account?.CalendarReminder ?? true;
        defaults[NotificationCategoryKeys.NotesTranscriptionAttention] =
            account?.NoteTranscriptionCompleted ?? true;
        defaults[NotificationCategoryKeys.NotesSummaryReady] =
            account?.NoteDerivedCompleted ?? true;
        defaults[NotificationCategoryKeys.NotesOrganizingReview] =
            account?.NoteDerivedCompleted ?? true;
        return defaults;
    }

    public static async Task<NotificationDevicePreferenceSnapshot> LoadAsync(
        PimDbContext db,
        Guid userId,
        string deviceId,
        CancellationToken ct)
    {
        var account = await db.NotificationPreferences
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == userId, ct);
        var categories = new Dictionary<string, bool>(DefaultCategories(account), StringComparer.Ordinal);
        var device = string.IsNullOrEmpty(deviceId)
            ? null
            : await db.NotificationDevicePreferences
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.UserId == userId && x.DeviceId == deviceId, ct);

        if (device is null && !string.IsNullOrEmpty(deviceId))
        {
            var legacy = Read(account?.DeviceOverridesJson).GetValueOrDefault(deviceId);
            if (legacy is not null)
            {
                device = new NotificationDevicePreferenceEntity
                {
                    UserId = userId,
                    DeviceId = deviceId,
                    PushSubscriptionStatus = "Legacy",
                    NotificationsEnabled = legacy.PushEnabled,
                    InAppEnabled = account?.InAppEnabled ?? true,
                    SystemPermissionGranted = true,
                    TimeZoneId = "UTC",
                    UpdatedAt = legacy.UpdatedAt
                };
                categories[NotificationCategoryKeys.CalendarReminderDue] = legacy.CalendarReminder;
                categories[NotificationCategoryKeys.NotesTranscriptionAttention] = legacy.NoteTranscriptionCompleted;
                categories[NotificationCategoryKeys.NotesSummaryReady] = legacy.NoteDerivedCompleted;
                categories[NotificationCategoryKeys.NotesOrganizingReview] = legacy.NoteDerivedCompleted;
            }
        }

        if (!string.IsNullOrEmpty(deviceId))
        {
            var stored = await db.NotificationCategoryPreferences
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(x => x.UserId == userId && x.DeviceId == deviceId)
                .ToListAsync(ct);
            foreach (var item in stored) categories[item.CategoryKey] = item.Enabled;
        }

        return new NotificationDevicePreferenceSnapshot(
            deviceId,
            device?.NotificationsEnabled ?? true,
            device?.InAppEnabled ?? account?.InAppEnabled ?? true,
            device?.NotificationsEnabled ?? account?.PushEnabled ?? true,
            device?.SystemPermissionGranted ?? true,
            NotificationDndSchedule.NormalizeTimeZone(device?.TimeZoneId),
            categories,
            ReadDndSchedule(device?.DndScheduleJson),
            device?.UpdatedAt ?? account?.UpdatedAt ?? DateTimeOffset.UtcNow);
    }

    public static IReadOnlyList<NotificationDndWindowDto> ReadDndSchedule(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<NotificationDndWindowDto>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string WriteDndSchedule(IReadOnlyList<NotificationDndWindowDto>? schedule) =>
        JsonSerializer.Serialize(schedule ?? [], Json);

    public static Dictionary<string, NotificationDevicePreferenceOverride> Read(
        string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, NotificationDevicePreferenceOverride>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, NotificationDevicePreferenceOverride>>(
                       json, Json)
                   ?? new Dictionary<string, NotificationDevicePreferenceOverride>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, NotificationDevicePreferenceOverride>();
        }
    }

    public static string Write(
        IReadOnlyDictionary<string, NotificationDevicePreferenceOverride> overrides) =>
        JsonSerializer.Serialize(overrides, Json);

    public static bool CanAddDevice(
        IReadOnlyDictionary<string, NotificationDevicePreferenceOverride> overrides,
        string deviceId) =>
        overrides.ContainsKey(deviceId) || overrides.Count < MaxDevices;

    public static bool AllowsPush(
        string eventType,
        string deviceId,
        NotificationPreferenceEntity? account,
        IReadOnlyDictionary<string, NotificationDevicePreferenceOverride> overrides)
    {
        var device = overrides.GetValueOrDefault(deviceId);
        var pushEnabled = device?.PushEnabled ?? account?.PushEnabled ?? true;
        if (!pushEnabled) return false;
        return NotificationPreferencePolicy.IsCategoryKeyEnabled(
            NotificationCategories.ForEventType(eventType),
            device?.TaskCompleted ?? account?.TaskCompleted ?? true,
            device?.NoteTranscriptionCompleted ?? account?.NoteTranscriptionCompleted ?? true,
            device?.NoteDerivedCompleted ?? account?.NoteDerivedCompleted ?? true,
            device?.CalendarReminder ?? account?.CalendarReminder ?? true);
    }
}

internal static class NotificationPreferencePolicy
{
    public static bool IsCategoryEnabled(
        string eventType,
        bool taskCompleted,
        bool noteTranscriptionCompleted,
        bool noteDerivedCompleted,
        bool calendarReminder) =>
        eventType switch
        {
            NotificationEventTypes.TaskCompleted => taskCompleted,
            NotificationEventTypes.CalendarReminderDue => calendarReminder,
            NotificationEventTypes.NoteTranscriptionCompleted => noteTranscriptionCompleted,
            NotificationEventTypes.NoteTranscriptionAttention => noteTranscriptionCompleted,
            NotificationEventTypes.NoteDerivedCompleted => noteDerivedCompleted,
            NotificationEventTypes.NoteDerivedAttention => noteDerivedCompleted,
            NotificationEventTypes.Test => true,
            NotificationEventTypes.AiUsageLimitReminder => true,
            _ => false
        };

    public static bool IsCategoryKeyEnabled(
        string categoryKey,
        bool taskCompleted,
        bool noteTranscriptionCompleted,
        bool noteDerivedCompleted,
        bool calendarReminder) =>
        categoryKey switch
        {
            NotificationCategoryKeys.NotesTranscriptionAttention => noteTranscriptionCompleted,
            NotificationCategoryKeys.NotesSummaryReady => noteDerivedCompleted,
            NotificationCategoryKeys.NotesOrganizingReview => noteDerivedCompleted,
            NotificationCategoryKeys.UploadsAttentionDigest => true,
            NotificationCategoryKeys.CalendarTaskCompleted => taskCompleted,
            NotificationCategoryKeys.CalendarReminderDue => calendarReminder,
            _ => IsCategoryEnabled(
                categoryKey,
                taskCompleted,
                noteTranscriptionCompleted,
                noteDerivedCompleted,
                calendarReminder)
        };

    public static bool IsCategoryKeyEnabled(
        string categoryKey,
        IReadOnlyDictionary<string, bool> categories) =>
        categoryKey == NotificationEventTypes.Test ||
        (categories.TryGetValue(categoryKey, out var enabled) && enabled);
}

internal static class NotificationDndSchedule
{
    private static readonly string[] TimeZoneCandidates = ["UTC", "Etc/UTC"];

    public static string NormalizeTimeZone(string? value)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? "UTC" : value.Trim();
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(candidate);
            return candidate;
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneCandidates[0];
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneCandidates[0];
        }
    }

    public static IReadOnlyList<NotificationDndWindowDto> Normalize(
        IReadOnlyList<NotificationDndWindowDto>? schedule)
    {
        if (schedule is null) return [];
        var result = new List<NotificationDndWindowDto>(Math.Min(16, schedule.Count));
        foreach (var item in schedule.Take(16))
        {
            if (item.DayOfWeek is < 0 or > 6) throw new DomainException(40001, "免打扰星期无效");
            if (!TimeOnly.TryParseExact(item.Start, "HH:mm", out var start) ||
                !TimeOnly.TryParseExact(item.End, "HH:mm", out var end))
                throw new DomainException(40001, "免打扰时间无效");
            result.Add(new NotificationDndWindowDto(item.DayOfWeek, start.ToString("HH:mm"), end.ToString("HH:mm")));
        }
        return result;
    }

    public static bool IsInDnd(
        DateTimeOffset utcNow,
        string timeZoneId,
        IReadOnlyList<NotificationDndWindowDto> schedule) =>
        CurrentWindowEnd(utcNow, timeZoneId, schedule) is not null;

    public static DateTimeOffset NextAllowedAt(
        DateTimeOffset utcNow,
        string timeZoneId,
        IReadOnlyList<NotificationDndWindowDto> schedule)
    {
        if (schedule.Count == 0) return utcNow;
        var currentEnd = CurrentWindowEnd(utcNow, timeZoneId, schedule);
        if (currentEnd is not null) return currentEnd.Value;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(NormalizeTimeZone(timeZoneId));
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        DateTimeOffset? candidate = null;
        for (var dayOffset = -1; dayOffset <= 8; dayOffset++)
        {
            var date = local.Date.AddDays(dayOffset);
            var day = (int)date.DayOfWeek;
            foreach (var window in schedule.Where(x => x.DayOfWeek == day))
            {
                var start = TimeOnly.ParseExact(window.Start, "HH:mm");
                var end = TimeOnly.ParseExact(window.End, "HH:mm");
                var startAt = At(zone, date, start);
                var endDate = end <= start ? date.AddDays(1) : date;
                var endAt = At(zone, endDate, end);
                if (local >= startAt && local < endAt)
                {
                    var utc = endAt.ToUniversalTime();
                    return utc > utcNow ? utc : utcNow;
                }
                if (startAt > local && (candidate is null || startAt < candidate)) candidate = startAt;
            }
        }
        return candidate?.ToUniversalTime() ?? utcNow;
    }

    private static DateTimeOffset? CurrentWindowEnd(
        DateTimeOffset utcNow,
        string timeZoneId,
        IReadOnlyList<NotificationDndWindowDto> schedule)
    {
        if (schedule.Count == 0) return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(NormalizeTimeZone(timeZoneId));
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        foreach (var dayOffset in new[] { -1, 0 })
        {
            var date = local.Date.AddDays(dayOffset);
            var day = (int)date.DayOfWeek;
            foreach (var window in schedule.Where(x => x.DayOfWeek == day))
            {
                var start = TimeOnly.ParseExact(window.Start, "HH:mm");
                var end = TimeOnly.ParseExact(window.End, "HH:mm");
                var startAt = At(zone, date, start);
                var endDate = end <= start ? date.AddDays(1) : date;
                var endAt = At(zone, endDate, end);
                if (local >= startAt && local < endAt) return endAt.ToUniversalTime();
            }
        }
        return null;
    }

    private static DateTimeOffset At(TimeZoneInfo zone, DateTime date, TimeOnly time)
    {
        var local = DateTime.SpecifyKind(date.Add(time.ToTimeSpan()), DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }
}
