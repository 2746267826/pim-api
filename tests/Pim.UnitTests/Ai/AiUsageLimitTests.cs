using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notifications;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Ai;

/// <summary>
/// J09 connection-scoped usage/cost reminders. Thresholds are informational and must never
/// block a task. Accounting uses persisted facts only: reported tokens, explicitly marked
/// provider-actual cost, or a fixed per-request configured-estimate snapshot.
/// </summary>
public sealed class AiUsageLimitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 16, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ProviderConcurrencySettings_UseIndependentSchedulingRevision_AndValidatePositiveLimits()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var created = await service.CreateConnectionAsync("调度连接", default);
        var originalSchedulingRevision = await db.AiProviderConnections
            .Where(x => x.Id == created.Id).Select(x => x.SchedulingRevision).SingleAsync();

        var updated = await service.UpdateConnectionAsync(created.Id, new SaveAiProviderConnectionRequest(
            created.Name, created.Revision, StandardConcurrencyLimit: 7, BatchConcurrencyLimit: 3), default);

        Assert.Equal(7, updated.StandardConcurrencyLimit);
        Assert.Equal(3, updated.BatchConcurrencyLimit);
        var schedulingRevision = await db.AiProviderConnections
            .Where(x => x.Id == created.Id).Select(x => x.SchedulingRevision).SingleAsync();
        Assert.NotEqual(originalSchedulingRevision, schedulingRevision);

        var renamed = await service.UpdateConnectionAsync(created.Id, new SaveAiProviderConnectionRequest(
            "调度连接改名", updated.Revision), default);
        Assert.Equal(7, renamed.StandardConcurrencyLimit);
        Assert.Equal(3, renamed.BatchConcurrencyLimit);
        Assert.Equal(schedulingRevision, await db.AiProviderConnections
            .Where(x => x.Id == created.Id).Select(x => x.SchedulingRevision).SingleAsync());

        var invalid = await Assert.ThrowsAsync<DomainException>(() => service.UpdateConnectionAsync(
            created.Id, new SaveAiProviderConnectionRequest(renamed.Name, renamed.Revision, 0, 1), default));
        Assert.Equal(40001, invalid.ErrorCode);
    }

    [Fact]
    public async Task DayAndMonthWindows_UseConnectionTimeZone_StableInitiationAndLegacyFallback()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var connection = await service.CreateConnectionAsync("主连接", default);
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Day, 80, 1_000, null, null, "Asia/Shanghai"), default);

        // 2026-11-24T15:30Z is 2026-11-24 23:30 in Shanghai.
        db.AiRequestLogs.AddRange(
            Log(connection.Id, new(2026, 11, 24, 15, 30, 0, TimeSpan.Zero), 40, null),
            // Outside the 11-24 Shanghai day, even though its StartedAt is the same UTC date.
            Log(connection.Id, new(2026, 11, 24, 16, 30, 0, TimeSpan.Zero), 60, null),
            // Stable initiation belongs to 11-24 although execution started after local midnight.
            Log(connection.Id, new(2026, 11, 24, 16, 45, 0, TimeSpan.Zero), 20, null,
                initiatedAt: new(2026, 11, 24, 15, 0, 0, TimeSpan.Zero)));
        await db.SaveChangesAsync();

        var day = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Day, "2026-11-24", default);
        Assert.Equal(60, day.TotalTokens);
        Assert.Equal(2, day.RequestCount);
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 16, 0, 0, TimeSpan.Zero), day.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 16, 0, 0, TimeSpan.Zero), day.EndsAt);

        db.AiRequestLogs.AddRange(
            Log(connection.Id, new(2026, 10, 31, 15, 59, 59, TimeSpan.Zero), 5, null),
            Log(connection.Id, new(2026, 10, 31, 16, 0, 0, TimeSpan.Zero), 7, null));
        await db.SaveChangesAsync();
        var month = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-11", default);
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 16, 0, 0, TimeSpan.Zero), month.StartsAt);
        Assert.Equal(127, month.TotalTokens);
    }

    [Fact]
    public async Task Usage_SeparatesTokenAndProviderActualCost_UnknownZeroAndCurrency()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var connection = await service.CreateConnectionAsync("费用连接", default);
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 200, 8m, "CNY", "Asia/Shanghai",
            AiUsageCostBases.ProviderActual), default);
        var at = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

        db.AiRequestLogs.AddRange(
            Log(connection.Id, at, 40, 6.5m, "CNY", providerActual: 6.5m),
            Log(connection.Id, at.AddMinutes(1), 20, 0m, "CNY", providerActual: 0m),
            Log(connection.Id, at.AddMinutes(2), null, null),
            Log(connection.Id, at.AddMinutes(3), 30, 9m, "USD", providerActual: 9m),
            // A legacy amount without an explicit source marker is not a provider-actual fact.
            Log(connection.Id, at.AddMinutes(4), 10, 2m, "CNY"),
            // Explicitly did not reach the provider: neither tokens nor cost count.
            Log(connection.Id, at.AddMinutes(5), 7, 100m, "CNY",
                providerAttempted: false, providerActual: 100m));
        await db.SaveChangesAsync();

        var usage = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-11", default);
        Assert.Equal(AiUsageCostBases.ProviderActual, usage.CostBasis);
        Assert.Equal(100, usage.TotalTokens);
        Assert.Equal(4, usage.TokenReportedRequestCount);
        Assert.Equal(1, usage.TokenUnknownRequestCount);
        Assert.Equal(6, usage.RequestCount);
        Assert.Equal(6.5m, usage.EstimatedCost);
        Assert.Equal(2, usage.CostKnownRequestCount);
        Assert.Equal(2, usage.CostUnknownRequestCount);
        Assert.Equal(1, usage.CostExcludedRequestCount);
        Assert.Equal(AiUsageLimitStatuses.Unknown, usage.TokenStatus);
        Assert.Equal(AiUsageLimitStatuses.Warning, usage.CostStatus);
        Assert.Equal(AiUsageLimitStatuses.Warning, usage.Status);
        Assert.Contains(usage.CoverageNotes, note => note.Contains("Token", StringComparison.Ordinal));
        Assert.Contains(usage.CoverageNotes, note => note.Contains("其他币种", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfiguredEstimate_UsesFixedSnapshot_AndNeverMixesProviderActual()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var connection = await service.CreateConnectionAsync("估算连接", default);
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, null, 4m, "CNY", "Asia/Shanghai",
            AiUsageCostBases.ConfiguredEstimate), default);
        var at = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

        db.AiRequestLogs.AddRange(
            Log(connection.Id, at, 10, 99m, "CNY", configuredEstimate: 2.5m),
            Log(connection.Id, at.AddMinutes(1), 10, null, null, configuredEstimate: 1m),
            Log(connection.Id, at.AddMinutes(2), 10, 9m, "USD", providerActual: 9m),
            Log(connection.Id, at.AddMinutes(3), 10, null, null,
                configuredEstimate: 100m, estimateCurrency: "USD"));
        await db.SaveChangesAsync();

        var usage = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-11", default);
        Assert.Equal(AiUsageCostBases.ConfiguredEstimate, usage.CostBasis);
        Assert.Equal(AiUsageLimitStatuses.NotConfigured, usage.TokenStatus);
        Assert.Equal(AiUsageLimitStatuses.Warning, usage.CostStatus);
        Assert.Equal(3.5m, usage.EstimatedCost);
        Assert.Equal(2, usage.CostKnownRequestCount);
        Assert.Equal(1, usage.CostUnknownRequestCount);
        Assert.Equal(1, usage.CostExcludedRequestCount);
        Assert.Contains(usage.CoverageNotes, note => note.Contains("配置费率估算", StringComparison.Ordinal));

        await service.EvaluateAsync(connection.Id, default);
        var reminders = await service.ListRemindersAsync(connection.Id, false, 50, default);
        var warning = Assert.Single(reminders);
        Assert.Equal(AiUsageLimitLevels.Warning, warning.Level);
        Assert.DoesNotContain("tokens", warning.Metrics);
        Assert.Contains("cost-CNY", warning.Metrics);
        Assert.Equal(AiUsageCostBases.ConfiguredEstimate, warning.Snapshot.CostBasis);
    }

    [Fact]
    public async Task ReachedAndUnknownUsage_StillAllowsTheNextCall()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var connection = await service.CreateConnectionAsync("不阻断连接", default);
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, 10m, "CNY", "Asia/Shanghai",
            AiUsageCostBases.ProviderActual), default);
        var at = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
        db.AiRequestLogs.AddRange(
            Log(connection.Id, at, 150, 0m, "CNY", providerActual: 0m),
            Log(connection.Id, at.AddMinutes(1), null, null));
        await db.SaveChangesAsync();

        var usage = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-11", default);
        Assert.Equal(AiUsageLimitStatuses.Reached, usage.TokenStatus);
        Assert.Equal(AiUsageLimitStatuses.Unknown, usage.CostStatus);
        Assert.Equal(AiUsageLimitStatuses.Reached, usage.Status);
        Assert.Equal(0m, usage.EstimatedCost);
        Assert.Equal(1, usage.CostUnknownRequestCount);

        var allowed = await service.TryBeginAsync(connection.Id, "after-reached", "task",
            TimeSpan.FromMinutes(1), default);
        Assert.True(allowed.Allowed);
        Assert.Null(allowed.Lease);
        await service.EndAsync(allowed.Lease, default);
    }

    [Fact]
    public async Task ReminderEvents_MergeMetrics_DirectReachedSkipsWarning_AndReadsArePerAccount()
    {
        await using var db = Db();
        var firstAdmin = new AdminUser();
        var secondAdmin = new AdminUser();
        var service = Service(db, firstAdmin);
        var connection = await service.CreateConnectionAsync("提醒连接", default);
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, 10m, "CNY", "Asia/Shanghai",
            AiUsageCostBases.ProviderActual), default);
        var at = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

        db.AiRequestLogs.Add(Log(connection.Id, at, 85, 8.5m, "CNY", providerActual: 8.5m));
        await db.SaveChangesAsync();
        await service.EvaluateAsync(connection.Id, default);
        await service.EvaluateAsync(connection.Id, default);

        var warnings = await service.ListRemindersAsync(connection.Id, unreadOnly: false, 50, default);
        var warning = Assert.Single(warnings);
        Assert.Equal(AiUsageLimitLevels.Warning, warning.Level);
        Assert.Contains("tokens", warning.Metrics);
        Assert.Contains("cost-CNY", warning.Metrics);
        Assert.False(warning.Read);

        Assert.True(await service.MarkReminderReadAsync(warning.Id, default));
        Assert.True(await service.MarkReminderReadAsync(warning.Id, default));
        var firstView = Assert.Single(await service.ListRemindersAsync(connection.Id, false, 50, default));
        Assert.True(firstView.Read);
        var secondView = Assert.Single(await Service(db, secondAdmin)
            .ListRemindersAsync(connection.Id, false, 50, default));
        Assert.False(secondView.Read);

        var direct = await service.CreateConnectionAsync("直接到线连接", default);
        await service.SaveRuleAsync(direct.Id, new(direct.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, null, null, "Asia/Shanghai"), default);
        db.AiRequestLogs.Add(Log(direct.Id, at, 150, null));
        await db.SaveChangesAsync();
        await service.EvaluateAsync(direct.Id, default);
        var directEvents = await service.ListRemindersAsync(direct.Id, false, 50, default);
        var reached = Assert.Single(directEvents);
        Assert.Equal(AiUsageLimitLevels.Reached, reached.Level);

        db.AiRequestLogs.Add(Log(direct.Id, at.AddMinutes(1), 50, null));
        await db.SaveChangesAsync();
        await service.EvaluateAsync(direct.Id, default);
        var stillOne = Assert.Single(await service.ListRemindersAsync(direct.Id, false, 50, default));
        Assert.Equal(200, stillOne.Snapshot.TotalTokens);
    }

    [Fact]
    public async Task LateReceipt_UpdatesOriginalPeriod_AndRepeatedEvaluationKeepsOneEventPerLevel()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var connection = await service.CreateConnectionAsync("迟到回执连接", default);
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, null, null, "Asia/Shanghai"), default);
        var initiated = new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);
        var row = Log(connection.Id, new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero), 85, null,
            initiatedAt: initiated);
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        var november = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-11", default);
        var december = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-12", default);
        Assert.Equal(85, november.TotalTokens);
        Assert.Equal(0, december.TotalTokens);

        // A late provider receipt updates the same request identity and stays in its original period.
        row.TotalTokens = 120;
        await db.SaveChangesAsync();
        await service.EvaluateAsync(connection.Id, default);
        await service.EvaluateAsync(connection.Id, default);

        var updatedNovember = await service.GetUsageAsync(connection.Id, AiUsageLimitPeriods.Month, "2026-11", default);
        Assert.Equal(120, updatedNovember.TotalTokens);
        var events = await service.ListRemindersAsync(connection.Id, false, 50, default);
        Assert.Equal(2, events.Count);
        var warning = Assert.Single(events, x => x.Level == AiUsageLimitLevels.Warning);
        Assert.Equal(85, warning.Snapshot.TotalTokens);
        var reached = Assert.Single(events, x => x.Level == AiUsageLimitLevels.Reached);
        Assert.Equal(AiUsageLimitLevels.Reached, reached.Level);
        Assert.Equal(120, reached.Snapshot.TotalTokens);
    }

    [Fact]
    public async Task BatchAmbiguousItemsStayUnknownAndLateReceiptsAmendOnlyTheOriginalSubmission()
    {
        await using var db = Db();
        var admin = new AdminUser();
        var service = Service(db, admin);
        var connection = await service.CreateConnectionAsync("Batch 用量");
        await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            "month", 80, 100, 10m, "CNY", "Asia/Shanghai", AiUsageCostBases.ProviderActual));
        var profile = new AiModelProfileEntity { ProviderConnectionId = connection.Id, Model = "synthetic-model" };
        var job = new NoteAsrBatchJobEntity
        {
            OwnerId = Guid.NewGuid(), Model = profile.Model, ProfileRevision = profile.Revision
        };
        string[] expected = ["seg-0", "seg-1"];
        var requests = expected.ToDictionary(id => id, id => "{\"custom_id\":\"" + id + "\"}",
            StringComparer.Ordinal);
        var rows = await AiBatchUsage.SubmitAsync(db, job, profile, expected, requests, "synthetic-secret", default);
        var submittedAt = new DateTimeOffset(2026, 10, 31, 15, 59, 59, TimeSpan.Zero);
        await AiBatchUsage.MarkCreateStartedAsync(db, rows, submittedAt, default);
        await AiBatchUsage.MarkCreateAcceptedAsync(db, rows, "{}", "synthetic-secret", default);
        db.ChangeTracker.Clear();

        const string success = """
            {"custom_id":"seg-0","response":{"status_code":200,"body":{"choices":[{"message":{"content":"synthetic"},"finish_reason":"stop"}],"usage":{"total_tokens":90,"prompt_tokens_details":{"audio_tokens":5}}}}}
            """;
        const string unknown = """
            {"custom_id":"not-submitted","response":{"status_code":500,"body":{"usage":{"total_tokens":999}}}}
            """;
        var ambiguous = MimoBatchResultParser.Reconcile(expected, success, success + "\n" + unknown);
        await AiBatchUsage.RecordAsync(db, job, ambiguous, service, "synthetic-secret", default);
        var pending = await service.GetUsageAsync(connection.Id, "month", "2026-10");
        Assert.Equal(2, pending.RequestCount);
        Assert.Equal(2, pending.IncompleteRequestCount);
        Assert.Equal(2, pending.TokenUnknownRequestCount);
        Assert.Null(pending.TotalTokens);
        Assert.Null(pending.EstimatedCost);
        Assert.Empty(await service.ListRemindersAsync(connection.Id, false, 10));

        const string failure = """
            {"custom_id":"seg-1","response":{"status_code":500,"body":{"usage":{"total_tokens":10,"cost_actual":{"amount":10,"currency":"CNY"}}}}}
            """;
        var corrected = MimoBatchResultParser.Reconcile(expected, success, failure);
        await AiBatchUsage.RecordAsync(db, job, corrected, service, "synthetic-secret", default);
        db.ChangeTracker.Clear();
        await AiBatchUsage.RecordAsync(db, job, corrected, service, "synthetic-secret", default);
        var original = await service.GetUsageAsync(connection.Id, "month", "2026-10");
        Assert.Equal(2, original.RequestCount);
        Assert.Equal(0, original.IncompleteRequestCount);
        Assert.Equal(100, original.TotalTokens);
        Assert.Equal(10m, original.EstimatedCost);
        Assert.Equal(1, original.CostUnknownRequestCount);
        Assert.Equal(0, (await service.GetUsageAsync(connection.Id, "month", "2026-11")).RequestCount);
        var reminder = Assert.Single(await service.ListRemindersAsync(connection.Id, false, 10));
        Assert.Equal("2026-10", reminder.CycleKey);
        Assert.Equal(AiUsageLimitLevels.Reached, reminder.Level);
        Assert.Equal(new[] { "cost-CNY", "tokens" }, reminder.Metrics);
        var detail = await service.ListRequestsAsync(connection.Id, "month", reminder.CycleKey, reminder.Id, 0, 25);
        Assert.Equal(rows.Select(x => x.Id).Order(), detail.Items.Select(x => x.LogId).Order());
        Assert.All(detail.Items, item => Assert.Equal(submittedAt, item.InitiatedAt));
        Assert.Equal(10, Assert.Single(detail.Items, item => item.Status == "failed").TotalTokens);
    }

    [Fact]
    public async Task ReminderLookupUsesPersistedOriginalCycleAfterRuleChangesAndRemainsAdminOnly()
    {
        await using var db = Db();
        var admin = Service(db, new AdminUser());
        var connection = await admin.CreateConnectionAsync("历史提醒连接");
        var originalRule = await admin.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, 10m, "CNY", "Asia/Shanghai",
            AiUsageCostBases.ConfiguredEstimate));
        var initiatedAt = new DateTimeOffset(2026, 10, 31, 15, 59, 59, TimeSpan.Zero);
        db.AiRequestLogs.Add(Log(connection.Id, initiatedAt, 90, null, initiatedAt: initiatedAt,
            configuredEstimate: 7m));
        await db.SaveChangesAsync();
        await admin.EvaluateAsync(connection.Id, default, initiatedAt);
        var reminder = Assert.Single(await admin.ListRemindersAsync(connection.Id, false, 10));
        Assert.Equal((AiUsageLimitPeriods.Month, "2026-10", AiUsageLimitLevels.Warning),
            (reminder.Period, reminder.CycleKey, reminder.Level));

        var ordinary = Service(db, new OrdinaryUser());
        Assert.Equal(40301, (await Assert.ThrowsAsync<DomainException>(() => ordinary.GetUsageAsync(
            connection.Id, reminder.Period, reminder.CycleKey, default, reminder.Id))).ErrorCode);
        Assert.Equal(40301, (await Assert.ThrowsAsync<DomainException>(() => ordinary.ListRequestsAsync(
            connection.Id, reminder.Period, reminder.CycleKey, reminder.Id, 0, 25))).ErrorCode);

        await admin.SaveRuleAsync(connection.Id, new(originalRule.Revision, true,
            AiUsageLimitPeriods.Day, 75, 200, 20m, "USD", "America/New_York",
            AiUsageCostBases.ProviderActual));

        var historical = await admin.GetUsageAsync(connection.Id, reminder.Period, reminder.CycleKey,
            default, reminder.Id);
        Assert.Equal(90, historical.TotalTokens);
        Assert.Equal(7m, historical.EstimatedCost);
        Assert.Equal(100, historical.TokenLimit);
        Assert.Equal(10m, historical.CostLimit);
        Assert.Equal("CNY", historical.Currency);
        Assert.Equal(AiUsageCostBases.ConfiguredEstimate, historical.CostBasis);
        Assert.Equal("Asia/Shanghai", historical.TimeZoneId);
        Assert.Equal(reminder.Snapshot.StartsAt, historical.StartsAt);
        Assert.Equal(reminder.Snapshot.EndsAt, historical.EndsAt);

        var details = await admin.ListRequestsAsync(connection.Id, reminder.Period, reminder.CycleKey,
            reminder.Id, 0, 25);
        Assert.Equal(reminder.CycleKey, details.CycleKey);
        Assert.Equal("Asia/Shanghai", details.TimeZoneId);
        Assert.Equal(initiatedAt, Assert.Single(details.Items).InitiatedAt);

        var wrongPeriod = await Assert.ThrowsAsync<DomainException>(() => admin.GetUsageAsync(connection.Id,
            AiUsageLimitPeriods.Month, "2026-11", default, reminder.Id));
        Assert.Equal(40001, wrongPeriod.ErrorCode);
        var wrongConnection = await admin.CreateConnectionAsync("另一个连接");
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(() => admin.GetUsageAsync(
            wrongConnection.Id, reminder.Period, reminder.CycleKey, default, reminder.Id))).ErrorCode);
    }

    [Fact]
    public async Task DisabledRule_StopsNewEvents_ButKeepsHistoryReadable()
    {
        await using var db = Db();
        var service = Service(db, new AdminUser());
        var connection = await service.CreateConnectionAsync("关闭提醒连接", default);
        var enabled = await service.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, null, null, "Asia/Shanghai"), default);
        var at = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
        db.AiRequestLogs.Add(Log(connection.Id, at, 150, null));
        await db.SaveChangesAsync();
        await service.EvaluateAsync(connection.Id, default);
        Assert.Single(await service.ListRemindersAsync(connection.Id, false, 50, default));

        await service.SaveRuleAsync(connection.Id, new(enabled.Revision, false,
            AiUsageLimitPeriods.Month, 80, 100, null, null, "Asia/Shanghai"), default);
        db.AiRequestLogs.Add(Log(connection.Id, at.AddMinutes(1), 50, null));
        await db.SaveChangesAsync();
        await service.EvaluateAsync(connection.Id, default);
        Assert.Single(await service.ListRemindersAsync(connection.Id, false, 50, default));
    }

    [Fact]
    public async Task NonAdmin_CannotReadOrManageConnectionUsage()
    {
        await using var db = Db();
        var admin = Service(db, new AdminUser());
        var connection = await admin.CreateConnectionAsync("管理员连接", default);
        var ordinary = Service(db, new OrdinaryUser());

        Assert.Equal(40301, (await Assert.ThrowsAsync<DomainException>(
            () => ordinary.ListConnectionsAsync(default))).ErrorCode);
        Assert.Equal(40301, (await Assert.ThrowsAsync<DomainException>(
            () => ordinary.GetUsageAsync(connection.Id, null, null, default))).ErrorCode);
        Assert.Equal(40301, (await Assert.ThrowsAsync<DomainException>(
            () => ordinary.ListRemindersAsync(connection.Id, false, 50, default))).ErrorCode);
        Assert.Equal(40301, (await Assert.ThrowsAsync<DomainException>(
            () => ordinary.GetRuleAsync(connection.Id, default))).ErrorCode);
    }

    [SkippableFact]
    public async Task ConcurrentReminderEvaluation_ConvergesToOneUniqueEvent()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_j09_event");
        await database.MigrateAsync();
        var connectionId = Guid.NewGuid();
        await using (var seed = Open(database.ConnectionString))
        {
            seed.AiProviderConnections.Add(new AiProviderConnectionEntity
            {
                Id = connectionId, Name = "并发连接", NormalizedName = "并发连接"
            });
            seed.AiUsageLimitRules.Add(new AiUsageLimitRuleEntity
            {
                ConnectionId = connectionId, Enabled = true, Period = AiUsageLimitPeriods.Month,
                WarningPercent = 80, TokenLimit = 100, TimeZoneId = "Asia/Shanghai",
                CostBasis = AiUsageCostBases.Default
            });
            seed.AiRequestLogs.Add(Log(connectionId,
                new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero), 85, null));
            await seed.SaveChangesAsync();
        }

        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = Open(database.ConnectionString);
            var service = Service(db, new AdminUser(), new FixedTimeProvider(Now));
            await service.EvaluateAsync(connectionId, default);
        });
        await Task.WhenAll(tasks);

        await using var check = Open(database.ConnectionString);
        var rows = await check.AiUsageReminderEvents.AsNoTracking()
            .Where(x => x.ConnectionId == connectionId).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(AiUsageLimitLevels.Warning, row.Level);
        Assert.Contains("tokens", row.MetricsJson);
    }

    [Fact]
    public async Task ReminderNotificationJob_EnqueuesOneEventForEachActiveAdminAndRetriesMissingRecipients()
    {
        await using var db = Db();
        var admin = new UserEntity
        {
            Id = Guid.NewGuid(), Username = "admin-one", Role = "admin", IsActive = true
        };
        var inactiveAdmin = new UserEntity
        {
            Id = Guid.NewGuid(), Username = "admin-disabled", Role = "admin", IsActive = false
        };
        var ordinary = new UserEntity
        {
            Id = Guid.NewGuid(), Username = "ordinary", Role = "user", IsActive = true
        };
        var connectionId = Guid.NewGuid();
        var reminderId = Guid.NewGuid();
        db.Users.AddRange(admin, inactiveAdmin, ordinary);
        db.AiProviderConnections.Add(new AiProviderConnectionEntity
        {
            Id = connectionId, Name = "主模型连接", NormalizedName = "主模型连接"
        });
        db.AiUsageReminderEvents.Add(new AiUsageReminderEventEntity
        {
            Id = reminderId, ConnectionId = connectionId, Period = AiUsageLimitPeriods.Month,
            CycleKey = "2026-11", Level = AiUsageLimitLevels.Warning, CreatedAt = Now
        });
        await db.SaveChangesAsync();

        var clock = new FixedTimeProvider(Now);
        var writer = new NotificationEventWriter(db, clock,
            NullLogger<NotificationEventWriter>.Instance);
        var job = new AiUsageReminderJob(db, Service(db, new AdminUser(), clock), writer,
            NullLogger<AiUsageReminderJob>.Instance, clock);

        await job.RunAsync(default);
        await job.RunAsync(default);

        var notification = Assert.Single(await db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Equal(admin.Id, notification.UserId);
        Assert.Equal(NotificationEventTypes.AiUsageLimitReminder, notification.EventType);
        Assert.Equal(NotificationCategoryKeys.AiUsageLimitReminder, notification.CategoryKey);
        Assert.Equal(reminderId, notification.SourceObjectId);
        Assert.Contains("2026-11", notification.DetailUrl);
        Assert.Contains(reminderId.ToString("D"), notification.DetailUrl);
        Assert.DoesNotContain("Token", notification.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CNY", notification.Body, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task IsolatedEvaluation_PreservesCallerPendingChanges()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_j09_isolated");
        await database.MigrateAsync();
        var connectionId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(database.ConnectionString)
            .Options;

        await using var db = new PimDbContext(options);
        db.AiProviderConnections.Add(new AiProviderConnectionEntity
        {
            Id = connectionId, Name = "隔离连接", NormalizedName = "隔离连接"
        });
        db.AiUsageLimitRules.Add(new AiUsageLimitRuleEntity
        {
            ConnectionId = connectionId, Enabled = true, Period = AiUsageLimitPeriods.Month,
            WarningPercent = 80, TokenLimit = 1_000, TimeZoneId = "Asia/Shanghai",
            CostBasis = AiUsageCostBases.Default
        });
        await db.SaveChangesAsync();

        var pending = Log(connectionId, Now, 10, null);
        db.AiRequestLogs.Add(pending);
        var service = Service(db, new AdminUser(), new FixedTimeProvider(Now), options);

        await service.EvaluateAsync(connectionId, default);
        await db.SaveChangesAsync();

        await using var check = new PimDbContext(options);
        Assert.True(await check.AiRequestLogs.AsNoTracking().AnyAsync(x => x.Id == pending.Id));
    }

    private static PimDbContext Db() => new(new DbContextOptionsBuilder<PimDbContext>()
        .UseInMemoryDatabase("j09-" + Guid.NewGuid().ToString("N")).Options);

    private static PimDbContext Open(string connectionString) => new(
        new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(connectionString).Options);

    private static AiUsageLimitService Service(PimDbContext db, ICurrentUserService user,
        TimeProvider? clock = null, DbContextOptions<PimDbContext>? isolatedOptions = null) =>
        new(db, user, clock ?? new FixedTimeProvider(Now), isolatedOptions);

    private static AiRequestLogEntity Log(Guid connectionId, DateTimeOffset startedAt, int? tokens,
        decimal? cost, string? currency = null, DateTimeOffset? initiatedAt = default,
        bool providerAttempted = true, decimal? providerActual = null,
        decimal? configuredEstimate = null, string estimateCurrency = "CNY")
    {
        var metadata = new Dictionary<string, object?>
        {
            ["providerAttempted"] = providerAttempted
        };
        if (providerActual is { } actual)
            metadata["costActual"] = new
            {
                amount = actual,
                currency = currency ?? "CNY",
                source = AiUsageCostBases.ProviderActual
            };
        if (configuredEstimate is { } estimate)
            metadata["costEstimate"] = new
            {
                amount = estimate,
                currency = estimateCurrency,
                basis = AiUsageCostBases.ConfiguredEstimate,
                rateRevision = "rate-synthetic-1"
            };

        return new AiRequestLogEntity
        {
            Id = Guid.NewGuid(),
            Module = "system",
            Purpose = "ai.text-call",
            SourceObjectType = "ai-model",
            SourceObjectId = "synthetic",
            Provider = "openai-compatible",
            Model = "fixture",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = "succeeded",
            StartedAt = startedAt,
            InitiatedAt = initiatedAt,
            FinishedAt = startedAt.AddSeconds(1),
            TotalTokens = tokens,
            EstimatedCost = cost,
            Currency = cost is null ? null : currency,
            ProviderConnectionId = connectionId,
            MetadataJson = JsonSerializer.Serialize(metadata)
        };
    }

    private sealed class AdminUser : ICurrentUserService
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public string Role => "admin";
    }

    private sealed class OrdinaryUser : ICurrentUserService
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public string Role => "user";
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
