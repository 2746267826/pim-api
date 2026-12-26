using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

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
        var db = scope.ServiceProvider.GetService<PimDbContext>();
        if (db is null)
        {
            logger.LogError("普通Provider请求恢复 worker 缺少 PimDbContext 注册");
            return;
        }
        var now = Now;
        await AiCallRecovery.RecoverExpiredNormalProviderRequestsWithIdsAsync(db, now, ct, logger);
        await CleanupVisionRowsAsync(
            await AiCallRecovery.ReadVisionPreparationCleanupCandidatesAsync(db, 50, ct));

        // Source and purpose exclusions are pushed into SQL by the helper. The helper then
        // advances through ordered pages instead of repeatedly filtering only the first 200
        // rows in memory, so unrelated formats cannot starve ordinary text and vision calls.
        var candidates = await AiCallRecovery.ReadQueuedGenericCandidatesAsync(db, 50, ct, now);
        if (candidates.Count > 0)
        {
            var calls = scope.ServiceProvider.GetService<AiTextCallService>();
            if (calls is null)
            {
                logger.LogError("普通Provider请求恢复 worker 缺少 AiTextCallService 注册");
                return;
            }
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (AiCallRecovery.IsNormalTextOrVision(candidate))
                        await calls.RecoverQueuedAsync(candidate.Id, ct);
                    else
                        await calls.CloseMalformedQueuedAsync(candidate.Id, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    logger.LogWarning(error, "普通Provider请求恢复单条记录失败 {RequestLogId}", candidate.Id);
                }
            }
        }

        // Re-read cleanup candidates after queued rows are closed. A malformed vision
        // request can become cleanup-eligible during this pass and should not wait for
        // another worker interval before its saved remote materials are reclaimed.
        if (candidates.Count > 0)
            await CleanupVisionRowsAsync(
                await AiCallRecovery.ReadVisionPreparationCleanupCandidatesAsync(db, 50, ct));

        async Task CleanupVisionRowsAsync(IReadOnlyList<AiRequestLogEntity> cleanupRows)
        {
            if (cleanupRows.Count == 0) return;
            var materials = scope.ServiceProvider.GetService<AiVisionMaterialService>();
            if (materials is null)
            {
                logger.LogError("普通Provider请求恢复 worker 缺少 AiVisionMaterialService 注册");
                return;
            }
            foreach (var cleanup in cleanupRows)
            {
                try
                {
                    await materials.CleanupUnsentForOwnerAsync(cleanup.UserId!.Value, cleanup.Id, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    logger.LogWarning(error, "普通Provider请求恢复 worker 清理视觉材料失败 {RequestLogId}", cleanup.Id);
                }
            }
        }
    }
}
