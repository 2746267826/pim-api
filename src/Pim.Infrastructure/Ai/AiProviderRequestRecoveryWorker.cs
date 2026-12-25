using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Ai;

/// <summary>
/// Reclaims ordinary text and vision calls left in the durable queue by a process restart.
/// ASR and Batch have separate recovery state machines and are deliberately excluded here.
/// </summary>
public sealed class AiProviderRequestRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<AiProviderRequestRecoveryWorker> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunOnceSafelyAsync(stoppingToken);
        using var timer = new PeriodicTimer(PollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await RunOnceSafelyAsync(stoppingToken);
    }

    private async Task RunOnceSafelyAsync(CancellationToken ct)
    {
        try
        {
            await RecoverOnceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Application shutdown is expected while a queued request is waiting for capacity.
        }
        catch (Exception error)
        {
            logger.LogError(error, "普通Provider请求恢复 worker 执行失败");
        }
    }

    internal async Task RecoverOnceAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, Now, ct);
        var ids = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.Status == "queued" && x.ProviderConnectionId != null &&
                        (x.MetadataJson.Contains("sdk-text-v1") || x.MetadataJson.Contains("sdk-vision-v1")))
            .OrderBy(x => x.StartedAt).ThenBy(x => x.Id)
            .Take(50)
            .Select(x => x.Id)
            .ToListAsync(ct);
        if (ids.Count == 0) return;

        var calls = scope.ServiceProvider.GetRequiredService<AiTextCallService>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            await calls.RecoverQueuedAsync(id, ct);
        }
    }
}
