using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Ai;

[Trait("DataSource", "RealDb")]
public sealed class AiUsageServicePostgresTests
{
    [SkippableFact]
    public async Task GetUsageSummaryAsync_AggregatesStatesAndDimensionsInPostgres()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var database = await TempMigrationDatabase.CreateAsync("test_j04_usage_summary");
        await database.MigrateAsync();
        var db = database.Db;

        var connectionA = Guid.NewGuid();
        var connectionB = Guid.NewGuid();
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.AiProviderConnections.AddRange(
            new AiProviderConnectionEntity
            {
                Id = connectionA,
                Name = "J04 聚合连接 A",
                NormalizedName = "J04 聚合连接 A"
            },
            new AiProviderConnectionEntity
            {
                Id = connectionB,
                Name = "J04 聚合连接 B",
                NormalizedName = "J04 聚合连接 B"
            });
        db.AiRequestLogs.AddRange(
            MakeLog("succeeded", now.AddMinutes(-5), now.AddMinutes(-4), now.AddMinutes(-3),
                connectionA, profileA, 8, 2, 10,
                "{\"providerAttempted\":true,\"outcomeKnown\":true}",
                "{\"batch\":false,\"rate\":{\"currency\":\"USD\",\"billing\":\"tokens\",\"inputPerMillion\":1,\"outputPerMillion\":2},\"receiptRecorded\":true,\"providerActual\":{\"amount\":1.25,\"currency\":\"USD\"}}"),
            MakeLog("incomplete", now.AddMinutes(-6), now.AddMinutes(-5), null,
                connectionA, profileA, null, null, null,
                "{\"providerAttempted\":true,\"submissionState\":\"accepted\",\"outcomeKnown\":false}",
                "{\"batch\":true}"),
            MakeLog("queued", now.AddMinutes(-4).AddSeconds(-30), null, null,
                connectionB, profileB, 100, 100, 200,
                "{\"providerAttempted\":false,\"submissionState\":\"not_submitted\"}",
                null),
            MakeLog("failed", now.AddMinutes(-7), now.AddMinutes(-6), now.AddMinutes(-5),
                connectionA, profileA, 4, 1, 5,
                "{\"providerAttempted\":true,\"outcomeKnown\":true}", null),
            MakeLog("running", now.AddMinutes(-1), null, null,
                connectionB, profileB, null, null, null, "{}", null),
            MakeLog("cancelled", now.AddMinutes(-3), now.AddMinutes(-2), null,
                connectionB, profileB, null, null, null,
                "{\"providerAttempted\":true}", null),
            MakeLog("timed_out", now.AddMinutes(-8), null, now.AddMinutes(-7),
                connectionB, profileB, null, null, null, "{}", null));
        await db.SaveChangesAsync();

        var summary = await new AiUsageService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(4, summary.RequestCount);
        Assert.Equal(1, summary.SuccessCount);
        Assert.Equal(1, summary.FailureCount);
        Assert.Equal(2, summary.PendingCount);
        Assert.Equal(1, summary.ResultUnknownCount);
        Assert.Equal(1, summary.CancelledCount);
        Assert.Equal(4, summary.UnknownTokenUsageCount);
        Assert.Equal(1, summary.NotSubmittedCount);
        Assert.Equal(2, summary.SubmissionUnknownCount);
        Assert.Equal(2, summary.ConfirmedRequestCount);
        Assert.Equal(4, summary.UnknownTokenUsageCount);
        Assert.Equal(12, summary.PromptTokens);
        Assert.Equal(3, summary.CompletionTokens);
        Assert.Equal(15, summary.TotalTokens);
        Assert.Equal(60_000d, summary.AverageProviderDurationMs);
        Assert.Null(summary.AverageBatchWaitMs);

