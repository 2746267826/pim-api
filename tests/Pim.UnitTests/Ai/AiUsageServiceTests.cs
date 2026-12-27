using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Ai;

public class AiUsageServiceTests
{
    [Fact]
    public async Task ListRequestsAsync_FiltersByModuleAndStatus()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.Add(MakeLog("quick-notes", "succeeded", 10));
        db.AiRequestLogs.Add(MakeLog("files", "failed", 3));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var result = await service.ListRequestsAsync(new AiRequestLogFilter(
            From: null, To: null, Module: "quick-notes", Purpose: null, SourceObjectType: null,
            SourceObjectId: null, Model: null, Status: AiRequestStatus.Succeeded, UserId: null));

        Assert.Equal(1, result.TotalCount);
        Assert.Equal("quick-notes", result.Items[0].Module);
        Assert.Equal(AiRequestStatus.Succeeded, result.Items[0].Status);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_GroupsByModulePurposeModelAndStatus()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.Add(MakeLog("quick-notes", "succeeded", 10));
        db.AiRequestLogs.Add(MakeLog("quick-notes", "failed", 5));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var summary = await service.GetUsageSummaryAsync(null, null);

        Assert.Equal(2, summary.RequestCount);
        Assert.Equal(1, summary.SuccessCount);
        Assert.Equal(1, summary.FailureCount);
        Assert.Equal(15, summary.TotalTokens);
        Assert.Contains(summary.ByModule, group => group.GroupKey == "quick-notes" && group.RequestCount == 2);
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "failed" && group.FailureCount == 1);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_IsReadOnlyAndDoesNotRecoverExpiredCalls()
    {
        await using var db = CreateDb();
        var row = MakeLog("ai", "running", 0, startedAt: DateTimeOffset.UtcNow.AddHours(-2),
            initiatedAt: DateTimeOffset.UtcNow.AddHours(-2),
            metadata: """{"providerAttempted":true,"outcomeKnown":false}""");
        row.ExecutionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);
        var saved = await db.AiRequestLogs.AsNoTracking().SingleAsync(item => item.Id == row.Id);

        Assert.Equal(1, summary.PendingCount);
        Assert.Equal("running", saved.Status);
        Assert.Null(saved.FinishedAt);
    }

    [Fact]
    public async Task GetOwnedRequestDetailAsync_DoesNotExposeProtectedBatchCredentialMetadata()
    {
        await using var db = CreateDb();
        var ownerId = Guid.NewGuid();
        var row = MakeLog("ai.connection-test", "incomplete", 0,
            metadata: """{"probe":"asr-batch-single-audio","submissionState":"accepted","batchName":"pim-connection-test-synthetic","credentialSecretProtected":"protected-synthetic-secret"}""");
        row.UserId = ownerId;
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        var detail = await CreateService(db).GetOwnedRequestDetailAsync(row.Id, ownerId);

        Assert.NotNull(detail);
        Assert.Contains("pim-connection-test-synthetic", detail.MetadataJson);
        Assert.DoesNotContain("credentialSecretProtected", detail.MetadataJson);
        Assert.DoesNotContain("protected-synthetic-secret", detail.MetadataJson);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_UsesInitiatedAtAndHalfOpenRange()
    {
        await using var db = CreateDb();
        var boundary = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var requestAtBoundary = MakeLog("ai", "succeeded", 10,
            startedAt: boundary.AddHours(-4), initiatedAt: boundary);
        db.AiRequestLogs.AddRange(
            MakeLog("ai", "succeeded", 10, startedAt: boundary.AddHours(4), initiatedAt: boundary.AddMinutes(-1)),
            requestAtBoundary,
            MakeLog("ai", "succeeded", 10, startedAt: boundary.AddHours(8), initiatedAt: boundary.AddHours(1)),
            MakeLog("ai", "succeeded", 10, startedAt: boundary.AddMinutes(30), initiatedAt: null));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var summary = await service.GetUsageSummaryAsync(boundary, boundary.AddHours(1));
        var requests = await service.ListRequestsAsync(new AiRequestLogFilter(
            From: boundary, To: boundary.AddHours(1), Module: null, Purpose: null,
            SourceObjectType: null, SourceObjectId: null, Model: null, Status: null, UserId: null));

        Assert.Equal(1, summary.RequestCount);
        Assert.Equal(1, summary.SuccessCount);
        Assert.Equal(summary.RequestCount, requests.TotalCount);
        Assert.Equal(requestAtBoundary.Id, Assert.Single(requests.Items).Id);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_SeparatesPendingUnknownCancelledAndConfirmedFailure()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.AddRange(
            MakeLog("ai", "queued", 0),
            MakeLog("ai", "preparing", 0),
            MakeLog("ai", "running", 0),
            MakeLog("ai", "cancelling", 0),
            MakeLog("ai", "incomplete", 0, metadata: "{\"providerAttempted\":true,\"outcomeKnown\":false}"),
            MakeLog("ai", "timed_out", 0, metadata: "{\"providerAttempted\":true,\"outcomeKnown\":false}"),
            MakeLog("ai", "cancelled", 0),
            MakeLog("ai", "failed", 0));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(4, summary.PendingCount);
        Assert.Equal(2, summary.ResultUnknownCount);
        Assert.Equal(1, summary.CancelledCount);
        Assert.Equal(1, summary.ConfirmedFailureCount);
        Assert.Equal(1, summary.ConfirmedRequestCount);
        Assert.Equal(3, summary.RequestCount);
        Assert.Equal(3, summary.NotSubmittedCount);
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "pending" && group.FailureCount == 0);
        Assert.Contains(summary.ByStatus, group => group.GroupKey == "outcome_unknown" && group.FailureCount == 0);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_DoesNotCountSubmittedCancellationAsNotSubmitted()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.Add(MakeLog("ai", "cancelled", 0,
            metadata: "{\"providerAttempted\":true,\"outcomeKnown\":false}"));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(1, summary.SubmittedCount);
        Assert.Equal(1, summary.CancelledCount);
        Assert.Equal(0, summary.NotSubmittedCount);
        Assert.Equal(1, summary.RequestCount);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_SeparatesBatchAcceptanceFromUnknownAndRejectedCreates()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.AddRange(
            MakeLog("ai.asr-batch", "incomplete", 0, initiatedAt: DateTimeOffset.UtcNow,
                metadata: "{\"batch\":true,\"providerAttempted\":true,\"submissionState\":\"unknown\",\"outcomeKnown\":false}"),
            MakeLog("ai.asr-batch", "incomplete", 0, initiatedAt: DateTimeOffset.UtcNow,
                metadata: "{\"batch\":true,\"providerAttempted\":true,\"submissionState\":\"accepted\",\"outcomeKnown\":false}"),
            MakeLog("ai.asr-batch", "failed", 0, initiatedAt: DateTimeOffset.UtcNow,
                metadata: "{\"batch\":true,\"providerAttempted\":true,\"submissionState\":\"rejected\",\"outcomeKnown\":true}"),
            MakeLog("ai.asr-batch", "preparing", 0,
                metadata: "{\"batch\":true,\"providerAttempted\":false,\"submissionState\":\"not_submitted\"}"));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(1, summary.RequestCount);
        Assert.Equal(0, summary.ConfirmedRequestCount);
        Assert.Equal(1, summary.ResultUnknownCount);
        Assert.Equal(1, summary.SubmissionUnknownCount);
        Assert.Equal(2, summary.NotSubmittedCount);
        Assert.Equal(0, summary.ConfirmedFailureCount);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_FiltersByConnectionAndModelProfileAndGroupsCostBasis()
    {
        await using var db = CreateDb();
        var connectionA = Guid.NewGuid();
        var connectionB = Guid.NewGuid();
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var row = MakeLog("ai", "succeeded", 10, connectionId: connectionA, profileId: profileA,
            billing: "{\"rate\":{\"currency\":\"CNY\",\"billing\":\"tokens\",\"inputPerMillion\":1,\"outputPerMillion\":2},\"providerActual\":{\"amount\":3,\"currency\":\"USD\"}}",
            metadata: "{\"providerAttempted\":true}");
        db.AiRequestLogs.AddRange(row,
            MakeLog("ai", "succeeded", 10, connectionId: connectionB, profileId: profileB));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null,
            providerConnectionId: connectionA, modelProfileId: profileA);

        Assert.Equal(1, summary.RequestCount);
        Assert.Contains(summary.CostTotals!, item => item is { Basis: AiUsageCostBases.ConfiguredEstimate, Currency: "CNY" });
        Assert.Contains(summary.CostTotals!, item => item is { Basis: AiUsageCostBases.ProviderActual, Currency: "USD", Amount: 3m });
    }

    [Fact]
    public async Task GetUsageSummaryAsync_SeparatesConnectionsAndProfilesWithTheSameModelName()
    {
        await using var db = CreateDb();
        var connectionA = Guid.NewGuid();
        var connectionB = Guid.NewGuid();
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        db.AiProviderConnections.AddRange(
            new AiProviderConnectionEntity { Id = connectionA, Name = "Connection A" },
            new AiProviderConnectionEntity { Id = connectionB, Name = "Connection B" });
        db.AiRequestLogs.AddRange(
            MakeLog("ai", "succeeded", 10, connectionId: connectionA, profileId: profileA, model: "same-model", profileName: "Model A"),
            MakeLog("ai", "succeeded", 10, connectionId: connectionB, profileId: profileB, model: "same-model", profileName: "Model B"));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(2, summary.ByModel.Count);
        Assert.Equal(new[] { connectionA, connectionB }.OrderBy(id => id),
            summary.ByConnection!.Select(group => group.ProviderConnectionId!.Value).OrderBy(id => id));
        Assert.Equal(new[] { profileA, profileB }.OrderBy(id => id),
            summary.ByModelProfile!.Select(group => group.ModelProfileId!.Value).OrderBy(id => id));
        Assert.Contains(summary.ByConnection, group => group.GroupKey == "Connection A");
        Assert.Contains(summary.ByConnection, group => group.GroupKey == "Connection B");
    }

    [Fact]
    public async Task GetUsageSummaryAsync_UsesCostMeteringCompletenessAndLongTokenTotals()
    {
        await using var db = CreateDb();
        var complete = MakeLog("ai", "succeeded", 12, metadata: "{\"providerAttempted\":true}",
            billing: "{\"rate\":{\"currency\":\"USD\",\"billing\":\"tokens\",\"inputPerMillion\":1,\"outputPerMillion\":2},\"providerActual\":{\"amount\":2,\"currency\":\"CNY\"}}");
        var partial = MakeLog("ai", "succeeded", 0, metadata: "{\"providerAttempted\":true}",
            billing: "{\"rate\":{\"currency\":\"USD\",\"billing\":\"tokens\",\"inputPerMillion\":1,\"outputPerMillion\":2}}");
        partial.PromptTokens = 1_000;
        var first = MakeLog("ai", "succeeded", int.MaxValue, metadata: "{\"providerAttempted\":true}");
        var second = MakeLog("ai", "succeeded", int.MaxValue, metadata: "{\"providerAttempted\":true}");
        db.AiRequestLogs.AddRange(complete, partial, first, second);
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);
        var configured = Assert.Single(summary.CostTotals!.Where(item => item.Basis == AiUsageCostBases.ConfiguredEstimate));

        Assert.Equal(1, configured.CompleteRequestCount);
        Assert.Equal(1, configured.PartialRequestCount);
        Assert.Equal(2L * int.MaxValue + 12, summary.TotalTokens);
        Assert.Null(summary.EstimatedCost);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_IgnoresNonObjectBillingAndMetadataJson()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.Add(MakeLog("ai", "succeeded", 10,
            billing: "[]", metadata: "[]"));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(1, summary.RequestCount);
        Assert.Equal(0, summary.SubmissionUnknownCount);
        Assert.Empty(summary.CostTotals!);
    }

    [Fact]
    public async Task GetUsageSummaryAsync_AggregatesAcrossMultiplePages()
    {
        await using var db = CreateDb();
        db.AiRequestLogs.AddRange(Enumerable.Range(0, 600)
            .Select(_ => MakeLog("ai", "succeeded", 10)));
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetUsageSummaryAsync(null, null);

        Assert.Equal(600, summary.RequestCount);
        Assert.Equal(600, summary.SuccessCount);
        Assert.Equal(6_000, summary.TotalTokens);
        Assert.Equal(600, Assert.Single(summary.ByModule).RequestCount);
        Assert.Equal(600, Assert.Single(summary.ByPurpose).RequestCount);
        Assert.Equal(600, Assert.Single(summary.ByModel).RequestCount);
    }

    private static PimDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new PimDbContext(options);
    }

    private static AiUsageService CreateService(PimDbContext db) => new(db);

    private static AiRequestLogEntity MakeLog(string module, string status, int totalTokens,
        DateTimeOffset? startedAt = null, DateTimeOffset? initiatedAt = null,
        Guid? connectionId = null, Guid? profileId = null,
        string? billing = null, string? metadata = null,
        string? model = null, string? profileName = null) => new()
    {
        Module = module,
        Purpose = $"{module}.test",
        SourceObjectType = "test",
        SourceObjectId = Guid.NewGuid().ToString("N"),
        Provider = "sdk",
        Model = model ?? "pim-default",
        ProviderConnectionId = connectionId,
        ModelProfileId = profileId,
        ModelProfileName = profileName,
        CorrelationId = Guid.NewGuid().ToString("N"),
        Status = status,
        AttemptNumber = 1,
        MaxAttempts = 1,
        StartedAt = startedAt ?? DateTimeOffset.UtcNow,
        InitiatedAt = initiatedAt,
        FinishedAt = status is "succeeded" or "failed" ? (startedAt ?? DateTimeOffset.UtcNow).AddMilliseconds(20) : null,
        DurationMs = status is "succeeded" or "failed" ? 20 : null,
        RequestMessagesJson = "[]",
        RequestPayloadJson = "{}",
        ResponseRawJson = "{}",
        SchemaValidationErrorsJson = "[]",
        PromptTokens = totalTokens == 0 ? null : totalTokens / 2,
        CompletionTokens = totalTokens == 0 ? null : totalTokens - (totalTokens / 2),
        TotalTokens = totalTokens == 0 ? null : totalTokens,
        EstimatedCost = billing is null ? 0.001m : null,
        Currency = billing is null ? "USD" : null,
        BillingJson = billing,
        InputHash = "input",
        OutputHash = "output",
        MetadataJson = metadata ?? (status is "succeeded" or "failed"
            ? "{\"providerAttempted\":true,\"outcomeKnown\":true}"
            : "{}")
    };

}
