using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Ai;

/// <summary>Recover receipts committed before a restart, timeout or transient evaluation failure.</summary>
public sealed class AiUsageReminderJob(PimDbContext db, AiUsageLimitService reminders,
    ILogger<AiUsageReminderJob> logger)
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
    }
}
