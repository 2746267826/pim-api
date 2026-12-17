using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Periodically folds expired native-note MCP replay responses. Completion already folds in the
/// same transaction as the write, but an owner that never sends another MCP request would
/// otherwise keep an expired response body forever. This hosted service is the production
/// entry point for that idle-owner path.
///
/// <para>
/// The sweep selects owners with an expired retained response body or a durable pending
/// level-1 usage publication. Pending, failed and unknown identities are never selected for
/// folding. Each owner is folded through
/// <see cref="INoteMcpOperationLedger.PurgeResponsesAsync"/>, which reuses the same per-owner
/// PostgreSQL advisory transaction lock and conditional update as the completion path. Multiple
/// API instances may run a sweep concurrently; the loser observes zero foldable rows after the
/// winner commits. A failed fold or usage publication is counted and retried on the next interval
/// without blocking other owners; a successful publication clears the durable marker.
/// </para>
/// </summary>
public sealed class NoteMcpOperationRetentionSweeper(
    IServiceScopeFactory scopeFactory,
    ILogger<NoteMcpOperationRetentionSweeper> logger,
    TimeProvider? clock = null) : BackgroundService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);
    internal const int OwnerBatchSize = 250;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let host startup and migrations settle before the first database read.
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning(error,
                    "Native-note MCP retention sweep iteration failed");
            }

            try { await Task.Delay(SweepInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Runs one bounded sweep. Tests and the hosted loop both use this entry point.</summary>
    public async Task<NoteMcpOperationRetentionSweepResult> SweepOnceAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var ledger = scope.ServiceProvider.GetRequiredService<INoteMcpOperationLedger>();
        var now = _clock.GetUtcNow();
        var owners = await ledger.FindOwnersNeedingMaintenanceAsync(now, OwnerBatchSize, ct);

        long folded = 0;
        var failedOwners = 0;
        foreach (var owner in owners)
        {
            try
            {
                var result = await ledger.PurgeResponsesAsync(owner, now, ct);
                folded += result.FoldedResponses;
                // The fold committed above; re-read the committed retained count so this
                // instance's level-1 gauge follows the fold even when the account stays idle.
                if (!await NoteMcpOperationUsagePublisher.PublishRetainedAsync(
                        ledger, owner, logger))
                    failedOwners++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                failedOwners++;
                logger.LogWarning(error,
                    "Failed to fold/publish native-note MCP retention state for owner {Owner}",
                    owner);
            }
        }

        if (owners.Count > 0)
        {
            logger.LogInformation(
                "Native-note MCP retention sweep scanned {Owners} owner(s), folded {Folded} expired response(s), failed {Failed} owner(s)",
                owners.Count, folded, failedOwners);
        }

        return new NoteMcpOperationRetentionSweepResult(owners.Count, folded, failedOwners);
    }
}

public sealed record NoteMcpOperationRetentionSweepResult(
    int OwnersScanned,
    long FoldedResponses,
    int FailedOwners);
