using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Metrics;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Publishes the committed native-note MCP retained-response usage to the existing per-owner
/// Prometheus gauge. The count is re-read from PostgreSQL after taking a per-owner publish gate,
/// so a completion that committed before a later fold cannot overwrite the newer count with its
/// older result; a concurrent sweep on the losing instance also re-reads after the winner's fold.
/// A failed publish is best effort, leaves the previous committed sample in place, and never
/// changes the already-committed MCP operation.
/// </summary>
internal static class NoteMcpOperationUsagePublisher
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(2);

    public static async Task PublishRetainedAsync(INoteMcpOperationLedger ledger, Guid owner,
        ILogger? logger)
    {
        var gate = Gates[(uint)owner.GetHashCode() % (uint)Gates.Length];
        using var timeout = new CancellationTokenSource(PublishTimeout);
        var acquired = false;
        try
        {
            await gate.WaitAsync(timeout.Token);
            acquired = true;
            long count;
            try
            {
                count = await ledger.CountRetainedResponsesAsync(owner, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // The bounded re-read did not finish. Leave the last committed gauge value;
                // the next completed write or fold will publish again.
                return;
            }
            catch (Exception error)
            {
                logger?.LogWarning(error,
                    "Failed to re-read native-note MCP retained usage for owner {Owner}; " +
                    "keeping the last committed gauge value", owner);
                return;
            }

            PimMetrics.NativeNoteMcpRetainedResponses.WithLabels(owner.ToString("D")).Set(count);
        }
        catch (OperationCanceledException)
        {
            // Waiting for another publish exceeded the best-effort window.
        }
        catch (Exception error)
        {
            logger?.LogWarning(error,
                "Failed to publish native-note MCP retained usage for owner {Owner}", owner);
        }
        finally
        {
            if (acquired) gate.Release();
        }
    }
}
