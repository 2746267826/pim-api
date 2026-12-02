using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Metrics;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Publishes the committed native-note MCP retained-response usage to the existing per-owner
/// Prometheus gauge. The ledger holds the per-owner PostgreSQL advisory transaction lock while
/// the committed count is re-read and the gauge is set, so a completion/fold on another API
/// instance cannot commit in the middle of publication. A later fold therefore publishes after
/// the earlier write; an earlier write whose publish runs later re-reads the folded count instead
/// of overwriting it with its older sample. A failed publish is best effort, leaves the previous
/// committed sample in place, and never changes the already-committed MCP operation.
/// </summary>
internal static class NoteMcpOperationUsagePublisher
{
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(2);

    public static async Task PublishRetainedAsync(INoteMcpOperationLedger ledger, Guid owner,
        ILogger? logger)
    {
        using var timeout = new CancellationTokenSource(PublishTimeout);
        try
        {
            await using var snapshot =
                await ledger.BeginRetainedUsageSnapshotAsync(owner, timeout.Token);
            PimMetrics.NativeNoteMcpRetainedResponses.WithLabels(owner.ToString("D"))
                .Set(snapshot.RetainedResponses);
        }
        catch (OperationCanceledException)
        {
            // The bounded lock/read did not finish. Leave the last committed gauge value;
            // the next completed write or fold will publish again.
        }
        catch (Exception error)
        {
            logger?.LogWarning(error,
                "Failed to publish native-note MCP retained usage for owner {Owner}; " +
                "keeping the last committed gauge value", owner);
        }
    }
}
