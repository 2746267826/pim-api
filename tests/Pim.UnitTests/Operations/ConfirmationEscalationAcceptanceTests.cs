using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Operations;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Operations;
using Xunit;

namespace Pim.UnitTests.Operations;

/// <summary>
/// Q03 acceptance coverage for the published confirmation escalation gate:
/// ordinary, second-level and strict confirmation paths, rejection of
/// under-privileged confirmations, and wrong-user / expired rejection on the
/// escalated paths. Exercises the real <see cref="OperationConfirmationService"/>
/// state machine against EF Core persistence (not string or HTTP-code checks).
/// </summary>
public class ConfirmationEscalationAcceptanceTests
{
    private static readonly Guid OwnerId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid OtherUserId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private static PimDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new PimDbContext(options);
    }

    private static async Task<OperationConfirmationDto> CreatePendingAsync(
        OperationConfirmationService service,
        bool requiresSecondLevel = false,
        bool requiresStrict = false,
        Guid? requestedBy = null,
        bool expired = false,
        string correlationId = "q03")
    {
        return await service.CreateAsync(new CreateOperationConfirmationRequest(
            requestedBy ?? OwnerId,
            "outlook.write",
            "Q03 escalation acceptance operation",
            OperationRiskLevel.High,
            "web",
            "{}",
            "{}",
            expired ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddMinutes(30),
            correlationId,
            RequiresSecondLevelConfirmation: requiresSecondLevel,
            RequiresStrictConfirmation: requiresStrict));
    }

    private static async Task<string> PersistedStatusAsync(PimDbContext db, Guid id)
    {
        var entity = await db.OperationConfirmations.AsNoTracking().SingleAsync(c => c.Id == id);
        return entity.Status;
    }

    [Fact]
    public async Task OrdinaryRecord_ConfirmsViaBasicConfirmation()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);
        var created = await CreatePendingAsync(service, correlationId: "q03-ordinary-basic");

        Assert.False(created.RequiresSecondLevelConfirmation);
        Assert.False(created.RequiresStrictConfirmation);

        var confirmed = await service.ConfirmAsync(created.Id, OwnerId);

        Assert.Equal(OperationConfirmationStatus.Confirmed, confirmed.Status);
        Assert.NotNull(confirmed.ConfirmedAt);
        Assert.Equal(OperationConfirmationStatus.Confirmed.ToString(), await PersistedStatusAsync(db, created.Id));
    }

    [Fact]
    public async Task SecondLevelRecord_BasicConfirmationRejectedThenSecondLevelConfirms()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);
        var created = await CreatePendingAsync(service, requiresSecondLevel: true, correlationId: "q03-second-level");

        Assert.True(created.RequiresSecondLevelConfirmation);
        Assert.False(created.RequiresStrictConfirmation);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmAsync(created.Id, OwnerId));

        Assert.Equal(3010, error.ErrorCode);
        Assert.Equal(OperationConfirmationStatus.Pending.ToString(), await PersistedStatusAsync(db, created.Id));

        var confirmed = await service.ConfirmSecondLevelAsync(created.Id, OwnerId);

        Assert.Equal(OperationConfirmationStatus.Confirmed, confirmed.Status);
        Assert.NotNull(confirmed.ConfirmedAt);
        Assert.Equal(OperationConfirmationStatus.Confirmed.ToString(), await PersistedStatusAsync(db, created.Id));
    }

    [Fact]
    public async Task StrictRecord_BasicAndSecondLevelRejectedThenStrictConfirms()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);
        var created = await CreatePendingAsync(service, requiresStrict: true, correlationId: "q03-strict");

        Assert.False(created.RequiresSecondLevelConfirmation);
        Assert.True(created.RequiresStrictConfirmation);

        var basicError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmAsync(created.Id, OwnerId));
        Assert.Equal(3009, basicError.ErrorCode);
        Assert.Equal(OperationConfirmationStatus.Pending.ToString(), await PersistedStatusAsync(db, created.Id));

        var secondLevelError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmSecondLevelAsync(created.Id, OwnerId));
        Assert.Equal(3009, secondLevelError.ErrorCode);
        Assert.Equal(OperationConfirmationStatus.Pending.ToString(), await PersistedStatusAsync(db, created.Id));

        var confirmed = await service.ConfirmStrictAsync(created.Id, OwnerId);

        Assert.Equal(OperationConfirmationStatus.Confirmed, confirmed.Status);
        Assert.NotNull(confirmed.ConfirmedAt);
        Assert.Equal(OperationConfirmationStatus.Confirmed.ToString(), await PersistedStatusAsync(db, created.Id));
    }

    [Fact]
    public async Task StrictAndSecondLevelRecord_OnlyStrictConfirmationSucceeds()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);
        var created = await CreatePendingAsync(
            service, requiresSecondLevel: true, requiresStrict: true, correlationId: "q03-strict-and-second");

        Assert.True(created.RequiresSecondLevelConfirmation);
        Assert.True(created.RequiresStrictConfirmation);

        var basicError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmAsync(created.Id, OwnerId));
        Assert.Equal(3009, basicError.ErrorCode);

        var secondLevelError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmSecondLevelAsync(created.Id, OwnerId));
        Assert.Equal(3009, secondLevelError.ErrorCode);
        Assert.Equal(OperationConfirmationStatus.Pending.ToString(), await PersistedStatusAsync(db, created.Id));

        var confirmed = await service.ConfirmStrictAsync(created.Id, OwnerId);

        Assert.Equal(OperationConfirmationStatus.Confirmed, confirmed.Status);
        Assert.Equal(OperationConfirmationStatus.Confirmed.ToString(), await PersistedStatusAsync(db, created.Id));
    }

    [Fact]
    public async Task HigherConfirmationMode_SatisfiesLowerRequirement()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);

        var ordinary = await CreatePendingAsync(service, correlationId: "q03-ordinary-via-second");
        var ordinaryConfirmed = await service.ConfirmSecondLevelAsync(ordinary.Id, OwnerId);
        Assert.Equal(OperationConfirmationStatus.Confirmed, ordinaryConfirmed.Status);

        var secondLevel = await CreatePendingAsync(service, requiresSecondLevel: true, correlationId: "q03-second-via-strict");
        var secondLevelConfirmed = await service.ConfirmStrictAsync(secondLevel.Id, OwnerId);
        Assert.Equal(OperationConfirmationStatus.Confirmed, secondLevelConfirmed.Status);

        Assert.Equal(OperationConfirmationStatus.Confirmed.ToString(), await PersistedStatusAsync(db, ordinary.Id));
        Assert.Equal(OperationConfirmationStatus.Confirmed.ToString(), await PersistedStatusAsync(db, secondLevel.Id));
    }

    [Fact]
    public async Task EscalatedPaths_RejectWrongUserAndKeepRecordPending()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);

        var strict = await CreatePendingAsync(service, requiresStrict: true, correlationId: "q03-strict-wrong-user");
        var strictError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmStrictAsync(strict.Id, OtherUserId));
        Assert.Equal(3005, strictError.ErrorCode);

        var secondLevel = await CreatePendingAsync(service, requiresSecondLevel: true, correlationId: "q03-second-wrong-user");
        var secondLevelError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmSecondLevelAsync(secondLevel.Id, OtherUserId));
        Assert.Equal(3005, secondLevelError.ErrorCode);

        Assert.Equal(2, await db.OperationConfirmations.CountAsync(c => c.Status == OperationConfirmationStatus.Pending.ToString()));
    }

    [Fact]
    public async Task EscalatedPaths_RejectExpiredRecordsAndPersistExpiredStatus()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);

        var strict = await CreatePendingAsync(service, requiresStrict: true, expired: true, correlationId: "q03-strict-expired");
        var strictError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmStrictAsync(strict.Id, OwnerId));
        Assert.Equal(3004, strictError.ErrorCode);
        Assert.Equal(OperationConfirmationStatus.Expired.ToString(), await PersistedStatusAsync(db, strict.Id));

        var secondLevel = await CreatePendingAsync(service, requiresSecondLevel: true, expired: true, correlationId: "q03-second-expired");
        var secondLevelError = await Assert.ThrowsAsync<DomainException>(
            () => service.ConfirmSecondLevelAsync(secondLevel.Id, OwnerId));
        Assert.Equal(3004, secondLevelError.ErrorCode);
        Assert.Equal(OperationConfirmationStatus.Expired.ToString(), await PersistedStatusAsync(db, secondLevel.Id));
    }

    [Fact]
    public async Task EscalatedRecord_CanStillBeRejected()
    {
        await using var db = CreateDb();
        var service = new OperationConfirmationService(db);
        var created = await CreatePendingAsync(service, requiresStrict: true, correlationId: "q03-strict-reject");

        var rejected = await service.RejectAsync(created.Id, OwnerId);

        Assert.Equal(OperationConfirmationStatus.Rejected, rejected.Status);
        Assert.Equal(OperationConfirmationStatus.Rejected.ToString(), await PersistedStatusAsync(db, created.Id));
    }
}
