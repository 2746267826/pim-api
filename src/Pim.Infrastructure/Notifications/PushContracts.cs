using Pim.Core.Notifications;

namespace Pim.Infrastructure.Notifications;

public sealed record PushSubscriptionSecret(
    string Endpoint,
    byte[] P256Dh,
    byte[] Auth);

public sealed record PushNotificationMessage(
    string Title,
    string Body,
    string? DetailUrl,
    Guid NotificationId,
    string EventType,
    string? DeviceId = null,
    Guid? SourceNoteId = null,
    Guid? SourceRunId = null,
    bool SilentUpdate = false)
{
    /// <summary>Stable Q06 category key clients may filter on; never contains secrets.</summary>
    public string CategoryKey => NotificationCategories.ForEventType(EventType);
}

internal static class NotificationPushContent
{
    public static (string Title, string Body) For(NotificationEventEntity notification) =>
        notification.EventType switch
        {
            NotificationEventTypes.TaskCompleted =>
                ("任务已完成", "一项任务已完成，请打开 PIM 查看。"),
            NotificationEventTypes.CalendarReminderDue =>
                ("日历提醒", "有一条日历提醒已到期，请打开 PIM 查看。"),
            NotificationEventTypes.UploadAttentionDigest =>
                ("上传需要处理", "有笔记材料上传需要处理，请打开上传记录查看。"),
            _ => (notification.Title, notification.Body)
        };
}

public enum PushSendOutcome
{
    ProviderAccepted,
    RetryableFailure,
    SubscriptionGone,
    PermanentFailure
}

public sealed record PushSendResult(
    PushSendOutcome Outcome,
    string ErrorCode,
    string SafeMessage,
    string? ProviderMessageId = null)
{
    public static PushSendResult Accepted(string? providerMessageId = null) =>
        new(
            PushSendOutcome.ProviderAccepted,
            string.Empty,
            string.Empty,
            NormalizeProviderMessageId(providerMessageId));

    public static PushSendResult Retryable(string code) =>
        new(PushSendOutcome.RetryableFailure, code, "推送服务暂时不可用，稍后自动重试");

    public static PushSendResult Gone(string code = "subscription_gone") =>
        new(PushSendOutcome.SubscriptionGone, code, "设备推送地址已失效，请在通知设置中重新启用");

    public static PushSendResult Permanent(string code) =>
        new(PushSendOutcome.PermanentFailure, code, "推送服务拒绝了该条通知");

    private static string? NormalizeProviderMessageId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        return normalized.Length <= 512 && !normalized.Any(char.IsControl)
            ? normalized
            : null;
    }
}

public interface INotificationPushTransport
{
    string Channel { get; }

    bool IsConfigured { get; }

    string? PublicKey { get; }

    Task<PushSendResult> SendAsync(
        PushSubscriptionSecret subscription,
        PushNotificationMessage message,
        CancellationToken ct);
}

public interface IWebPushTransport : INotificationPushTransport
{
    string INotificationPushTransport.Channel => NotificationChannels.WebPush;
}
