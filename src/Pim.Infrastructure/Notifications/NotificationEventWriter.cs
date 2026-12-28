using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pim.Core.Notifications;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Notifications;

public sealed record NotificationEventDraft(
    string EventType,
    string DedupeKey,
    string Title,
    string Body,
    string? DetailUrl,
    Guid? SourceNoteId = null,
    Guid? SourceRunId = null,
    Guid? SourceVersionId = null,
    Guid? SourceObjectId = null);

public enum NotificationEnqueueOutcome
{
    Enqueued,
    Duplicate,
    Disabled,
    Failed
}

public static class NotificationEventDrafts
{
    public static NotificationEventDraft TaskCompleted(
        Guid taskId,
        DateTimeOffset completedAt,
        string title) =>
        new(
            NotificationEventTypes.TaskCompleted,
            $"calendar-task-completed:{taskId:D}:{completedAt.UtcTicks}",
            $"任务已完成：{title}",
            "任务已标记为完成。",
            "/tasks",
            SourceObjectId: taskId);

    public static NotificationEventDraft ReminderDue(
        Guid reminderId,
        DateTimeOffset scheduledAt,
        string title,
        string? body,
        string relatedObjectType) =>
        new(
            NotificationEventTypes.CalendarReminderDue,
            $"calendar-reminder:{reminderId:D}:{scheduledAt.UtcTicks}",
            $"提醒：{title}",
            string.IsNullOrWhiteSpace(body) ? "提醒时间已到。" : body,
            relatedObjectType.Equals("confirmation", StringComparison.OrdinalIgnoreCase)
                ? "/confirmations"
                : "/reminders",
            SourceObjectId: reminderId);

    public static NotificationEventDraft NoteTranscriptionCompleted(
        Guid taskId,
        Guid noteId,
        Guid versionId) =>
        new(
            NotificationEventTypes.NoteTranscriptionCompleted,
            $"note-transcription-completed:{taskId:D}",
            "转写已完成",
            "笔记材料的语音转写已完成，可查看逐字稿与后续整理状态。",
            $"/native-notes/processing?noteId={noteId:D}",
            SourceNoteId: noteId,
            SourceRunId: taskId,
            SourceVersionId: versionId);

    public static NotificationEventDraft NoteTranscriptionAttention(
        Guid taskId,
        Guid noteId,
        Guid revision) =>
        new(
            NotificationEventTypes.NoteTranscriptionAttention,
            $"note-transcription-attention:{taskId:D}:{revision:D}",
            "转写需要处理",
            "笔记材料有转写片段失败或停止，请打开处理页检查并重试。",
            $"/native-notes/processing?noteId={noteId:D}",
            SourceNoteId: noteId,
            SourceRunId: taskId);

    public static NotificationEventDraft NoteDerivedCompleted(
        Guid taskId,
        Guid noteId,
        Guid versionId) =>
        new(
            NotificationEventTypes.NoteDerivedCompleted,
            $"note-derived-completed:{taskId:D}",
            "整理已完成",
            "笔记材料的完整记录与独立分析已生成，可打开处理页查看。",
            $"/native-notes/processing?noteId={noteId:D}",
            SourceNoteId: noteId,
            SourceRunId: taskId,
            SourceVersionId: versionId);

    public static NotificationEventDraft NoteDerivedAttention(
        Guid taskId,
        Guid noteId,
        Guid revision) =>
        new(
            NotificationEventTypes.NoteDerivedAttention,
            $"note-derived-attention:{taskId:D}:{revision:D}",
            "整理需要复核",
            "笔记整理结果不完整或需要人工复核，请打开处理页查看。",
            $"/native-notes/processing?noteId={noteId:D}",
            SourceNoteId: noteId,
            SourceRunId: taskId);

    public static NotificationEventDraft UploadAttention(
        Guid versionId,
        Guid noteId,
        string? reason,
        DateTimeOffset occurredAt,
        Guid? digestUserId = null) =>
        new(
            NotificationEventTypes.UploadAttentionDigest,
            digestUserId is { } userId
                ? $"upload-attention-digest:{userId:D}"
                : $"upload-attention:{versionId:D}:{occurredAt.UtcTicks}",
            "上传需要处理",
            string.IsNullOrWhiteSpace(reason)
                ? "有笔记材料上传需要人工处理。"
                : $"笔记材料上传需要处理：{NormalizeDraftText(reason)}",
            $"/native-notes/processing?noteId={noteId:D}",
            SourceNoteId: noteId,
            SourceVersionId: versionId);

