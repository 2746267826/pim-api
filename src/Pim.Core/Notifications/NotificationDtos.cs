namespace Pim.Core.Notifications;

public static class NotificationEventTypes
{
    public const string TaskCompleted = "calendar.task.completed";
    public const string CalendarReminderDue = "calendar.reminder.due";
    public const string NoteTranscriptionCompleted = "note.transcription.completed";
    public const string NoteTranscriptionAttention = "note.transcription.attention";
    public const string NoteDerivedCompleted = "note.derived.completed";
    public const string NoteDerivedAttention = "note.derived.attention";
    public const string Test = "notification.test";
    /// <summary>Q06 upload attention digest emitted when a note material upload fails.</summary>
    public const string UploadAttentionDigest = "upload.attention_digest";
    /// <summary>J09 connection-level AI usage limit reminder.</summary>
    public const string AiUsageLimitReminder = "ai.usage.limit_reminder";

    public static readonly string[] All =
    [
        TaskCompleted,
        CalendarReminderDue,
        NoteTranscriptionAttention,
        NoteDerivedCompleted,
        NoteDerivedAttention,
        Test,
        UploadAttentionDigest,
        AiUsageLimitReminder
    ];
}

/// <summary>
/// Stable client-facing category keys confirmed for Q06. Clients may filter on these
/// values independently of the internal event type names.
/// </summary>
public static class NotificationCategoryKeys
{
    public const string NotesSummaryReady = "notes.summary_ready";
    public const string NotesTranscriptionAttention = "notes.transcription_attention";
    public const string NotesOrganizingReview = "notes.organizing_review";
    public const string UploadsAttentionDigest = "uploads.attention_digest";
    public const string CalendarTaskCompleted = "calendar.task_completed";
    public const string CalendarReminderDue = "calendar.reminder_due";
    public const string AiUsageLimitReminder = "ai.usage.limit_reminder";

    public static readonly string[] Required =
    [
        NotesSummaryReady,
        NotesTranscriptionAttention,
        NotesOrganizingReview,
        UploadsAttentionDigest,
        CalendarTaskCompleted,
        CalendarReminderDue,
        AiUsageLimitReminder
    ];
}

/// <summary>
/// The single event-type to category-key mapping used by scanner, delivery and clients.
/// Event types without a Q06 alias keep their event type as their category key.
/// </summary>
public static class NotificationCategories
{
    private static readonly IReadOnlyDictionary<string, string> Aliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [NotificationEventTypes.TaskCompleted] =
                NotificationCategoryKeys.CalendarTaskCompleted,
            [NotificationEventTypes.NoteTranscriptionCompleted] =
                NotificationCategoryKeys.NotesSummaryReady,
            [NotificationEventTypes.NoteDerivedCompleted] =
                NotificationCategoryKeys.NotesSummaryReady,
            [NotificationEventTypes.NoteTranscriptionAttention] =
                NotificationCategoryKeys.NotesTranscriptionAttention,
            [NotificationEventTypes.NoteDerivedAttention] =
                NotificationCategoryKeys.NotesOrganizingReview,
            [NotificationEventTypes.CalendarReminderDue] =
                NotificationCategoryKeys.CalendarReminderDue,
            [NotificationEventTypes.UploadAttentionDigest] =
                NotificationCategoryKeys.UploadsAttentionDigest,
            [NotificationEventTypes.AiUsageLimitReminder] =
                NotificationCategoryKeys.AiUsageLimitReminder
        };

    public static string ForEventType(string eventType) =>
        Aliases.TryGetValue(eventType, out var categoryKey) ? categoryKey : eventType;

    /// <summary>Category keys that this slice can actually emit.</summary>
    public static IReadOnlyList<string> ProducibleKeys =>
        NotificationEventTypes.All
            .Select(ForEventType)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>All confirmed Q06 keys, including reserved keys without a producer yet.</summary>
    public static IReadOnlyList<string> AllKeys =>
        NotificationCategoryKeys.Required
            .Concat(ProducibleKeys)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}

public static class NotificationChannels
{
    public const string WebPush = "WebPush";
    public const string Fcm = "FCM";
    public const string Wns = "WNS";
}

