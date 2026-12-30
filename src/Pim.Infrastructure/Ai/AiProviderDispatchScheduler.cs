using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

public static class AiProviderDispatchKinds
{
    public const string Standard = "standard";
    public const string Batch = "batch";

    public static bool IsKnown(string value) => value is Standard or Batch;
}

public sealed record AiProviderDispatchLease(Guid Id, Guid ConnectionId, string Kind,
    Guid SchedulingRevision);

/// <summary>
/// Durable provider admission. The queue and active leases live in PostgreSQL so separate API
/// processes make one decision. A lease is an admission record only. It never authorizes a
/// second send after an unknown outcome.
/// </summary>
public sealed class AiProviderDispatchScheduler(
    DbContextOptions<PimDbContext> options,
    ICurrentUserService currentUser,
    TimeProvider? clock = null)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private const int MaxLeaseSeconds = 3600;
    private const long LockSalt = 0x4730365F53434844L; // "G06_SCHD"

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<AiProviderDispatchLease> AcquireAsync(Guid connectionId, Guid? requestLogId,
        string requestKey, string dispatchGroup, string kind, TimeSpan leaseDuration,
        CancellationToken ct = default, bool cancelQueuedOnCancellation = true,
        bool holdUntilReleased = false)
    {
        if (connectionId == Guid.Empty) throw new ArgumentException("Provider connection is required", nameof(connectionId));
        if (string.IsNullOrWhiteSpace(requestKey) || requestKey.Trim().Length > 200)
            throw new ArgumentException("Request key is required and must be at most 200 characters", nameof(requestKey));
        if (string.IsNullOrWhiteSpace(dispatchGroup) || dispatchGroup.Trim().Length > 200)
            throw new ArgumentException("Dispatch group is required and must be at most 200 characters", nameof(dispatchGroup));
        if (!AiProviderDispatchKinds.IsKnown(kind)) throw new ArgumentException("Unknown dispatch kind", nameof(kind));
        if (holdUntilReleased && kind != AiProviderDispatchKinds.Batch)
            throw new ArgumentException("Only Batch leases may be held until an explicit release", nameof(holdUntilReleased));
        if (leaseDuration <= TimeSpan.Zero || leaseDuration > TimeSpan.FromSeconds(MaxLeaseSeconds))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        var key = requestKey.Trim();
        var group = dispatchGroup.Trim();
        // A persistent Batch job occupies one Batch slot until its provider lifecycle reaches a
        // terminal state. Zero means no scheduler expiry. The requested duration is still
        // validated so callers cannot accidentally pass an unbounded or nonsensical budget.
        var seconds = holdUntilReleased ? 0 : Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));
        try
        {
            await WithDbAsync(async db =>
            {
                await AdvisoryLock.RunAsync(db, LockKey(connectionId), async () =>
                {
                    var connection = await db.AiProviderConnections.SingleOrDefaultAsync(x => x.Id == connectionId, ct)
                        ?? throw new DomainException(40401, "AI服务连接不存在");
                    var existing = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(
                        x => x.ConnectionId == connectionId && x.RequestKey == key, ct);
                    if (existing is not null)
                    {
                        if (existing.Kind != kind || existing.RequestLogId != requestLogId ||
                            !string.Equals(existing.DispatchGroup, group, StringComparison.Ordinal))
                            throw new DomainException(40901, "请求标识已绑定其他Provider调度意图，请先核对原调用记录");
                        if (existing.Status is "unknown" or "released" or "cancelled")
                            throw new DomainException(40901, "本次请求已有终结调度记录，请先核对原调用结果");
                        return false;
                    }

                    db.AiProviderDispatchLeases.Add(new AiProviderDispatchLeaseEntity
                    {
                        ConnectionId = connectionId, RequestLogId = requestLogId, RequestKey = key,
                        DispatchGroup = group, Kind = kind, SchedulingRevision = connection.SchedulingRevision,
                        LeaseDurationSeconds = seconds, CreatedAt = Now
                    });
                    await db.SaveChangesAsync(ct);
                    return true;
                }, ct);
            }, ct);

            while (true)
            {
                var claimed = await WithDbAsync(db => ClaimAsync(db, connectionId, key, kind, ct), ct);
                if (claimed is not null) return claimed;
                await Task.Delay(PollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (cancelQueuedOnCancellation) await CancelQueuedAsync(connectionId, key);
            throw;
        }
    }

    /// <summary>
    /// Releases a queued or running lease. A no-expiry Batch lease in the unknown state can
    /// be released after explicit reconciliation. Other unknown, released, and cancelled rows
    /// remain idempotent no-ops, and an unknown request key stays blocked from replay.
    /// </summary>
    public Task ReleaseAsync(AiProviderDispatchLease lease, CancellationToken ct = default) =>
        WithDbAsync(async db =>
        {
            await AdvisoryLock.RunAsync(db, LockKey(lease.ConnectionId), async () =>
            {
                var row = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(x => x.Id == lease.Id, ct);
                if (row is null || !CanRelease(row)) return false;
                row.Status = "released";
                row.ReleasedAt = Now;
                await db.SaveChangesAsync(ct);
                return true;
            }, ct);
        }, ct);

    /// <summary>
    /// Releases a durable lease by its deterministic parent-job key. Missing, already released,
    /// or cancelled rows are successful no-ops so terminal cleanup can be replayed. A no-expiry
    /// Batch lease in the unknown state is released only by this explicit reconciliation path.
    /// </summary>
    public Task ReleaseAsync(Guid connectionId, string requestKey, string kind,
        CancellationToken ct = default) =>
        WithDbAsync(async db =>
        {
            await AdvisoryLock.RunAsync(db, LockKey(connectionId), async () =>
            {
                var row = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(
                    x => x.ConnectionId == connectionId && x.RequestKey == requestKey, ct);
                if (row is null || row.Kind != kind || !CanRelease(row)) return false;
                row.Status = "released";
                row.ReleasedAt = Now;
                await db.SaveChangesAsync(ct);
                return true;
            }, ct);
        }, ct);

    /// <summary>
    /// Records an unverified provider outcome without making the request key eligible for
    /// acquisition again. Standard leases free capacity. No-expiry Batch leases keep capacity
    /// reserved until an explicit reconciliation proves the provider work is terminal.
    /// </summary>
    public Task MarkUnknownAsync(Guid connectionId, string requestKey, string kind,
        CancellationToken ct = default) =>
        WithDbAsync(async db =>
        {
            await AdvisoryLock.RunAsync(db, LockKey(connectionId), async () =>
            {
                var row = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(
                    x => x.ConnectionId == connectionId && x.RequestKey == requestKey, ct);
                if (row is null || row.Kind != kind || row.Status is "released" or "cancelled" or "unknown")
                    return false;
                row.Status = "unknown";
                row.ReleasedAt = Now;
                await db.SaveChangesAsync(ct);
                return true;
            }, ct);
        }, ct);

    private async Task<AiProviderDispatchLease?> ClaimAsync(PimDbContext db, Guid connectionId,
        string requestKey, string kind, CancellationToken ct)
    {
        return await AdvisoryLock.RunAsync(db, LockKey(connectionId), async () =>
        {
            var connection = await db.AiProviderConnections.SingleOrDefaultAsync(x => x.Id == connectionId, ct)
                ?? throw new DomainException(40401, "AI服务连接不存在");
            var now = Now;
            var expired = await db.AiProviderDispatchLeases
                .Where(x => x.ConnectionId == connectionId && x.Kind == kind && x.Status == "running" &&
                            x.LeaseExpiresAt != null && x.LeaseExpiresAt < now)
                .ToListAsync(ct);
            foreach (var row in expired)
            {
                row.Status = "unknown";
                row.ReleasedAt = now;
                if (row.RequestLogId is { } logId)
                {
                    var log = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId, ct);
                    if (log is { Status: "running" or "queued" } &&
                        AiCallRecovery.IsStandardTextOrVision(log))
                    {
                        log.Status = "incomplete";
                        log.ErrorCode = "outcome_unknown";
                        log.ErrorMessage = "请求执行期限已过，结果未确认；请先核对记录，重新调用会产生新的请求。";
                        log.FinishedAt = now;
                    }
                }
            }

            var own = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(
                x => x.ConnectionId == connectionId && x.RequestKey == requestKey, ct);
            if (own is null) throw new DomainException(40401, "调度请求不存在");
            if (own.Status == "running")
                return ToLease(own);
            if (own.Status != "queued")
                throw new DomainException(40901, "调度请求已终结，请先核对原Provider结果");

            var limit = kind == AiProviderDispatchKinds.Batch
                ? connection.BatchConcurrencyLimit : connection.StandardConcurrencyLimit;
            if (limit <= 0) throw new DomainException(50001, "Provider并发配置无效");
            var running = await db.AiProviderDispatchLeases.CountAsync(x =>
                x.ConnectionId == connectionId && x.Kind == kind &&
                (x.Status == "running" ||
                 kind == AiProviderDispatchKinds.Batch && x.LeaseDurationSeconds == 0 && x.Status == "unknown"), ct);
            var available = limit - running;
            if (available <= 0)
            {
                if (expired.Count > 0) await db.SaveChangesAsync(ct);
                return null;
            }

            var queued = await db.AiProviderDispatchLeases
                .Where(x => x.ConnectionId == connectionId && x.Kind == kind && x.Status == "queued")
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
            foreach (var candidate in FairSelection(queued, connection.LastDispatchGroup, available))
            {
                candidate.Status = "running";
                candidate.StartedAt = now;
                candidate.LeaseExpiresAt = candidate.LeaseDurationSeconds > 0
                    ? now.AddSeconds(candidate.LeaseDurationSeconds)
                    : null;
                connection.LastDispatchGroup = candidate.DispatchGroup;
            }
            await db.SaveChangesAsync(ct);
            own = queued.SingleOrDefault(x => x.Id == own.Id);
            return own?.Status == "running" ? ToLease(own) : null;
        }, ct);
    }

    internal async Task CancelQueuedAsync(Guid connectionId, string requestKey)
    {
        try
        {
            await WithDbAsync(async db =>
            {
                await AdvisoryLock.RunAsync(db, LockKey(connectionId), async () =>
                {
                    var row = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(
                        x => x.ConnectionId == connectionId && x.RequestKey == requestKey, CancellationToken.None);
                    if (row is null || row.Status is not ("queued" or "running")) return false;
                    if (row.RequestLogId is { } logId)
                    {
                        var log = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId);
                        // Cancellation during admission can race the transition queued ->
                        // running. A running lease is safe to cancel only while its request
                        // is still queued, because no provider dispatch has started yet.
                        if (log is { Status: "queued" })
                        {
                            row.Status = "cancelled";
                            row.ReleasedAt = Now;
                            log.Status = "cancelled";
                            log.ErrorCode = "cancelled";
                            log.ErrorMessage = "调用在获得Provider额度前被取消，模型请求尚未发送";
                            log.FinishedAt = Now;
                        }
                        else return false;
                    }
                    else
                    {
                        row.Status = "cancelled";
                        row.ReleasedAt = Now;
                    }
                    await db.SaveChangesAsync();
                    return true;
                }, CancellationToken.None);
            }, CancellationToken.None);
        }
        catch
        {
            // Cancellation already belongs to the caller. A failed cleanup cannot authorize
            // another send, and the durable row remains queued for explicit reconciliation.
        }
    }

    private static bool CanRelease(AiProviderDispatchLeaseEntity row) =>
        row.Status is "queued" or "running" ||
        row.Kind == AiProviderDispatchKinds.Batch && row.LeaseDurationSeconds == 0 && row.Status == "unknown";

    private static IEnumerable<AiProviderDispatchLeaseEntity> FairSelection(
        IReadOnlyList<AiProviderDispatchLeaseEntity> queued, string? lastGroup, int take)
    {
        var groups = queued.GroupBy(x => x.DispatchGroup, StringComparer.Ordinal)
            .Select(x => new QueueGroup(x.Key, new Queue<AiProviderDispatchLeaseEntity>(x)))
            .ToList();
        if (groups.Count == 0) yield break;
        var index = lastGroup is null ? 0 : groups.FindIndex(x => x.Name == lastGroup) + 1;
        if (index <= 0) index = 0;
        for (var count = 0; count < take && groups.Count > 0; count++)
        {
            if (index >= groups.Count) index = 0;
            var group = groups[index];
            yield return group.Items.Dequeue();
            if (group.Items.Count == 0) groups.RemoveAt(index);
            else index++;
        }
    }

    private sealed record QueueGroup(string Name, Queue<AiProviderDispatchLeaseEntity> Items);

    private static AiProviderDispatchLease ToLease(AiProviderDispatchLeaseEntity row) =>
        new(row.Id, row.ConnectionId, row.Kind, row.SchedulingRevision);

    private async Task<T> WithDbAsync<T>(Func<PimDbContext, Task<T>> operation, CancellationToken ct)
    {
        await using var db = new PimDbContext(options, currentUser);
        return await operation(db);
    }

    private async Task WithDbAsync(Func<PimDbContext, Task> operation, CancellationToken ct)
    {
        await using var db = new PimDbContext(options, currentUser);
        await operation(db);
    }

    private static long LockKey(Guid connectionId)
    {
        var bytes = connectionId.ToByteArray();
        return BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8) ^ LockSalt;
    }
}
