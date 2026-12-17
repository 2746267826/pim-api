using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

public sealed class RestoredReminderDeliveryJob(PimDbContext db, TimeProvider clock)
{
    internal const string RecurringId = "calendar-restored-reminders";
    private const int BatchSize = 100;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var processed = 0;
        int batch;
        do
        {
            batch = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                token => RecordDueBatchAsync(now, token), ct);
            processed += batch;
        } while (batch == BatchSize);
        return processed;
    }

    private async Task<int> RecordDueBatchAsync(DateTimeOffset now, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var due = await db.Set<ReminderEntity>().FromSqlInterpolated($"""
            SELECT * FROM reminders
            WHERE restore_delivery_state = 'Pending'
                AND deleted_at IS NULL AND status IN ('Open', 'Snoozed') AND scheduled_at <= {now}
            ORDER BY scheduled_at, id
            LIMIT {BatchSize}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);

        // Commit the existing Created log and the consumed schedule together. A retry
        // sees either Pending with no entries, or Recorded with all channel entries.
        var deliveries = db.Set<ReminderDeliveryEntity>();
        foreach (var reminder in due)
        {
            var payload = ReminderService.BuildPayload(reminder);
            var channels = ReminderService.NormalizeChannels(ReminderService.ReadChannels(reminder.ChannelsJson))
                .Where(channel => channel.Length <= ReminderDeliveryEntity.ChannelMaxLength)
                .DefaultIfEmpty("Web");
            foreach (var channel in channels)
                deliveries.Add(ReminderService.CreateDelivery(reminder, payload, channel, "Created", now));
            reminder.RestoreDeliveryState = RestoredReminderDeliveryState.Recorded;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return due.Count;
    }
}