    public static NotificationEventDraft AiUsageLimitReminder(
        Guid reminderId,
        Guid connectionId,
        string connectionName,
        string period,
        string cycleKey,
        string level) =>
        new(
            NotificationEventTypes.AiUsageLimitReminder,
            $"ai-usage-reminder:{reminderId:D}",
            "AI 用量提醒",
            $"服务连接“{NormalizeDraftText(connectionName)}”在 {cycleKey} 达到" +
            (level == "reached" ? "提醒值" : "提前提醒") + "。请查看原周期用量明细。",
            $"/settings/ai?tab=history&connectionId={connectionId:D}&period={Uri.EscapeDataString(period)}" +
            $"&cycleKey={Uri.EscapeDataString(cycleKey)}&reminderId={reminderId:D}",
            SourceObjectId: reminderId);

    private static string NormalizeDraftText(string value)
    {
        var normalized = value.Trim().ReplaceLineEndings(" ");
        return normalized[..Math.Min(300, normalized.Length)];
    }
}

public sealed class NotificationEventWriter(
    PimDbContext db,
    TimeProvider clock,
    ILogger<NotificationEventWriter> logger)
{
    public async Task<bool> UpdateSummaryAfterTranscriptionAsync(
        Guid userId,
        Guid noteId,
        Guid sourceVersionId,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var updated = await db.NotificationEvents
            .Where(x => x.UserId == userId &&
                        x.EventType == NotificationEventTypes.NoteDerivedCompleted &&
                        x.SourceNoteId == noteId &&
                        x.SourceVersionId == sourceVersionId &&
                        x.InvalidatedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Title, "笔记处理完成")
                .SetProperty(x => x.Body, "整理结果和语音转写均已完成，可打开处理页查看。")
                .SetProperty(x => x.UpdatedAt, now), ct);
        return updated > 0;
    }

    public async Task<NotificationEnqueueOutcome> TryEnqueueAsync(
        Guid userId,
        NotificationEventDraft draft,
        CancellationToken ct)
    {
        if (userId == Guid.Empty) return NotificationEnqueueOutcome.Disabled;
        if (!IsKnownEventType(draft.EventType))
            throw new ArgumentException("Unknown notification event type", nameof(draft));
        if (string.IsNullOrWhiteSpace(draft.DedupeKey) || draft.DedupeKey.Length > 200)
            throw new ArgumentException("Notification dedupe key is invalid", nameof(draft));

        var now = clock.GetUtcNow();
        var accountPreferences = await NotificationDevicePreferences.LoadAsync(
            db, userId, string.Empty, ct);
        var eligibleSubscriptionIds = await EligibleSubscriptionIdsAsync(userId, draft.EventType, ct);
        var shouldFanout = eligibleSubscriptionIds.Count > 0;
        var shouldShowInApp = accountPreferences.InAppEnabled &&
                              accountPreferences.AllowsCategory(draft.EventType);
        var isDisabled = !shouldShowInApp && !shouldFanout;
        var entity = new NotificationEventEntity
        {
            UserId = userId,
            EventType = draft.EventType,
            CategoryKey = NotificationCategories.ForEventType(draft.EventType),
            DedupeKey = draft.DedupeKey.Trim(),
            Title = NormalizeText(draft.Title, 255, "PIM 通知"),
            Body = NormalizeText(draft.Body, 1000, string.Empty),
            DetailUrl = NormalizeDetailUrl(draft.DetailUrl),
            SourceNoteId = draft.SourceNoteId,
            SourceRunId = draft.SourceRunId,
            SourceVersionId = draft.SourceVersionId,
            SourceObjectId = draft.SourceObjectId,
            // The account inbox is the durable source of truth. Device preferences are
            // evaluated when selecting delivery targets and never erase history.
            InAppVisible = shouldShowInApp,
            PushEligible = shouldFanout,
            EligibleSubscriptionIdsJson = NotificationEventSnapshot.Write(eligibleSubscriptionIds),
            FanoutStatus = shouldFanout ? "Pending" : "Completed",
            NextFanoutAt = now,
            CreatedAt = now,
            FanoutCompletedAt = shouldFanout ? null : now,
            ExpiresAt = now.AddDays(90)
        };

        db.NotificationEvents.Add(entity);
        await CreateSuppressedDeviceStatesAsync(entity, draft.EventType, now, ct);
        try
        {
            await db.SaveChangesAsync(ct);
            return isDisabled ? NotificationEnqueueOutcome.Disabled : NotificationEnqueueOutcome.Enqueued;
        }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            db.Entry(entity).State = EntityState.Detached;
            foreach (var entry in db.ChangeTracker.Entries<NotificationEventDeviceStateEntity>()
                         .Where(x => x.Entity.EventId == entity.Id).ToList())
                entry.State = EntityState.Detached;
            if (draft.EventType == NotificationEventTypes.UploadAttentionDigest)
            {
                await db.NotificationEvents
                    .Where(x => x.UserId == userId && x.DedupeKey == entity.DedupeKey)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Title, "上传需要处理")
                        .SetProperty(x => x.Body, "账号有一个或多个笔记材料上传问题需要处理，请打开上传记录。")
                        .SetProperty(x => x.UpdatedAt, now), ct);
            }
            return NotificationEnqueueOutcome.Duplicate;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            db.Entry(entity).State = EntityState.Detached;
            foreach (var entry in db.ChangeTracker.Entries<NotificationEventDeviceStateEntity>()
                         .Where(x => x.Entity.EventId == entity.Id).ToList())
                entry.State = EntityState.Detached;
            logger.LogWarning(
                "Notification event could not be persisted for user {UserId} ({ErrorType})",
                userId, error.GetType().Name);
            return NotificationEnqueueOutcome.Failed;
        }
    }

    private async Task CreateSuppressedDeviceStatesAsync(
        NotificationEventEntity entity,
        string eventType,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var deviceIds = await db.NotificationDevicePreferences
            .IgnoreQueryFilters()
            .Where(x => x.UserId == entity.UserId)
            .Select(x => x.DeviceId)
            .Union(db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .Where(x => x.UserId == entity.UserId && x.Channel == NotificationChannels.WebPush)
                .Select(x => x.DeviceId))
            .Distinct()
            .ToListAsync(ct);
        foreach (var deviceId in deviceIds)
        {
            var snapshot = await NotificationDevicePreferences.LoadAsync(
                db, entity.UserId, deviceId, ct);
            if (snapshot.InAppEnabled && snapshot.AllowsCategory(eventType)) continue;
            db.NotificationEventDeviceStates.Add(new NotificationEventDeviceStateEntity
            {
                EventId = entity.Id,
                UserId = entity.UserId,
                DeviceId = deviceId,
                SuppressedAt = now,
                SuppressionReason = snapshot.InAppEnabled
                    ? "category_disabled"
                    : "device_notifications_disabled",
                CreatedAt = now,
                UpdatedAt = now
            });
        }
    }

    private async Task<List<Guid>> EligibleSubscriptionIdsAsync(
        Guid userId,
        string eventType,
        CancellationToken ct)
    {
        var subscriptions = await db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.UserId == userId &&
                        s.Channel == NotificationChannels.WebPush &&
                        s.Status == "Active")
            .Select(s => new { s.Id, s.DeviceId })
            .ToListAsync(ct);
        var eligible = new List<Guid>(subscriptions.Count);
        foreach (var subscription in subscriptions)
        {
            var snapshot = await NotificationDevicePreferences.LoadAsync(
                db, userId, subscription.DeviceId, ct);
            if (snapshot.AllowsSystemPush(eventType)) eligible.Add(subscription.Id);
        }
        return eligible;
    }

    private static bool IsKnownEventType(string eventType) =>
        NotificationEventTypes.All.Contains(eventType, StringComparer.Ordinal);

    private static string NormalizeText(string? value, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        var lastWasNewline = false;
        foreach (var character in value.Trim())
        {
            if (character == '\r') continue;
            if (character == '\n')
            {
                if (!lastWasNewline) builder.Append('\n');
                lastWasNewline = true;
                continue;
            }
            if (char.IsControl(character)) continue;
            builder.Append(character);
            lastWasNewline = false;
            if (builder.Length >= maxLength) break;
        }
        var result = builder.ToString().Trim();
        if (result.Length == 0) return fallback;
        if (result.Length <= maxLength) return result;
        return result[..(maxLength - 1)] + "…";
    }

    private static string? NormalizeDetailUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 500 ||
            !trimmed.StartsWith('/') ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Any(char.IsControl))
            return null;
        return trimmed;
    }

    private static bool IsUniqueViolation(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: "23505" }) return true;
            if (current.GetType().Name == "SqliteException" &&
                current.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
