using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Pim.Module.Mobile.Entities;

namespace Pim.Module.Mobile.Diagnostics;

public sealed class DiagnosticRetentionJob(PimDbContext db, TimeProvider timeProvider)
{
    public Task<int> RunAsync(CancellationToken ct = default)
    {
        var cutoff = timeProvider.GetUtcNow().AddDays(-90);
        return db.Set<DiagnosticEventEntity>()
            .Where(item => item.ReceivedAtUtc < cutoff).ExecuteDeleteAsync(ct);
    }
}
