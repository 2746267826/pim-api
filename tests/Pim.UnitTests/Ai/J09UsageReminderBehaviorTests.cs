using Pim.Core.Ai;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class J09UsageReminderBehaviorTests(J09UsageReminderFixture host)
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
    [InlineData(79, 7, null)]
    [InlineData(100, 7, "tokens")]
    [InlineData(79, 10, "cost-CNY")]
    public async Task QueuedTranscriptionCompletesAfterUsageIsRecorded(
        int tokens, int amount, string? reachedMetric)
    {
        var rule = await host.CreateRuleAsync();
        var queued = await host.QueueTranscriptionAsync(rule.ConnectionId);
        Assert.Equal(AiAsrJobStatus.Queued, queued.Status);
        await host.RecordAsync(rule.ConnectionId, tokens, amount);
        var reminders = await host.RemindersAsync(rule.ConnectionId);
        if (reachedMetric is null)
        {
            Assert.Empty(reminders);
        }
        else
        {
            var reached = Assert.Single(reminders);
            Assert.Equal(AiUsageLimitLevels.Reached, reached.Level);
            Assert.Equal(reachedMetric, Assert.Single(reached.Metrics));
        }

        var result = await host.ProcessQueuedAsync(queued.ClientRequestId);
        Assert.Equal(queued.LogId, result.LogId);
        Assert.Equal((AiAsrJobStatus.Succeeded, (string?)null, true),
            (result.Status, result.ErrorCode, result.Diagnostics.ProviderAttempted));
        Assert.Equal("J09 合成转写", result.ResponseText);
    }
}