        Assert.Equal(4, Assert.Single(summary.ByModule).RequestCount);
        Assert.Equal(4, Assert.Single(summary.ByPurpose).RequestCount);
        Assert.Equal(2, summary.ByModel.Count);
        Assert.Contains(summary.ByConnection!, group =>
            group.ProviderConnectionId == connectionA && group.RequestCount == 3);
        Assert.Contains(summary.ByConnection!, group =>
            group.ProviderConnectionId == connectionB && group.RequestCount == 1);
        Assert.Contains(summary.ByConnection!, group =>
            group.ProviderConnectionId == connectionB && group.UnknownTokenUsageCount == 3);
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "outcome_unknown");
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "submission_unknown");
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "pending");
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "cancelled");

        Assert.Contains(summary.CostTotals!, cost => cost is
            { Basis: AiUsageCostBases.ConfiguredEstimate, Currency: "USD", Amount: .000012m,
                CompleteRequestCount: 1, PartialRequestCount: 0 });
        Assert.Contains(summary.CostTotals!, cost => cost is
            { Basis: AiUsageCostBases.ProviderActual, Currency: "USD", Amount: 1.25m,
                CompleteRequestCount: 1, PartialRequestCount: 0 });

        var connectionFiltered = await new AiUsageService(db).GetUsageSummaryAsync(
            null, null, providerConnectionId: connectionB);
        Assert.Equal(1, connectionFiltered.RequestCount);
        Assert.Equal(1, connectionFiltered.NotSubmittedCount);
        Assert.Equal(2, connectionFiltered.SubmissionUnknownCount);
        Assert.Equal(1, connectionFiltered.CancelledCount);
        Assert.Equal(connectionB, Assert.Single(connectionFiltered.ByConnection!).ProviderConnectionId);

        var timeFiltered = await new AiUsageService(db).GetUsageSummaryAsync(
            now.AddMinutes(-5), now.AddMinutes(-4));
        Assert.Equal(1, timeFiltered.RequestCount);
        Assert.Equal(1, timeFiltered.ResultUnknownCount);
        Assert.Equal("outcome_unknown", Assert.Single(timeFiltered.ByStatus).GroupKey);
    }

    [SkippableFact]
    public async Task GetUsageSummaryAsync_UsesInitiatedTimeAndPreservesKnownZeroAndBatchWait()
    {
        RealDbTestConnection.SkipIfUnavailable();
        await using var database = await TempMigrationDatabase.CreateAsync("test_j04_usage_time_and_batch");
        await database.MigrateAsync();
        var db = database.Db;
        var now = DateTimeOffset.UtcNow;
        var connectionId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        db.AiProviderConnections.Add(new AiProviderConnectionEntity
        {
            Id = connectionId,
            Name = "J04 batch and time filter",
            NormalizedName = "J04 batch and time filter"
        });

        var knownZero = MakeLog("succeeded", now.AddMinutes(-3), now.AddMinutes(-3), now.AddMinutes(-2),
            connectionId, profileId, 0, 0, 0,
            "{\"providerAttempted\":true,\"outcomeKnown\":true}", null);
        knownZero.PromptTokens = 0;
        knownZero.CompletionTokens = 0;
        knownZero.TotalTokens = 0;

        var batch = MakeLog("succeeded", now.AddMinutes(-2), now.AddMinutes(-2), now.AddMinutes(-1),
            connectionId, profileId, 7, 8, 15,
            "{\"providerAttempted\":true,\"submissionState\":\"accepted\",\"outcomeKnown\":true}",
            "{\"batch\":true,\"providerActual\":{\"amount\":3,\"currency\":\"CNY\"}}");
        batch.Purpose = "ai.asr-batch";

        var legacyWithoutInitiatedAt = MakeLog("succeeded", now.AddMinutes(-1), null, null,
            connectionId, profileId, 4, 1, 5,
            "{\"providerAttempted\":true,\"outcomeKnown\":true}", null);
        db.AiRequestLogs.AddRange(knownZero, batch, legacyWithoutInitiatedAt);
        await db.SaveChangesAsync();

        var service = new AiUsageService(db);
        var summary = await service.GetUsageSummaryAsync(now.AddMinutes(-4), now);
        Assert.Equal(2, summary.RequestCount);
        Assert.Equal(2, summary.SuccessCount);
        Assert.Equal(15, summary.TotalTokens);
        Assert.Equal(0, summary.UnknownTokenUsageCount);
        Assert.Equal(60_000d, summary.AverageProviderDurationMs);
        Assert.Equal(60_000d, summary.AverageBatchWaitMs);
        Assert.Contains(summary.CostTotals!, item => item is
            { Basis: AiUsageCostBases.ProviderActual, Currency: "CNY", Amount: 3m });

        var filtered = await service.GetUsageSummaryAsync(
            now.AddMinutes(-4), now, providerConnectionId: connectionId, modelProfileId: profileId,
            purpose: "ai.asr-batch");
        Assert.Equal(1, filtered.RequestCount);
        Assert.Equal(15, filtered.TotalTokens);
        Assert.Null(filtered.AverageProviderDurationMs);
        Assert.Equal(60_000d, filtered.AverageBatchWaitMs);
    }

    private static AiRequestLogEntity MakeLog(
        string status,
        DateTimeOffset startedAt,
        DateTimeOffset? initiatedAt,
        DateTimeOffset? finishedAt,
        Guid connectionId,
        Guid profileId,
        int? promptTokens,
        int? completionTokens,
        int? totalTokens,
        string metadata,
        string? billing) => new()
    {
        Module = "notes",
        Purpose = "ai.text-call",
        SourceObjectType = "test",
        SourceObjectId = Guid.NewGuid().ToString("N"),
        Provider = "sdk",
        Model = "shared-model-name",
        ProviderConnectionId = connectionId,
        ModelProfileId = profileId,
        ModelProfileName = $"Model {profileId.ToString("N")[..8]}",
        CorrelationId = Guid.NewGuid().ToString("N"),
        Status = status,
        AttemptNumber = 1,
        MaxAttempts = 1,
        StartedAt = startedAt,
        InitiatedAt = initiatedAt,
        FinishedAt = finishedAt,
        RequestMessagesJson = "[]",
        RequestPayloadJson = "{}",
        ResponseRawJson = "{}",
        SchemaValidationErrorsJson = "[]",
        PromptTokens = promptTokens,
        CompletionTokens = completionTokens,
        TotalTokens = totalTokens,
        InputHash = "input",
        OutputHash = "output",
        BillingJson = billing,
        MetadataJson = metadata
    };
}