public static class NotificationDeliveryStatuses
{
    public const string Pending = "Pending";
    public const string Processing = "Processing";
    public const string Retrying = "Retrying";
    public const string ProviderAccepted = "ProviderAccepted";
    public const string Delivered = "Delivered";
    public const string DeadLetter = "DeadLetter";
    public const string Suppressed = "Suppressed";
    public const string Skipped = "Skipped";

    public static readonly string[] All =
    [
        Pending, Processing, Retrying, ProviderAccepted, Delivered, DeadLetter, Suppressed, Skipped
    ];
}

public sealed record NotificationPreferenceDto(
    bool InAppEnabled,
    bool PushEnabled,
    bool TaskCompleted,
    bool NoteTranscriptionCompleted,
    bool NoteDerivedCompleted,
    bool CalendarReminder,
    DateTimeOffset UpdatedAt,
    string DeviceId = "",
    bool SystemPermissionGranted = true,
    string TimeZoneId = "UTC",
    IReadOnlyDictionary<string, bool>? Categories = null,
    IReadOnlyList<NotificationDndWindowDto>? DndSchedule = null);

public sealed record NotificationDndWindowDto(
    int DayOfWeek,
    string Start,
    string End);

public sealed record UpdateNotificationPreferencesRequest(
    bool? InAppEnabled,
    bool? PushEnabled,
    bool? TaskCompleted,
    bool? NoteTranscriptionCompleted,
    bool? NoteDerivedCompleted,
    bool? CalendarReminder,
    bool? SystemPermissionGranted = null,
    string? TimeZoneId = null,
    IReadOnlyDictionary<string, bool>? Categories = null,
    IReadOnlyList<NotificationDndWindowDto>? DndSchedule = null);

public sealed record NotificationSubscriptionKeysDto(string P256Dh, string Auth);

public sealed record CreateNotificationSubscriptionRequest(
    string DeviceId,
    string Channel,
    string Endpoint,
    NotificationSubscriptionKeysDto? Keys = null);

public sealed record RevokeCurrentNotificationSubscriptionRequest(
    string? DeviceId,
    string? Endpoint);

public sealed record NotificationSubscriptionRevokeResponse(int Revoked);

public sealed record NotificationSubscriptionDto(
    Guid Id,
    string DeviceId,
    string Channel,
    string EndpointHost,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? RevokedAt);

public sealed record NotificationCapabilitiesDto(
    bool WebPushConfigured,
    string? WebPushPublicKey,
    bool FcmConfigured,
    bool WnsConfigured,
    bool SseEnabled,
    IReadOnlyList<string> EventTypes);

public sealed record NotificationDto(
    Guid Id,
    long Cursor,
    string Type,
    string Title,
    string Body,
    string? DetailUrl,
    bool IsRead,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt,
    string? CategoryKey = null,
    bool IsDismissed = false,
    bool IsInvalidated = false,
    DateTimeOffset? ResolvedAt = null,
    Guid? SourceNoteId = null,
    Guid? SourceRunId = null,
    Guid? SourceVersionId = null,
    Guid? SourceObjectId = null,
    bool IsDeviceSuppressed = false);

public sealed record NotificationListResponse(
    IReadOnlyList<NotificationDto> Items,
    int UnreadCount);

public sealed record NotificationDeliveryDto(
    Guid Id,
    Guid NotificationId,
    string Type,
    string Title,
    string Channel,
    string DeviceId,
    string Status,
    int AttemptCount,
    DateTimeOffset NextAttemptAt,
    string? LastErrorCode,
    string? LastErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? DeadLetteredAt);

public sealed record NotificationDeliveryListResponse(IReadOnlyList<NotificationDeliveryDto> Items);

public sealed record NotificationReadResponse(Guid Id, DateTimeOffset? ReadAt);

public sealed record NotificationReadAllResponse(int Updated);

public sealed record NotificationDismissResponse(Guid Id, string DeviceId, DateTimeOffset DismissedAt);
public sealed record NotificationClickedResponse(Guid Id, string DeviceId, DateTimeOffset ClickedAt);
public sealed record NotificationLocalPostAcceptedResponse(
    Guid Id,
    string DeviceId,
    DateTimeOffset LocalPostAcceptedAt);
public sealed record NotificationResolveResponse(Guid Id, DateTimeOffset ResolvedAt);

public sealed record NotificationTestResponse(bool Enqueued, string Message);
