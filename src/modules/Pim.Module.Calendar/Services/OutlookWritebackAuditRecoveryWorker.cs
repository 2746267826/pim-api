using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Pim.Module.Calendar.Services;

/// <summary>Retries completed writeback success audits after transient audit-store failures.</summary>
public sealed class OutlookWritebackAuditRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<OutlookWritebackAuditRecoveryWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RepairOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning(
                    "Outlook writeback success audit recovery failed with {FailureType}",
                    error.GetType().Name);
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public async Task<int> RepairOnceAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var writeService = scope.ServiceProvider.GetRequiredService<OutlookEventWriteService>();
        return await writeService.RepairPendingSuccessAuditsAsync(ct);
    }
}
