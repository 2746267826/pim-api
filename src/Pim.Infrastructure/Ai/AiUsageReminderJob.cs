using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Notifications;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notifications;

namespace Pim.Infrastructure.Ai;

/// <summary>Recover receipts committed before a restart, timeout or transient evaluation failure.</summary>
public sealed class AiUsageReminderJob(PimDbContext db, AiUsageLimitService reminders,
    NotificationEventWriter notifications, ILogger<AiUsageReminderJob> logger,
    TimeProvider? clock = null)
{
    public async Task RunAsync(CancellationToken ct)
    {
        // One evaluation consumes every pending receipt for that connection and its original cycle.
        var pending = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.ReminderPendingId != null && x.ProviderConnectionId != null)
            .GroupBy(x => x.ProviderConnectionId!.Value)
            .Select(g => new { ConnectionId = g.Key, InitiatedAt = g.Min(x => x.InitiatedAt ?? x.StartedAt) })
            .ToListAsync(ct);
        foreach (var work in pending)
        {
            ct.ThrowIfCancellationRequested();
            try { await reminders.EvaluateAsync(work.ConnectionId, ct, work.InitiatedAt); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "AI reminder recovery deferred for connection {ConnectionId}", work.ConnectionId);
            }
        }

        await DeliverMissingNotificationsAsync(ct);
    }

    private async Task DeliverMissingNotificationsAsync(CancellationToken ct)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var admins = await db.Users.AsNoTracking()
            .Where(x => x.IsActive && x.Role == "admin")
            .Select(x => x.Id)
            .ToListAsync(ct);
        if (admins.Count == 0) return;

        var reminderEvents = await db.AiUsageReminderEvents.AsNoTracking()
            .Where(x => x.CreatedAt >= now.AddDays(-90))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Join(db.AiProviderConnections.AsNoTracking(), reminder => reminder.ConnectionId,
                connection => connection.Id, (reminder, connection) => new
                {
                    Reminder = reminder,
                    ConnectionName = connection.Name
                })
            .ToListAsync(ct);
        if (reminderEvents.Count == 0) return;

        var reminderIds = reminderEvents.Select(x => x.Reminder.Id).ToArray();
        var existing = await db.NotificationEvents.AsNoTracking()
            .Where(x => x.EventType == NotificationEventTypes.AiUsageLimitReminder &&
                        x.SourceObjectId != null && reminderIds.Contains(x.SourceObjectId.Value) &&
                        admins.Contains(x.UserId))
            .Select(x => new { x.UserId, ReminderId = x.SourceObjectId!.Value })
            .ToListAsync(ct);
        var delivered = existing.Select(x => (x.UserId, x.ReminderId)).ToHashSet();

        foreach (var item in reminderEvents)
        {
            foreach (var adminId in admins)
            {
                ct.ThrowIfCancellationRequested();
                if (delivered.Contains((adminId, item.Reminder.Id))) continue;
                try
                {
                    var draft = NotificationEventDrafts.AiUsageLimitReminder(
                        item.Reminder.Id, item.Reminder.ConnectionId, item.ConnectionName,
                        item.Reminder.Period, item.Reminder.CycleKey, item.Reminder.Level);
                    await notifications.TryEnqueueAsync(adminId, draft, ct);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger.LogWarning(error,
                        "AI usage reminder notification deferred for reminder {ReminderId}",
                        item.Reminder.Id);
                }
            }
        }
    }
}
