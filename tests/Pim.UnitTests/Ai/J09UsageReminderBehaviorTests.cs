using Pim.Core.Ai;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Ai;

public sealed class J09UsageReminderBehaviorTests(J09UsageReminderFixture host, ITestOutputHelper output)
    : IClassFixture<J09UsageReminderFixture>
{
    [Theory]
    [InlineData(100, 7, "tokens")]
    [InlineData(79, 10, "cost-CNY")]
    public async Task DirectHitCreatesOnlyOneReachedReminderForTheTriggeringMetric(
        int tokens, int amount, string expectedMetric)
    {
        var rule = await host.CreateRuleAsync();
        await host.RecordAsync(rule.ConnectionId, tokens, amount);

        var reminder = Assert.Single(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal(AiUsageLimitLevels.Reached, reminder.Level);
        Assert.Equal(expectedMetric, Assert.Single(reminder.Metrics));
        Assert.Equal((long)tokens, reminder.Snapshot.TotalTokens);
        Assert.Equal((decimal)amount, reminder.Snapshot.EstimatedCost);
    }

    [Fact]
    public async Task BothMetricsBelowWarningProduceNoReminder()
    {
        var rule = await host.CreateRuleAsync();
        await host.RecordAsync(rule.ConnectionId, 79, 7.99m);

        var usage = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal(AiUsageLimitStatuses.Normal, usage.TokenStatus);
        Assert.Equal(AiUsageLimitStatuses.Normal, usage.CostStatus);
        Assert.Empty(await host.RemindersAsync(rule.ConnectionId));
    }

    [Theory]
    [InlineData(80, 0, 0, 8, AiUsageLimitLevels.Warning, "tokens")]
    [InlineData(0, 10, 100, 0, AiUsageLimitLevels.Reached, "cost-CNY")]
    public async Task LaterMetricAtSameTierUpdatesTheReadReminderWithoutRenotifying(
        int firstTokens, int firstAmount, int nextTokens, int nextAmount, string level, string firstMetric)
    {
        var rule = await host.CreateRuleAsync();
        await host.RecordAsync(rule.ConnectionId, firstTokens, firstAmount);
        var original = Assert.Single(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal(level, original.Level);
        Assert.Equal(firstMetric, Assert.Single(original.Metrics));
        Assert.False(original.Read);
        Assert.True(await host.MarkReadAsync(original.Id));

        await host.RecordAsync(rule.ConnectionId, nextTokens, nextAmount);
        var usage = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal(2, usage.RequestCount);
        Assert.Equal((long)(firstTokens + nextTokens), usage.TotalTokens);
        Assert.Equal((decimal)(firstAmount + nextAmount), usage.EstimatedCost);
        var merged = Assert.Single(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal(original.Id, merged.Id);
        Assert.Equal(rule.ConnectionId, merged.ConnectionId);
        Assert.Equal(original.CycleKey, merged.CycleKey);
        Assert.Equal(level, merged.Level);
        Assert.Equal(new[] { "cost-CNY", "tokens" }, merged.Metrics.OrderBy(x => x));
        Assert.Equal(usage.TotalTokens, merged.Snapshot.TotalTokens);
        Assert.Equal(usage.EstimatedCost, merged.Snapshot.EstimatedCost);
        Assert.True(merged.Read);
        Assert.Empty(await host.RemindersAsync(rule.ConnectionId, unreadOnly: true));
        Assert.Equal(original.Id, Assert.Single(await host.RemindersAsync(rule.ConnectionId)).Id);
    }

    [Theory]
    [InlineData(null, 0, 1)]
    [InlineData(0, 1, 0)]
    public async Task ZeroReportedTokensPreserveMissingOrExplicitZeroEstimate(
        int? estimate, int known, int unknown)
    {
        var rule = await host.CreateRuleAsync();
        await host.RecordAsync(rule.ConnectionId, 0, estimate);

        var usage = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal(0L, usage.TotalTokens);
        Assert.Equal(1, usage.TokenReportedRequestCount);
        Assert.Equal((decimal?)estimate, usage.EstimatedCost);
        Assert.Equal(known, usage.CostKnownRequestCount);
        Assert.Equal(unknown, usage.CostUnknownRequestCount);
        Assert.Empty(await host.RemindersAsync(rule.ConnectionId));
    }

    [Fact]
    public async Task KnownSubtotalTriggersCostReminderWithIncompleteCoverage()
    {
        var rule = await host.CreateRuleAsync();
        await host.RecordAsync(rule.ConnectionId, null, null);
        await host.RecordAsync(rule.ConnectionId, 0, 0m);
        await host.RecordAsync(rule.ConnectionId, 2, 3.25m);
        await host.RecordAsync(rule.ConnectionId, 3, 6.75m);

        var usage = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal(4, usage.RequestCount);
        Assert.Equal(3, usage.CostKnownRequestCount);
        Assert.Equal(1, usage.CostUnknownRequestCount);
        Assert.Equal(10m, usage.EstimatedCost);
        var reminder = Assert.Single(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal(AiUsageLimitLevels.Reached, reminder.Level);
        Assert.Equal("cost-CNY", Assert.Single(reminder.Metrics));
        Assert.Equal(10m, reminder.Snapshot.EstimatedCost);
        Assert.Equal(1, reminder.Snapshot.CostUnknownRequestCount);
    }

    [Fact]
    public async Task SelectedCurrencySumsOnlyMatchingRecordedEstimates()
    {
        var rule = await host.CreateRuleAsync();
        await host.RecordAsync(rule.ConnectionId, 0, 1.25m, "CNY");
        await host.RecordAsync(rule.ConnectionId, 0, 2.50m, "CNY");
        await host.RecordAsync(rule.ConnectionId, 0, 6.25m, "USD");
        await host.RecordAsync(rule.ConnectionId, 0, 99m, null);

        var cny = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal("CNY", cny.Currency);
        Assert.Equal(3.75m, cny.EstimatedCost);
        Assert.Equal(2, cny.CostKnownRequestCount);

        await host.SaveRuleAsync(rule, "USD");
        var usd = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal(cny.CycleKey, usd.CycleKey);
        Assert.Equal("USD", usd.Currency);
        Assert.Equal(6.25m, usd.EstimatedCost);
        Assert.Equal(1, usd.CostKnownRequestCount);
        Assert.Empty(await host.RemindersAsync(rule.ConnectionId));
    }

    [Theory]
    [InlineData(100, 7, "tokens", "00000000-0000-4000-8000-000000000101")]
    [InlineData(79, 10, "cost-CNY", "00000000-0000-4000-8000-000000000102")]
    public async Task QueuedTranscriptionWaitsAtLimitAndAutomaticallyResumesOnce(
        int tokens, int amount, string reachedMetric, string clientRequestId)
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync();
        var queued = await host.QueueTranscriptionAsync(rule.ConnectionId, Guid.Parse(clientRequestId));
        Assert.Equal(AiAsrJobStatus.Queued, queued.Status);
        await host.RecordAsync(rule.ConnectionId, tokens, amount);
        var reached = Assert.Single(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal(AiUsageLimitLevels.Reached, reached.Level);
        Assert.Equal(reachedMetric, Assert.Single(reached.Metrics));

        Assert.Equal(1, await host.DeliverAsync());
        var blocked = await ReadSameJobAsync(queued);
        Assert.Equal((AiAsrJobStatus.Blocked, "usage_limit_reached", false),
            (blocked.Status, blocked.ErrorCode, blocked.Diagnostics.ProviderAttempted));
        Assert.Null(blocked.ResponseText);
        Assert.Null(blocked.FinishedAt);
        Assert.Equal("因单项额度已达上限，本任务未发送；调整上限或进入新周期后自动继续",
            blocked.ErrorMessage);
        Assert.Equal(calls, host.ProviderCalls);
        await ReportReadbackAsync(tokens, amount, reached, blocked, host.ProviderCalls - calls);

        if (reachedMetric == "cost-CNY")
        {
            var cycle = await host.UsageAsync(rule.ConnectionId);
            // The Shanghai calendar boundary is 16:00 UTC on the previous UTC date.
            Assert.Equal(16, cycle.EndsAt.UtcDateTime.Hour);
            host.SetTime(cycle.EndsAt.AddSeconds(-1));
            await host.ScanAsync();
            Assert.Equal(0, await host.DeliverAsync());
            host.SetTime(cycle.EndsAt);
            Assert.NotEqual(cycle.CycleKey, (await host.UsageAsync(rule.ConnectionId)).CycleKey);
        }
        else
        {
            await host.ScanAsync();
            Assert.Equal(0, await host.DeliverAsync());
            await host.SaveRuleAsync(rule, "CNY", tokenLimit: 101);
        }

        Assert.Equal(calls, host.ProviderCalls);
        await host.ScanAsync();
        await host.ScanAsync();
        Assert.Equal(2, await host.DeliverAsync());
        var resumed = await ReadSameJobAsync(queued);
        AssertSucceeded(resumed);
        Assert.Equal(calls + 1, host.ProviderCalls);
        await ReportReadbackAsync(tokens, amount, reached, resumed, host.ProviderCalls - calls);
        Assert.Equal(reached.Id, Assert.Single(await host.RemindersAsync(rule.ConnectionId)).Id);
        await host.ScanAsync();
        Assert.Equal(0, await host.DeliverAsync());
    }

    [Fact]
    public async Task QueuedTranscriptionBelowBothLimitsCompletesNormally()
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync();
        var queued = await host.QueueTranscriptionAsync(rule.ConnectionId,
            Guid.Parse("00000000-0000-4000-8000-000000000103"));
        Assert.Equal(AiAsrJobStatus.Queued, queued.Status);
        await host.RecordAsync(rule.ConnectionId, 79, 7m);
        Assert.Empty(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal(1, await host.DeliverAsync());
        var result = await ReadSameJobAsync(queued);
        AssertSucceeded(result);
        Assert.Equal(calls + 1, host.ProviderCalls);
        await ReportReadbackAsync(79, 7, null, result, host.ProviderCalls - calls);
    }

    [Theory]
    [InlineData(false, "00000000-0000-4000-8000-000000000104")]
    [InlineData(true, "00000000-0000-4000-8000-000000000105")]
    public async Task FirstExternalSendOwnsUsageEvenWhenReceiptArrivesInAnotherMonth(
        bool lateReceipt, string clientRequestId)
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync(costLimit: null);
        var oldMonth = await host.UsageAsync(rule.ConnectionId);
        var queuedAt = oldMonth.EndsAt.AddSeconds(-1);
        host.SetTime(queuedAt);
        var a = await host.QueueTranscriptionAsync(rule.ConnectionId, Guid.Parse(clientRequestId));
        await host.RecordAsync(rule.ConnectionId, 100, null);
        var oldReminder = Assert.Single(await host.RemindersAsync(rule.ConnectionId));
        Assert.Equal((oldMonth.CycleKey, "reached", "tokens"),
            (oldReminder.CycleKey, oldReminder.Level, Assert.Single(oldReminder.Metrics)));
        await host.DeliverAsync();
        var blocked = await ReadSameJobAsync(a);
        Assert.Equal((AiAsrJobStatus.Blocked, "usage_limit_reached", false),
            (blocked.Status, blocked.ErrorCode, blocked.Diagnostics.ProviderAttempted));
        Assert.Equal(calls, host.ProviderCalls);
        var unsentAt = (await host.DetailAsync(a.LogId)).InitiatedAt;

        var readyAt = oldMonth.EndsAt;
        host.SetTime(readyAt);
        var sendMonth = await host.UsageAsync(rule.ConnectionId);
        Assert.Equal(16, readyAt.UtcDateTime.Hour);
        Assert.Equal(readyAt, sendMonth.StartsAt);
        await host.ScanAsync();
        var sentAt = readyAt.AddSeconds(3);
        host.SetNextTransportTime(sentAt);
        var reply = host.HoldNextReply(totalTokens: 100);
        var delivery = host.DeliverAsync();
        AiRequestLogDetailDto inFlight;
        try
        {
            await reply.WaitUntilSentAsync();
            inFlight = await host.DetailAsync(a.LogId);
            host.SetTime(lateReceipt ? sendMonth.EndsAt : sentAt.AddSeconds(1));
        }
        finally
        {
            reply.Release();
            await delivery;
        }
        var completed = await ReadSameJobAsync(a);
        AssertSucceeded(completed);
        Assert.Equal(calls + 1, host.ProviderCalls);
        var audit = await host.DetailAsync(a.LogId);
        Assert.Equal(100, audit.Usage.TotalTokens);
        var oldUsage = await host.UsageAsync(rule.ConnectionId, oldMonth.CycleKey);
        var sendUsage = await host.UsageAsync(rule.ConnectionId, sendMonth.CycleKey);
        var receiptUsage = await host.UsageAsync(rule.ConnectionId);

        // Exercise real admission while the clock still shows the receipt period.
        var next = await host.QueueTranscriptionAsync(rule.ConnectionId);
        await host.DeliverAsync();
        var nextResult = await ReadSameJobAsync(next);
        var nextCalls = host.ProviderCalls - calls - 1;
        if (nextResult.Status == AiAsrJobStatus.Blocked)
            await host.CancelJobAsync(next.ClientRequestId);

        await J09UsageReminderFixture.ReportAsync(output, new { scenario = "first-send-period", lateReceipt, a.ClientRequestId, a.LogId,
            queuedAt, a.AcceptedAt, beforeFirstSend = unsentAt, claimedAt = inFlight.StartedAt,
            sentAt, markerAt = inFlight.InitiatedAt, audit.InitiatedAt,
            audit.FinishedAt, audit.Usage.TotalTokens, oldMonth = oldUsage.CycleKey, oldTokens = oldUsage.TotalTokens,
            sendMonth = sendUsage.CycleKey, sendTokens = sendUsage.TotalTokens,
            receiptMonth = receiptUsage.CycleKey, receiptTokens = receiptUsage.TotalTokens,
            nextTask = next.ClientRequestId, nextLog = next.LogId, nextStatus = nextResult.Status.ToString(),
            nextResult.ErrorCode, nextResult.Diagnostics.ProviderAttempted, nextCalls },
            lateReceipt ? "LATE_RECEIPT" : "FIRST_SEND_MONTH");

        Assert.Equal((100L, 100L), (oldUsage.TotalTokens, sendUsage.TotalTokens));
        Assert.Null(unsentAt);
        Assert.Equal(AiRequestStatus.Running, inFlight.Status);
        Assert.Null(inFlight.Usage.TotalTokens);
        Assert.Equal(readyAt, inFlight.StartedAt);
        Assert.Equal(sentAt, inFlight.InitiatedAt);
        Assert.Equal(sentAt, audit.InitiatedAt);
        Assert.Equal(queuedAt, a.AcceptedAt);
        Assert.Equal(lateReceipt ? sendMonth.EndsAt : sentAt.AddSeconds(1), audit.FinishedAt);
        if (lateReceipt)
        {
            Assert.NotEqual(sendMonth.CycleKey, receiptUsage.CycleKey);
            Assert.Null(receiptUsage.TotalTokens);
            AssertSucceeded(nextResult);
            Assert.Equal(1, nextCalls);
        }
        else
        {
            Assert.Equal(sendMonth.CycleKey, receiptUsage.CycleKey);
            Assert.Equal((AiAsrJobStatus.Blocked, "usage_limit_reached", false, 0),
                (nextResult.Status, nextResult.ErrorCode, nextResult.Diagnostics.ProviderAttempted, nextCalls));
        }
    }

    [Fact]
    public async Task NewerQueuedWorkDoesNotPreventAnOlderQuotaWaiterFromResuming()
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync();
        var older = await host.QueueTranscriptionAsync(rule.ConnectionId);
        await host.RecordAsync(rule.ConnectionId, 100, 7m);
        Assert.Equal(1, await host.DeliverAsync());
        Assert.Equal("usage_limit_reached", (await ReadSameJobAsync(older)).ErrorCode);

        host.SetTime(older.AcceptedAt.AddSeconds(1));
        var newer = await host.QueueTranscriptionAsync(rule.ConnectionId);
        Assert.Equal(AiAsrJobStatus.Queued, newer.Status);
        await host.SaveRuleAsync(rule, "CNY", tokenLimit: 101);
        await host.ScanAsync();
        Assert.Equal(AiAsrJobStatus.Queued, (await ReadSameJobAsync(older)).Status);
        Assert.Equal(calls, host.ProviderCalls);

        // The earlier job is already back on the queue. Keep the later job's provider
        // usage out of this check and deliver every message the scheduler produced.
        Assert.Equal(AiAsrJobStatus.Cancelled, (await host.CancelJobAsync(newer.ClientRequestId)).Status);
        await host.DeliverAsync();
        AssertSucceeded(await ReadSameJobAsync(older));
        Assert.Equal(calls + 1, host.ProviderCalls);
    }

    [Fact]
    public async Task CancellingWhileWaitingPreventsRecovery()
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync();
        var queued = await host.QueueTranscriptionAsync(rule.ConnectionId);
        await host.RecordAsync(rule.ConnectionId, 100, 7m);
        Assert.Equal(1, await host.DeliverAsync());
        Assert.Equal("usage_limit_reached", (await ReadSameJobAsync(queued)).ErrorCode);
        var cancelled = await host.CancelJobAsync(queued.ClientRequestId);
        Assert.Equal(AiAsrJobStatus.Cancelled, cancelled.Status);
        await host.SaveRuleAsync(rule, "CNY", tokenLimit: 101);
        await host.ScanAsync();
        Assert.Equal(0, await host.DeliverAsync());
        var result = await ReadSameJobAsync(queued);
        Assert.Equal((AiAsrJobStatus.Cancelled, "user_cancelled_before_send", false),
            (result.Status, result.ErrorCode, result.Diagnostics.ProviderAttempted));
        Assert.Equal(calls, host.ProviderCalls);
    }

    [Fact]
    public async Task UnknownCostRemainsBlockedAfterPeriodChange()
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync();
        var queued = await host.QueueTranscriptionAsync(rule.ConnectionId);
        await host.RecordAsync(rule.ConnectionId, 1, null);
        Assert.Equal(1, await host.DeliverAsync());
        var blocked = await ReadSameJobAsync(queued);
        Assert.Equal((AiAsrJobStatus.Blocked, "usage_limit_unknown", false),
            (blocked.Status, blocked.ErrorCode, blocked.Diagnostics.ProviderAttempted));
        Assert.NotNull(blocked.FinishedAt);
        host.SetTime((await host.UsageAsync(rule.ConnectionId)).EndsAt);
        await host.ScanAsync();
        Assert.Equal(0, await host.DeliverAsync());
        Assert.Equal("usage_limit_unknown", (await ReadSameJobAsync(queued)).ErrorCode);
        Assert.Equal(calls, host.ProviderCalls);
    }

    [Fact]
    public async Task AlreadyAttemptedProviderFailureIsNotResent()
    {
        var calls = host.ProviderCalls;
        var rule = await host.CreateRuleAsync();
        var queued = await host.QueueTranscriptionAsync(rule.ConnectionId);
        host.FailNextProviderCall();
        Assert.Equal(1, await host.DeliverAsync());
        var failed = await ReadSameJobAsync(queued);
        Assert.Equal(AiAsrJobStatus.Failed, failed.Status);
        Assert.True(failed.Diagnostics.ProviderAttempted);
        await host.SaveRuleAsync(rule, "CNY", tokenLimit: 101);
        await host.ScanAsync();
        Assert.Equal(0, await host.DeliverAsync());
        Assert.Equal(failed.ErrorCode, (await ReadSameJobAsync(queued)).ErrorCode);
        Assert.Equal(calls + 1, host.ProviderCalls);
    }

    private async Task<AiAsrJobResultDto> ReadSameJobAsync(AiAsrJobResultDto queued)
    {
        var result = await host.GetJobAsync(queued.ClientRequestId);
        Assert.Equal(queued.ClientRequestId, result.ClientRequestId);
        Assert.Equal(queued.LogId, result.LogId);
        return result;
    }

    // The CI console logger lists failures only. Keep the synthetic per-request readbacks
    // in the test output and, when available, the runner's step summary.
    private Task ReportReadbackAsync(int tokens, int amount, AiUsageReminderDto? reminder,
        AiAsrJobResultDto result, int providerCalls) =>
        J09UsageReminderFixture.ReportAsync(output, new { tokens, amount, reminderId = reminder?.Id,
            level = reminder?.Level, metrics = reminder?.Metrics, result.ClientRequestId, result.LogId,
            status = result.Status.ToString(), result.ErrorCode, result.Diagnostics.ProviderAttempted,
            providerCalls, result.ResponseText });

    private static void AssertSucceeded(AiAsrJobResultDto result)
    {
        Assert.Equal((AiAsrJobStatus.Succeeded, (string?)null, true),
            (result.Status, result.ErrorCode, result.Diagnostics.ProviderAttempted));
        Assert.Equal("J09 合成转写", result.ResponseText);
        Assert.NotNull(result.FinishedAt);
    }
}
