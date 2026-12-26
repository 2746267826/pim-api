using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Xunit;

namespace Pim.UnitTests.Calendar;

public class CalendarRecurrenceServiceTests
{
    private static readonly Guid UserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private sealed class FixedUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId { get; } = id;
        public string? Role => "user";
    }

    private static PimDbContext CreateDb(string? databaseName = null)
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var opts = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(databaseName ?? $"cal-rec-{Guid.NewGuid()}")
            .Options;
        return new PimDbContext(opts);
    }

    private static CalendarEntity SeedCal(PimDbContext db)
    {
        var cal = new CalendarEntity { UserId = UserId, Name = "Test", Kind = "calendar" };
        db.Set<CalendarEntity>().Add(cal);
        return cal;
    }

    private static CalendarService Svc(PimDbContext db)
        => new(db, new FixedUser(UserId), new RecurrenceService(NullLogger<RecurrenceService>.Instance));

    private static DateTimeOffset D(int y, int m, int d, int h = 10) => new(y, m, d, h, 0, 0, TimeSpan.Zero);

    // 3.2 create series (RRule+IsSeriesMaster)
    [Fact]
    public async Task CreateSeries_WithRRule_SetsIsSeriesMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var resp = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);

        Assert.True(resp.IsSeriesMaster);
        Assert.False(resp.IsException);
        Assert.Equal("FREQ=WEEKLY;COUNT=4", resp.RRule);

        var e = await db.Set<EventEntity>().SingleAsync();
        Assert.True(e.IsSeriesMaster);
        Assert.False(e.IsException);
        Assert.Null(e.SeriesMasterId);
    }

    [Fact]
    public async Task CreateSeries_ExplicitIsSeriesMasterFalse_WithRRule_StillMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var resp = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly2", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2",
            IsSeriesMaster: false), default);

        Assert.True(resp.IsSeriesMaster);
    }

    // IsException requires master + recurrenceId
    [Fact]
    public async Task CreateException_MissingMasterOrRecurrence_Throws()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        await Assert.ThrowsAsync<DomainException>(() => svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: null, RecurrenceId: null), default));

        await Assert.ThrowsAsync<DomainException>(() => svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: Guid.NewGuid(), RecurrenceId: null), default));
    }

    [Fact]
    public async Task CreateException_Success()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Master", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);

        var recId = D(2026, 1, 12).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);

        Assert.True(ex.IsException);
        Assert.False(ex.IsSeriesMaster);
        Assert.Equal(master.Id, ex.SeriesMasterId);
        Assert.Equal(recId, ex.RecurrenceId);
        Assert.Null(ex.RRule);
    }

    // edit single occurrence -> creates exception (scope=this)
    [Fact]
    public async Task EditSingleOccurrence_ScopeThis_CreatesException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);

        var recId = D(2026, 1, 12).ToString("O");
        var syntheticId = RecurrenceService.DeriveOccurrenceId(master.Id, D(2026, 1, 12));
        var updated = await svc.UpdateEventAsync(syntheticId, new UpdateEventRequest(
            cal.Id, "Rescheduled", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            RecurrenceId: recId), "this", master.Id, master.UpdatedAt, default);

        Assert.True(updated.IsException);
        Assert.Equal(master.Id, updated.SeriesMasterId);
        Assert.Equal(recId, updated.RecurrenceId);
        // Ensure master not modified
        var masterEntity = await db.Set<EventEntity>().FirstAsync(e => e.Id == master.Id);
        Assert.Equal("Weekly", masterEntity.Title);

        // Second edit same occurrence should update existing exception, not duplicate
        var updated2 = await svc.UpdateEventAsync(updated.Id, new UpdateEventRequest(
            cal.Id, "Rescheduled2", null, null, D(2026, 1, 12, 14), D(2026, 1, 12, 15), null,
            RecurrenceId: recId), "this", master.Id, updated.UpdatedAt, default);
        Assert.Equal(updated.Id, updated2.Id);
        Assert.Equal("Rescheduled2", updated2.Title);
        Assert.Equal(1, await db.Set<EventEntity>().CountAsync(e => e.IsException && e.SeriesMasterId == master.Id && e.RecurrenceId == recId));
    }

    // cancel single -> creates CANCELLED exception (via Create with exception crossing, and via Delete scope=this)
    [Fact]
    public async Task CancelSingle_ViaCreateExceptionWithCancelled_OverlayMarksCancelled()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);

        var recId = D(2026, 1, 19).ToString("O");
        // Create exception entity directly then set CANCELLED status via DB to simulate Cancel
        var masterEnt = await db.Set<EventEntity>().SingleAsync(e => e.Id == master.Id);
        var cancelledEx = new EventEntity
        {
            CalendarId = cal.Id,
            Uid = masterEnt.Uid,
            Title = "Cancelled",
            DtStart = D(2026, 1, 19),
            DtEnd = D(2026, 1, 19).AddHours(1),
            IsException = true,
            SeriesMasterId = master.Id,
            RecurrenceId = recId,
            Status = "CANCELLED",
        };
        db.Set<EventEntity>().Add(cancelledEx);
        await db.SaveChangesAsync();

        var expanded = await svc.GetEventsAsync(D(2026, 1, 1), D(2026, 2, 1), default);
        var occ = expanded.First(e => e.RecurrenceId == recId);
        Assert.True(occ.IsException);
        Assert.True(occ.IsCancelled);
        Assert.Equal("CANCELLED", occ.Status);
    }

    // edit series -> updates master (scope=series)
    [Fact]
    public async Task EditSeries_ScopeSeries_UpdatesMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);

        var updated = await svc.UpdateEventAsync(master.Id, new UpdateEventRequest(
            cal.Id, "Weekly Renamed", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), "series", default);

        Assert.Equal(master.Id, updated.Id);
        Assert.Equal("Weekly Renamed", updated.Title);
        Assert.True(updated.IsSeriesMaster);
        Assert.Equal(0, await db.Set<EventEntity>().CountAsync(e => e.IsException));
    }

    [Fact]
    public async Task EditSeries_FromSyntheticOccurrence_ChangesMetadataWithoutMovingMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var masterStart = D(2026, 1, 5);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, masterStart, masterStart.AddHours(1),
            "FREQ=WEEKLY;COUNT=4"), default);
        var occurrenceStart = D(2026, 1, 12);
        var syntheticId = RecurrenceService.DeriveOccurrenceId(master.Id, occurrenceStart);

        var updated = await svc.UpdateEventAsync(
            syntheticId,
            new UpdateEventRequest(
                cal.Id, "Renamed weekly", null, null,
                occurrenceStart, occurrenceStart.AddHours(1),
                "FREQ=WEEKLY;COUNT=4",
                RecurrenceId: occurrenceStart.ToString("O")),
            "series",
            master.Id,
            default);

        Assert.Equal(master.Id, updated.Id);
        var persisted = await db.Set<EventEntity>().SingleAsync(e => e.Id == master.Id);
        Assert.Equal("Renamed weekly", persisted.Title);
        Assert.Equal(masterStart, persisted.DtStart);
        Assert.Equal(masterStart.AddHours(1), persisted.DtEnd);
    }

    // delete single -> cancelled exception (scope=this)
    [Fact]
    public async Task DeleteSingle_ScopeThis_CreatesCancelledException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);

        var recId = D(2026, 1, 12).ToString("O");
        await svc.DeleteEventAsync(master.Id, "this", recId, default);

        var masterStill = await db.Set<EventEntity>().FirstOrDefaultAsync(e => e.Id == master.Id);
        Assert.NotNull(masterStill);
        Assert.Null(masterStill.DeletedAt);

        var ex = await db.Set<EventEntity>().SingleAsync(e => e.IsException && e.SeriesMasterId == master.Id && e.RecurrenceId == recId);
        Assert.Equal("CANCELLED", ex.Status);

        var expanded = await svc.GetEventsAsync(D(2026, 1, 1), D(2026, 2, 1), default);
        var occ = expanded.First(e => e.RecurrenceId == recId);
        Assert.True(occ.IsCancelled);
    }

    [Fact]
    public async Task DeleteSingle_ScopeThis_ExistingException_MarksCancelled()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);
        var masterVersionBeforeCancel = await db.Set<EventEntity>()
            .Where(item => item.Id == master.Id).Select(item => item.UpdatedAt).SingleAsync();

        await svc.DeleteEventAsync(ex.Id, "this", recId, master.Id, default);
        var updatedEx = await db.Set<EventEntity>().FirstAsync(e => e.Id == ex.Id);
        Assert.Equal("CANCELLED", updatedEx.Status);
        var masterVersionAfterCancel = await db.Set<EventEntity>()
            .Where(e => e.Id == master.Id).Select(e => e.UpdatedAt).SingleAsync();
        Assert.True(masterVersionAfterCancel > masterVersionBeforeCancel);
    }

    [Fact]
    public async Task DeleteScopeThis_StoredException_RejectsDifferentOriginalMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var firstMaster = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "First weekly series", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var secondMaster = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Second weekly series", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recurrenceId = D(2026, 1, 12).ToString("O");
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Stored exception", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: firstMaster.Id, RecurrenceId: recurrenceId), default);

        await Assert.ThrowsAsync<DomainException>(() => svc.DeleteEventAsync(
            exception.Id, "this", recurrenceId, secondMaster.Id, default));
        await Assert.ThrowsAsync<DomainException>(() => svc.DeleteEventAsync(
            exception.Id, "this", D(2026, 1, 19).ToString("O"), firstMaster.Id, default));

        Assert.Equal("CONFIRMED", (await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id)).Status);
        Assert.Empty(await db.Set<EventEntity>().Where(item => item.IsException && item.SeriesMasterId == secondMaster.Id).ToListAsync());
    }

    [Fact]
    public async Task DeleteScopeThis_StoredException_RejectsRecurrenceOutsideCurrentRule()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly series", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var outsideRuleOccurrence = D(2026, 1, 19);
        var recurrenceId = outsideRuleOccurrence.ToString("O");
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Stale exception", null, null, outsideRuleOccurrence.AddHours(1), outsideRuleOccurrence.AddHours(2), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recurrenceId), default);

        await Assert.ThrowsAsync<DomainException>(() => svc.DeleteEventAsync(
            exception.Id, "this", recurrenceId, master.Id, default));

        Assert.Equal("CONFIRMED", (await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id)).Status);
    }

    [Fact]
    public async Task DeleteScopeThis_SyntheticOccurrence_RejectsWrongMasterAndOutOfRuleRecurrence()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var firstMaster = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "First weekly series", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var secondMaster = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Second weekly series", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var inRuleOccurrence = D(2026, 1, 12);
        var syntheticId = RecurrenceService.DeriveOccurrenceId(firstMaster.Id, inRuleOccurrence);
        var inRuleRecurrenceId = inRuleOccurrence.ToString("O");

        await Assert.ThrowsAsync<DomainException>(() => svc.DeleteEventAsync(
            syntheticId, "this", inRuleRecurrenceId, secondMaster.Id, default));

        var outsideRuleOccurrence = D(2026, 1, 19);
        await Assert.ThrowsAsync<DomainException>(() => svc.DeleteEventAsync(
            firstMaster.Id, "this", outsideRuleOccurrence.ToString("O"), firstMaster.Id, default));

        Assert.Empty(await db.Set<EventEntity>().Where(item => item.IsException).ToListAsync());
        Assert.Null((await db.Set<EventEntity>().SingleAsync(item => item.Id == firstMaster.Id)).DeletedAt);
    }

    [Fact]
    public async Task DeleteException_ConcurrentSeriesVersionChangeRejectsStaleSave()
    {
        var databaseName = $"cal-rec-{Guid.NewGuid()}";
        Guid masterId;
        Guid exceptionId;
        Guid calendarId;
        string recurrenceId;
        DateTimeOffset seriesVersion;

        await using (var setupDb = CreateDb(databaseName))
        {
            var calendar = SeedCal(setupDb);
            await setupDb.SaveChangesAsync();
            var setupService = Svc(setupDb);
            var master = await setupService.CreateEventAsync(new CreateEventRequest(
                calendar.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
            var occurrence = D(2026, 1, 12);
            recurrenceId = occurrence.ToString("O");
            var exception = await setupService.CreateEventAsync(new CreateEventRequest(
                calendar.Id, "Occurrence", null, null, occurrence.AddHours(1), occurrence.AddHours(2), null,
                IsException: true, SeriesMasterId: master.Id, RecurrenceId: recurrenceId), default);
            masterId = master.Id;
            exceptionId = exception.Id;
            calendarId = calendar.Id;
            seriesVersion = await setupDb.Set<EventEntity>()
                .Where(item => item.Id == masterId)
                .Select(item => item.UpdatedAt)
                .SingleAsync();
        }

        await using var deleteDb = CreateDb(databaseName);
        await deleteDb.Set<EventEntity>().SingleAsync(item => item.Id == masterId);
        var staleException = await deleteDb.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId);
        var deleteService = Svc(deleteDb);

        await using (var updateDb = CreateDb(databaseName))
        {
            var currentException = await updateDb.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId);
            await Svc(updateDb).UpdateEventAsync(
                exceptionId,
                new UpdateEventRequest(
                    calendarId, "Updated before stale delete", currentException.Description, currentException.Location,
                    currentException.DtStart, currentException.DtEnd, null, RecurrenceId: recurrenceId),
                "this", masterId, seriesVersion, default);
        }

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => deleteService.DeleteEventAsync(
            staleException.Id, "this", recurrenceId, masterId, default));

        await using var verifyDb = CreateDb(databaseName);
        var persisted = await verifyDb.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId);
        Assert.Equal("Updated before stale delete", persisted.Title);
        Assert.Equal("CONFIRMED", persisted.Status);
    }

    [Fact]
    public async Task DeleteStoredException_AdvancesMasterVersion()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);
        var masterVersionBeforeDelete = await db.Set<EventEntity>()
            .Where(item => item.Id == master.Id).Select(item => item.UpdatedAt).SingleAsync();

        await svc.DeleteEventAsync(exception.Id, default);

        var masterVersionAfterDelete = await db.Set<EventEntity>()
            .Where(e => e.Id == master.Id).Select(e => e.UpdatedAt).SingleAsync();
        Assert.True(masterVersionAfterDelete > masterVersionBeforeDelete);
        Assert.NotNull(await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.Id == exception.Id).Select(e => e.DeletedAt).SingleAsync());
    }

    [Fact]
    public async Task DeleteSingle_OffsetRecurrenceId_MatchesStoredUtcException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);

        await svc.DeleteEventAsync(master.Id, "this", "2026-01-12T18:00:00+08:00", default);

        var updatedEx = await db.Set<EventEntity>().FirstAsync(e => e.Id == ex.Id);
        Assert.Equal("CANCELLED", updatedEx.Status);
        Assert.Equal(1, await db.Set<EventEntity>()
            .CountAsync(e => e.IsException && e.SeriesMasterId == master.Id));
    }

    [Fact]
    public async Task UpdateSingle_OffsetRecurrenceId_MatchesLegacyStoredOffsetException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var legacy = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Legacy", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id,
            RecurrenceId: "2026-01-12T18:00:00+08:00"), default);
        var legacyEntity = await db.Set<EventEntity>().SingleAsync(e => e.Id == legacy.Id);
        legacyEntity.RecurrenceId = "2026-01-12T18:00:00+08:00";
        await db.SaveChangesAsync();

        var updated = await svc.UpdateEventAsync(legacy.Id, new UpdateEventRequest(
            cal.Id, "Updated", null, null, D(2026, 1, 12, 12), D(2026, 1, 12, 13), null,
            RecurrenceId: "2026-01-12T10:00:00.0000000Z"), "this", master.Id, legacy.UpdatedAt, default);

        Assert.Equal(legacy.Id, updated.Id);
        Assert.Equal("Updated", updated.Title);
        Assert.Equal(1, await db.Set<EventEntity>()
            .CountAsync(e => e.IsException && e.SeriesMasterId == master.Id));
    }

    [Fact]
    public async Task DeleteSingle_OffsetRecurrenceId_MatchesLegacyStoredOffsetException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var legacy = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Legacy", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id,
            RecurrenceId: "2026-01-12T18:00:00+08:00"), default);
        var legacyEntity = await db.Set<EventEntity>().SingleAsync(e => e.Id == legacy.Id);
        legacyEntity.RecurrenceId = "2026-01-12T18:00:00+08:00";
        await db.SaveChangesAsync();

        await svc.DeleteEventAsync(master.Id, "this", "2026-01-12T10:00:00.0000000Z", default);

        var updated = await db.Set<EventEntity>().SingleAsync(e => e.Id == legacy.Id);
        Assert.Equal("CANCELLED", updated.Status);
        Assert.Equal(1, await db.Set<EventEntity>()
            .CountAsync(e => e.IsException && e.SeriesMasterId == master.Id));
    }

    // delete series -> soft-delete master + exceptions
    [Fact]
    public async Task DeleteSeries_SoftDeletesMasterAndExceptions()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);

        await svc.DeleteEventAsync(master.Id, "series", default);
        var m = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == master.Id);
        Assert.NotNull(m.DeletedAt);
        var e2 = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.IsException);
        Assert.NotNull(e2.DeletedAt);

        // No scope (default) also cascades
        await using var db2 = CreateDb();
        var cal2 = SeedCal(db2);
        await db2.SaveChangesAsync();
        var svc2 = Svc(db2);
        var master2 = await svc2.CreateEventAsync(new CreateEventRequest(
            cal2.Id, "Weekly2", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var recId2 = D(2026, 1, 12).ToString("O");
        await svc2.CreateEventAsync(new CreateEventRequest(
            cal2.Id, "Ex2", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master2.Id, RecurrenceId: recId2), default);
        await svc2.DeleteEventAsync(master2.Id, default);
        Assert.NotNull((await db2.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == master2.Id)).DeletedAt);
        Assert.NotNull((await db2.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.IsException)).DeletedAt);
    }

    // GetEvents filters legacy occurrences
    [Fact]
    public async Task GetEvents_FiltersLegacyOccurrenceRows()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        db.Set<EventEntity>().Add(new EventEntity
        {
            CalendarId = cal.Id,
            Calendar = cal,
            Uid = "legacy-uid",
            Title = "Legacy occurrence",
            DtStart = D(2026, 1, 10),
            DtEnd = D(2026, 1, 10).AddHours(1),
            OutlookEventType = "occurrence",
            IsSeriesMaster = false,
            SeriesMasterId = null,
            IsException = false,
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            CalendarId = cal.Id,
            Calendar = cal,
            Uid = "normal-uid",
            Title = "Normal",
            DtStart = D(2026, 1, 11),
            DtEnd = D(2026, 1, 11).AddHours(1),
        });
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var events = await svc.GetEventsAsync(D(2026, 1, 1), D(2026, 1, 31), default);
        Assert.DoesNotContain(events, e => e.Title == "Legacy occurrence");
        Assert.Contains(events, e => e.Title == "Normal");
    }

    [Fact]
    public async Task GetEvents_UsesExpandEventsV2_IsCancelledDerivedCorrectly()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var recId = D(2026, 1, 12).ToString("O");
        // Create exception then mark cancelled via delete
        await svc.DeleteEventAsync(master.Id, "this", recId, default);
        var expanded = await svc.GetEventsAsync(D(2026, 1, 1), D(2026, 1, 31), default);
        var cancelled = expanded.First(e => e.RecurrenceId == recId);
        Assert.True(cancelled.IsCancelled);
        Assert.True(cancelled.IsException);
    }

    // --- Fix findings: validation, status preservation, DTO nullable, clock, delete cascade ---

    [Fact]
    public async Task UpdateScopeThis_MismatchedSeriesMasterId_Throws()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var fakeMaster = Guid.NewGuid();
        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(master.Id, new UpdateEventRequest(
            cal.Id, "Bad", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            SeriesMasterId: fakeMaster, RecurrenceId: recId), "this", default));
    }

    [Fact]
    public async Task UpdateScopeThis_Exception_RejectsRecurrenceRemovedFromMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recurrenceId = D(2026, 1, 12).ToString("O");
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Occurrence title", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recurrenceId), default);
        var shortenedSeries = await svc.UpdateEventAsync(master.Id, new UpdateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=1"), default);

        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(
            exception.Id, new UpdateEventRequest(
                cal.Id, "Must not update", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
                RecurrenceId: recurrenceId),
            "this", master.Id, shortenedSeries.UpdatedAt, default));

        Assert.Equal("Occurrence title", (await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id)).Title);
    }

    [Fact]
    public async Task UpdateScopeThis_StoredException_RejectsDifferentOriginalMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var differentMaster = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Other weekly series", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recurrenceId = D(2026, 1, 12).ToString("O");
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Occurrence title", "Keep occurrence description", null,
            D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recurrenceId), default);
        var masterVersion = await db.Set<EventEntity>()
            .Where(item => item.Id == master.Id)
            .Select(item => item.UpdatedAt)
            .SingleAsync();

        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(
            exception.Id,
            new UpdateEventRequest(
                cal.Id, "Must not update", "Keep occurrence description", null,
                D(2026, 1, 12, 11), D(2026, 1, 12, 12), null, RecurrenceId: recurrenceId),
            "this", differentMaster.Id, default));

        var persistedException = await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id);
        Assert.Equal("Occurrence title", persistedException.Title);
        Assert.Equal("Keep occurrence description", persistedException.Description);
        Assert.Equal(masterVersion, await db.Set<EventEntity>()
            .Where(item => item.Id == master.Id)
            .Select(item => item.UpdatedAt)
            .SingleAsync());
    }

    [Fact]
    public async Task UpdateScopeThis_ExistingException_UsesSeriesVersionWhenOriginalMasterIsProvided()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Occurrence title", "Occurrence description", null,
            D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);

        var masterEntity = await db.Set<EventEntity>().SingleAsync(e => e.Id == master.Id);
        var exceptionEntity = await db.Set<EventEntity>().SingleAsync(e => e.Id == exception.Id);
        masterEntity.UpdatedAt = D(2026, 1, 1, 8);
        exceptionEntity.UpdatedAt = D(2026, 1, 1, 9);
        await db.SaveChangesAsync();
        var masterVersionBeforeUpdate = masterEntity.UpdatedAt;

        var request = new UpdateEventRequest(
            cal.Id, "Edited occurrence", "Occurrence description", null,
            D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            RecurrenceId: recId);

        var snapshot = await svc.GetEventAsync(exception.Id);
        Assert.Equal(masterEntity.UpdatedAt, snapshot.UpdatedAt);
        var listedSnapshot = (await svc.GetEventsAsync(D(2026, 1, 1), D(2026, 1, 31), default))
            .Single(item => item.Id == exception.Id);
        Assert.Equal(masterEntity.UpdatedAt, listedSnapshot.UpdatedAt);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.UpdateEventAsync(
            exception.Id, request, "this", master.Id, exceptionEntity.UpdatedAt, default));
        Assert.Equal("Occurrence title", exceptionEntity.Title);

        var updated = await svc.UpdateEventAsync(
            exception.Id, request, "this", master.Id, snapshot.UpdatedAt, default);

        Assert.Equal(exception.Id, updated.Id);
        Assert.Equal("Edited occurrence", updated.Title);
        Assert.Equal("Weekly", masterEntity.Title);
        Assert.True(masterEntity.UpdatedAt > masterVersionBeforeUpdate);
        Assert.Equal(masterEntity.UpdatedAt, updated.UpdatedAt);
    }

    [Fact]
    public async Task UpdateScopeThis_SyntheticOccurrence_RejectsNonSeriesOriginalEvent()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var single = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Single event", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), null), default);
        var occurrenceStart = D(2026, 1, 12);
        var syntheticId = RecurrenceService.DeriveOccurrenceId(single.Id, occurrenceStart);
        var request = new UpdateEventRequest(
            cal.Id, "Must not change", null, null,
            occurrenceStart, occurrenceStart.AddHours(1), null,
            RecurrenceId: occurrenceStart.ToString("O"));

        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(
            syntheticId, request, "this", single.Id, single.UpdatedAt, default));

        Assert.Equal("Single event", (await db.Set<EventEntity>().SingleAsync(e => e.Id == single.Id)).Title);
        Assert.Empty(await db.Set<EventEntity>().Where(e => e.IsException).ToListAsync());
    }

    [Fact]
    public async Task UpdateScopeThis_StoredNonSeriesEvent_RejectsUnrelatedOriginalEvent()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var single = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Single event", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), null), default);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var request = new UpdateEventRequest(
            cal.Id, "Must not change", null, null,
            D(2026, 1, 5), D(2026, 1, 5).AddHours(1), null,
            RecurrenceId: D(2026, 1, 12).ToString("O"));

        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(
            single.Id, request, "this", master.Id, single.UpdatedAt, default));

        Assert.Equal("Single event", (await db.Set<EventEntity>().SingleAsync(e => e.Id == single.Id)).Title);
        Assert.Empty(await db.Set<EventEntity>().Where(e => e.IsException).ToListAsync());
    }

    [Fact]
    public async Task UpdateScopeThis_SyntheticOccurrence_RejectsOccurrenceOutsideSeries()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var outsideOccurrence = D(2026, 1, 19);
        var syntheticId = RecurrenceService.DeriveOccurrenceId(master.Id, outsideOccurrence);
        var request = new UpdateEventRequest(
            cal.Id, "Must not create", null, null,
            outsideOccurrence, outsideOccurrence.AddHours(1), null,
            RecurrenceId: outsideOccurrence.ToString("O"));

        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(
            syntheticId, request, "this", master.Id, master.UpdatedAt, default));

        Assert.Empty(await db.Set<EventEntity>().Where(e => e.IsException).ToListAsync());
    }

    [Fact]
    public async Task UpdateScopeThis_MasterId_RejectsOccurrenceOutsideSeries()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var outsideOccurrence = D(2026, 1, 19);
        var request = new UpdateEventRequest(
            cal.Id, "Must not create", null, null,
            outsideOccurrence, outsideOccurrence.AddHours(1), null,
            RecurrenceId: outsideOccurrence.ToString("O"));

        await Assert.ThrowsAsync<DomainException>(() => svc.UpdateEventAsync(
            master.Id, request, "this", master.Id, master.UpdatedAt, default));

        Assert.Empty(await db.Set<EventEntity>().Where(e => e.IsException).ToListAsync());
    }

    [Fact]
    public async Task ExceptionChangesAdvanceMasterVersionAndMasterSnapshotCannotReplaceException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recurrenceId = D(2026, 1, 12).ToString("O");
        var originalMasterVersion = master.UpdatedAt;
        var exception = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Occurrence", "keep occurrence description", null,
            D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recurrenceId), default);
        var currentMasterVersion = await db.Set<EventEntity>()
            .Where(item => item.Id == master.Id).Select(item => item.UpdatedAt).SingleAsync();

        Assert.True(currentMasterVersion > originalMasterVersion);

        var staleMasterRequest = new UpdateEventRequest(
            cal.Id, "Stale title", "master description", null,
            D(2026, 1, 12, 9), D(2026, 1, 12, 10), null,
            RecurrenceId: recurrenceId);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.UpdateEventAsync(
            master.Id, staleMasterRequest, "this", master.Id, originalMasterVersion, default));

        var exceptionEntity = await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id);
        Assert.Equal("Occurrence", exceptionEntity.Title);
        Assert.Equal("keep occurrence description", exceptionEntity.Description);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.UpdateEventAsync(
            master.Id, staleMasterRequest, "this", master.Id, currentMasterVersion, default));

        exceptionEntity = await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id);
        Assert.Equal("Occurrence", exceptionEntity.Title);
        Assert.Equal("keep occurrence description", exceptionEntity.Description);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.UpdateEventAsync(
            master.Id, staleMasterRequest, "this", master.Id, expectedUpdatedAt: null, ct: default));

        exceptionEntity = await db.Set<EventEntity>().SingleAsync(item => item.Id == exception.Id);
        Assert.Equal("Occurrence", exceptionEntity.Title);
        Assert.Equal("keep occurrence description", exceptionEntity.Description);
    }

    [Fact]
    public async Task ConcurrentExceptionUpdatesUseMasterVersionAcrossContexts()
    {
        var databaseName = $"cal-rec-{Guid.NewGuid()}";
        Guid masterId;
        Guid firstExceptionId;
        Guid secondExceptionId;
        DateTimeOffset seriesVersion;

        await using (var setupDb = CreateDb(databaseName))
        {
            var cal = SeedCal(setupDb);
            await setupDb.SaveChangesAsync();
            var setupService = Svc(setupDb);
            var master = await setupService.CreateEventAsync(new CreateEventRequest(
                cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
            masterId = master.Id;
            var firstOccurrence = D(2026, 1, 12);
            var secondOccurrence = D(2026, 1, 19);
            var firstException = await setupService.CreateEventAsync(new CreateEventRequest(
                cal.Id, "First occurrence", "first description", null,
                firstOccurrence.AddHours(1), firstOccurrence.AddHours(2), null,
                IsException: true, SeriesMasterId: master.Id, RecurrenceId: firstOccurrence.ToString("O")), default);
            var secondException = await setupService.CreateEventAsync(new CreateEventRequest(
                cal.Id, "Second occurrence", "second description", null,
                secondOccurrence.AddHours(1), secondOccurrence.AddHours(2), null,
                IsException: true, SeriesMasterId: master.Id, RecurrenceId: secondOccurrence.ToString("O")), default);
            firstExceptionId = firstException.Id;
            secondExceptionId = secondException.Id;
            seriesVersion = (await setupDb.Set<EventEntity>()
                .Where(item => item.Id == master.Id)
                .Select(item => (DateTimeOffset?)item.UpdatedAt)
                .SingleAsync())
                ?? throw new InvalidOperationException("Series master did not retain an UpdatedAt version.");
            Assert.Equal(seriesVersion, (await setupService.GetEventAsync(firstExceptionId)).UpdatedAt);
            Assert.Equal(seriesVersion, (await setupService.GetEventAsync(secondExceptionId)).UpdatedAt);
        }

        await using var firstDb = CreateDb(databaseName);
        await using var secondDb = CreateDb(databaseName);
        var firstMasterSnapshot = await firstDb.Set<EventEntity>().SingleAsync(item => item.Id == masterId);
        var secondMasterSnapshot = await secondDb.Set<EventEntity>().SingleAsync(item => item.Id == masterId);
        var firstSnapshot = await firstDb.Set<EventEntity>().SingleAsync(item => item.Id == firstExceptionId);
        var secondSnapshot = await secondDb.Set<EventEntity>().SingleAsync(item => item.Id == secondExceptionId);
        Assert.Equal(firstMasterSnapshot.UpdatedAt, secondMasterSnapshot.UpdatedAt);
        var firstService = Svc(firstDb);
        var secondService = Svc(secondDb);

        await firstService.UpdateEventAsync(
            firstExceptionId,
            new UpdateEventRequest(
                firstSnapshot.CalendarId, "First updated", firstSnapshot.Description, firstSnapshot.Location,
                firstSnapshot.DtStart, firstSnapshot.DtEnd, null, RecurrenceId: firstSnapshot.RecurrenceId),
            "this", masterId, seriesVersion, default);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => secondService.UpdateEventAsync(
            secondExceptionId,
            new UpdateEventRequest(
                secondSnapshot.CalendarId, "Second updated", secondSnapshot.Description, secondSnapshot.Location,
                secondSnapshot.DtStart, secondSnapshot.DtEnd, null, RecurrenceId: secondSnapshot.RecurrenceId),
            "this", masterId, seriesVersion, default));

        await using var verifyDb = CreateDb(databaseName);
        Assert.Equal("First updated", (await verifyDb.Set<EventEntity>().SingleAsync(item => item.Id == firstExceptionId)).Title);
        Assert.Equal("Second occurrence", (await verifyDb.Set<EventEntity>().SingleAsync(item => item.Id == secondExceptionId)).Title);
    }

    [Fact]
    public async Task ExceptionUpdateRejectsStaleSeriesVersionAfterEarlierRequestCommits()
    {
        var databaseName = $"cal-rec-{Guid.NewGuid()}";
        Guid masterId;
        Guid firstExceptionId;
        Guid secondExceptionId;
        DateTimeOffset seriesVersion;

        await using (var setupDb = CreateDb(databaseName))
        {
            var cal = SeedCal(setupDb);
            await setupDb.SaveChangesAsync();
            var setupService = Svc(setupDb);
            var master = await setupService.CreateEventAsync(new CreateEventRequest(
                cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
            masterId = master.Id;
            var firstOccurrence = D(2026, 1, 12);
            var secondOccurrence = D(2026, 1, 19);
            var firstException = await setupService.CreateEventAsync(new CreateEventRequest(
                cal.Id, "First occurrence", null, null, firstOccurrence.AddHours(1), firstOccurrence.AddHours(2), null,
                IsException: true, SeriesMasterId: master.Id, RecurrenceId: firstOccurrence.ToString("O")), default);
            var secondException = await setupService.CreateEventAsync(new CreateEventRequest(
                cal.Id, "Second occurrence", null, null, secondOccurrence.AddHours(1), secondOccurrence.AddHours(2), null,
                IsException: true, SeriesMasterId: master.Id, RecurrenceId: secondOccurrence.ToString("O")), default);
            firstExceptionId = firstException.Id;
            secondExceptionId = secondException.Id;
            seriesVersion = (await setupDb.Set<EventEntity>()
                .Where(item => item.Id == master.Id)
                .Select(item => (DateTimeOffset?)item.UpdatedAt)
                .SingleAsync())
                ?? throw new InvalidOperationException("Series master did not retain an UpdatedAt version.");
        }

        await using (var firstDb = CreateDb(databaseName))
        {
            var firstService = Svc(firstDb);
            var firstException = await firstDb.Set<EventEntity>().SingleAsync(item => item.Id == firstExceptionId);
            await firstService.UpdateEventAsync(
                firstExceptionId,
                new UpdateEventRequest(
                    firstException.CalendarId, "First updated", firstException.Description, firstException.Location,
                    firstException.DtStart, firstException.DtEnd, null, RecurrenceId: firstException.RecurrenceId),
                "this", masterId, seriesVersion, default);
        }

        await using (var secondDb = CreateDb(databaseName))
        {
            var secondService = Svc(secondDb);
            var secondException = await secondDb.Set<EventEntity>().SingleAsync(item => item.Id == secondExceptionId);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => secondService.UpdateEventAsync(
                secondExceptionId,
                new UpdateEventRequest(
                    secondException.CalendarId, "Second updated", secondException.Description, secondException.Location,
                    secondException.DtStart, secondException.DtEnd, null, RecurrenceId: secondException.RecurrenceId),
                "this", masterId, seriesVersion, default));
        }

        await using var verifyDb = CreateDb(databaseName);
        Assert.Equal("First updated", (await verifyDb.Set<EventEntity>().SingleAsync(item => item.Id == firstExceptionId)).Title);
        Assert.Equal("Second occurrence", (await verifyDb.Set<EventEntity>().SingleAsync(item => item.Id == secondExceptionId)).Title);
    }

    [Fact]
    public async Task UpdateScopeThis_SyntheticOccurrence_RejectsExceptionCreatedAfterSnapshot()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var occurrenceStart = D(2026, 1, 12);
        var recurrenceId = occurrenceStart.ToString("O");
        var syntheticId = RecurrenceService.DeriveOccurrenceId(master.Id, occurrenceStart);
        var masterSnapshot = master.UpdatedAt;

        await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Concurrent exception", "keep concurrent state", null,
            occurrenceStart.AddHours(2), occurrenceStart.AddHours(3), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recurrenceId), default);

        var request = new UpdateEventRequest(
            cal.Id, "Stale synthetic update", null, null,
            occurrenceStart, occurrenceStart.AddHours(1), null,
            RecurrenceId: recurrenceId);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.UpdateEventAsync(
            syntheticId, request, "this", master.Id, masterSnapshot, default));

        var persisted = await db.Set<EventEntity>().SingleAsync(e => e.IsException && e.SeriesMasterId == master.Id);
        Assert.Equal("Concurrent exception", persisted.Title);
        Assert.Equal("keep concurrent state", persisted.Description);
    }

    [Fact]
    public async Task UpdateScopeThis_CancelledException_PreservesCancelledStatus()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        // Create cancelled sentinel via delete scope=this
        await svc.DeleteEventAsync(master.Id, "this", recId, default);
        var ex = await db.Set<EventEntity>().SingleAsync(e => e.IsException && e.RecurrenceId == recId);
        Assert.Equal("CANCELLED", ex.Status);
        // Edit the cancelled exception directly — should stay CANCELLED, not revert to CONFIRMED
        var updated = await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "Edited", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            RecurrenceId: recId), "this", default);
        Assert.Equal("CANCELLED", updated.Status);
        Assert.True(updated.IsCancelled);
        // A master snapshot cannot replace the already stored exception.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.UpdateEventAsync(master.Id, new UpdateEventRequest(
            cal.Id, "Edited2", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            RecurrenceId: recId), "this", master.Id, updated.UpdatedAt, default));
        Assert.Equal("CANCELLED", (await db.Set<EventEntity>().SingleAsync(item => item.Id == ex.Id)).Status);
    }

    [Fact]
    public async Task DeleteSeries_FromException_ScopeSeries_CascadesMasterAndExceptions()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId1 = D(2026, 1, 12).ToString("O");
        var recId2 = D(2026, 1, 19).ToString("O");
        var ex1 = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex1", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId1), default);
        await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex2", null, null, D(2026, 1, 19, 11), D(2026, 1, 19, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId2), default);
        // Delete series via exception id with scope=series -> should delete master + both exceptions
        await svc.DeleteEventAsync(ex1.Id, "series", null, default);
        var m = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == master.Id);
        Assert.NotNull(m.DeletedAt);
        var allEx = await db.Set<EventEntity>().IgnoreQueryFilters().Where(e => e.IsException).ToListAsync();
        Assert.All(allEx, e => Assert.NotNull(e.DeletedAt));
    }

    [Fact]
    public async Task DtoNullable_Roundtrip_NullDefaultsToFalse()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        // No IsSeriesMaster / IsException specified (null) with no RRule -> single event
        var resp = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Single", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), null,
            IsSeriesMaster: null, IsException: null), default);
        Assert.False(resp.IsSeriesMaster);
        Assert.False(resp.IsException);
        // With RRule and null should auto-become master
        var resp2 = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "SeriesNull", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2",
            IsSeriesMaster: null), default);
        Assert.True(resp2.IsSeriesMaster);
    }

    [Fact]
    public async Task DeleteAndUpdate_UsesInjectedClock()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var fixedTime = new DateTimeOffset(2090, 8, 15, 12, 0, 0, TimeSpan.Zero);
        var fakeProvider = new FakeTimeProvider(fixedTime);
        var svc = new CalendarService(db, new FixedUser(UserId), new RecurrenceService(NullLogger<RecurrenceService>.Instance), new EventAttachmentService(db), fakeProvider);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var recId = D(2026, 1, 12).ToString("O");
        await svc.DeleteEventAsync(master.Id, "this", recId, default);
        var ex = await db.Set<EventEntity>().SingleAsync(e => e.IsException);
        // The CANCELLED sentinel creation does not set DeletedAt, but Update paths use clock — verify update uses clock
        var updated = await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "Edited", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null, RecurrenceId: recId), "this", default);
        var entity = await db.Set<EventEntity>().FirstAsync(e => e.Id == ex.Id);
        Assert.Equal(fixedTime, entity.UpdatedAt);
        // Delete series via clock
        fakeProvider.Advance(TimeSpan.FromHours(1));
        await svc.DeleteEventAsync(master.Id, "series", null, default);
        var m = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == master.Id);
        Assert.Equal(fixedTime.AddHours(1), m.DeletedAt);
    }

    [Fact]
    public async Task UpdateSeries_FromException_ScopeSeries_UpdatesMasterNotException()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);

        var originalExTitle = ex.Title;
        var originalExStart = ex.DtStart;

        var updated = await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "Master Renamed", null, null, D(2026, 1, 5, 9), D(2026, 1, 5, 10), "FREQ=WEEKLY;COUNT=10"), "series", default);

        Assert.Equal(master.Id, updated.Id);
        Assert.Equal("Master Renamed", updated.Title);
        Assert.Equal("FREQ=WEEKLY;COUNT=10", updated.RRule);
        Assert.True(updated.IsSeriesMaster);

        var masterEntity = await db.Set<EventEntity>().FirstAsync(e => e.Id == master.Id);
        Assert.Equal("Master Renamed", masterEntity.Title);
        Assert.Equal("FREQ=WEEKLY;COUNT=10", masterEntity.RRule);

        var exEntity = await db.Set<EventEntity>().FirstAsync(e => e.Id == ex.Id);
        Assert.Equal(originalExTitle, exEntity.Title);
        Assert.Equal(originalExStart, exEntity.DtStart);
        Assert.Equal(recId, exEntity.RecurrenceId);
        Assert.True(exEntity.IsException);
    }

    [Fact]
    public async Task UpdateSeries_FromMovedAllDayException_PreservesMasterDaysAndAbsoluteBounds()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "All-day series", null, null,
            new DateTimeOffset(2026, 7, 5, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 7, 16, 0, 0, TimeSpan.Zero),
            "FREQ=WEEKLY;COUNT=4",
            IsAllDay: true,
            TimeZoneId: "Asia/Shanghai",
            AllDayStartDate: new DateOnly(2026, 7, 6),
            AllDayEndDateExclusive: new DateOnly(2026, 7, 8)), default);
        var recId = D(2026, 7, 13, 0).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Moved all-day exception", null, null,
            new DateTimeOffset(2026, 7, 12, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 14, 16, 0, 0, TimeSpan.Zero),
            null,
            IsAllDay: true,
            TimeZoneId: "Asia/Shanghai",
            IsException: true,
            SeriesMasterId: master.Id,
            RecurrenceId: recId,
            AllDayStartDate: new DateOnly(2026, 7, 13),
            AllDayEndDateExclusive: new DateOnly(2026, 7, 15)), default);
        var masterBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        var exBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);

        var updated = await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "All-day series renamed", null, null,
            exBefore.DtStart, exBefore.DtEnd, "FREQ=WEEKLY;COUNT=4",
            IsAllDay: true,
            AllDayStartDate: exBefore.AllDayStartDate,
            AllDayEndDateExclusive: exBefore.AllDayEndDateExclusive), "series", default);

        Assert.Equal(master.Id, updated.Id);
        var masterAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        Assert.Equal("All-day series renamed", masterAfter.Title);
        Assert.Equal(masterBefore.DtStart.UtcDateTime, masterAfter.DtStart.UtcDateTime);
        Assert.Equal(masterBefore.DtEnd.UtcDateTime, masterAfter.DtEnd.UtcDateTime);
        Assert.Equal(new DateOnly(2026, 7, 6), masterAfter.AllDayStartDate);
        Assert.Equal(new DateOnly(2026, 7, 8), masterAfter.AllDayEndDateExclusive);

        var exAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);
        Assert.Equal(exBefore.DtStart.UtcDateTime, exAfter.DtStart.UtcDateTime);
        Assert.Equal(exBefore.AllDayStartDate, exAfter.AllDayStartDate);
    }

    [Fact]
    public async Task UpdateSeries_FromMovedTimedException_PreservesMasterAbsoluteStart()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Timed series", null, null, D(2026, 7, 6, 9), D(2026, 7, 6, 10),
            "FREQ=WEEKLY;COUNT=4", TimeZoneId: "Asia/Shanghai"), default);
        var recId = D(2026, 7, 13, 14).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Moved timed exception", null, null, D(2026, 7, 13, 14), D(2026, 7, 13, 15),
            null,
            TimeZoneId: "Asia/Shanghai",
            IsException: true,
            SeriesMasterId: master.Id,
            RecurrenceId: recId), default);
        var masterBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        var exBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);

        var updated = await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "Timed series renamed", null, null,
            exBefore.DtStart, exBefore.DtEnd, "FREQ=WEEKLY;COUNT=4",
            IsAllDay: false), "series", default);

        Assert.Equal(master.Id, updated.Id);
        var masterAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        Assert.Equal("Timed series renamed", masterAfter.Title);
        Assert.Equal(masterBefore.DtStart.UtcDateTime, masterAfter.DtStart.UtcDateTime);
        Assert.Equal(masterBefore.DtEnd.UtcDateTime, masterAfter.DtEnd.UtcDateTime);
        Assert.False(masterAfter.IsAllDay);
    }

    [Fact]
    public async Task UpdateSeries_FromMovedTimedException_AppliesDurationDeltaToMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Timed series", null, null, D(2026, 7, 6, 9), D(2026, 7, 6, 10),
            "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 7, 13, 14).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Moved timed exception", null, null, D(2026, 7, 13, 14), D(2026, 7, 13, 15),
            null,
            IsException: true,
            SeriesMasterId: master.Id,
            RecurrenceId: recId), default);
        var masterBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        var exBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);

        await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "Timed series duration", null, null,
            exBefore.DtStart, exBefore.DtStart.AddHours(2), "FREQ=WEEKLY;COUNT=4",
            IsAllDay: false), "series", default);

        var masterAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        Assert.Equal(masterBefore.DtStart.UtcDateTime, masterAfter.DtStart.UtcDateTime);
        Assert.Equal(masterBefore.DtEnd.AddHours(1).UtcDateTime, masterAfter.DtEnd.UtcDateTime);
    }

    [Fact]
    public async Task UpdateSeries_FromLongerTimedException_UsesRequestedDurationOnMasterStart()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Timed series", null, null, D(2026, 7, 6, 9), D(2026, 7, 6, 10),
            "FREQ=WEEKLY;COUNT=4"), default);
        var recId = D(2026, 7, 13, 14).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Long moved timed exception", null, null, D(2026, 7, 13, 14), D(2026, 7, 13, 17),
            null,
            IsException: true,
            SeriesMasterId: master.Id,
            RecurrenceId: recId), default);
        var masterBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        var exBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);

        await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "Timed series shorter", null, null,
            exBefore.DtStart, exBefore.DtStart.AddHours(2), "FREQ=WEEKLY;COUNT=4",
            IsAllDay: false), "series", default);

        var masterAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        Assert.Equal(masterBefore.DtStart.UtcDateTime, masterAfter.DtStart.UtcDateTime);
        Assert.Equal(masterBefore.DtStart.AddHours(2).UtcDateTime, masterAfter.DtEnd.UtcDateTime);
    }

    [Fact]
    public async Task UpdateSeries_FromMovedAllDayException_AppliesDateDeltaToMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "All-day series", null, null,
            new DateTimeOffset(2026, 7, 5, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 7, 16, 0, 0, TimeSpan.Zero),
            "FREQ=WEEKLY;COUNT=4",
            IsAllDay: true,
            TimeZoneId: "Asia/Shanghai",
            AllDayStartDate: new DateOnly(2026, 7, 6),
            AllDayEndDateExclusive: new DateOnly(2026, 7, 8)), default);
        var recId = D(2026, 7, 13, 0).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Moved all-day exception", null, null,
            new DateTimeOffset(2026, 7, 12, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 14, 16, 0, 0, TimeSpan.Zero),
            null,
            IsAllDay: true,
            TimeZoneId: "Asia/Shanghai",
            IsException: true,
            SeriesMasterId: master.Id,
            RecurrenceId: recId,
            AllDayStartDate: new DateOnly(2026, 7, 13),
            AllDayEndDateExclusive: new DateOnly(2026, 7, 15)), default);
        var masterBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        var exBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);

        await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "All-day series extended", null, null,
            exBefore.DtStart, exBefore.DtEnd, "FREQ=WEEKLY;COUNT=4",
            IsAllDay: true,
            AllDayStartDate: exBefore.AllDayStartDate,
            AllDayEndDateExclusive: new DateOnly(2026, 7, 16)), "series", default);

        var masterAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        Assert.Equal(masterBefore.DtStart.UtcDateTime, masterAfter.DtStart.UtcDateTime);
        Assert.Equal(masterBefore.DtEnd.AddDays(1).UtcDateTime, masterAfter.DtEnd.UtcDateTime);
        Assert.Equal(new DateOnly(2026, 7, 6), masterAfter.AllDayStartDate);
        Assert.Equal(new DateOnly(2026, 7, 9), masterAfter.AllDayEndDateExclusive);
    }

    [Fact]
    public async Task UpdateSeries_FromLongerAllDayException_UsesRequestedDurationOnMasterStart()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);

        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "All-day series", null, null,
            new DateTimeOffset(2026, 7, 5, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 7, 16, 0, 0, TimeSpan.Zero),
            "FREQ=WEEKLY;COUNT=4",
            IsAllDay: true,
            TimeZoneId: "Asia/Shanghai",
            AllDayStartDate: new DateOnly(2026, 7, 6),
            AllDayEndDateExclusive: new DateOnly(2026, 7, 8)), default);
        var recId = D(2026, 7, 13, 0).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Long moved all-day exception", null, null,
            new DateTimeOffset(2026, 7, 12, 16, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 17, 16, 0, 0, TimeSpan.Zero),
            null,
            IsAllDay: true,
            TimeZoneId: "Asia/Shanghai",
            IsException: true,
            SeriesMasterId: master.Id,
            RecurrenceId: recId,
            AllDayStartDate: new DateOnly(2026, 7, 13),
            AllDayEndDateExclusive: new DateOnly(2026, 7, 18)), default);
        var masterBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        var exBefore = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == ex.Id);

        await svc.UpdateEventAsync(ex.Id, new UpdateEventRequest(
            cal.Id, "All-day series shorter", null, null,
            exBefore.DtStart, exBefore.DtEnd, "FREQ=WEEKLY;COUNT=4",
            IsAllDay: true,
            AllDayStartDate: exBefore.AllDayStartDate,
            AllDayEndDateExclusive: new DateOnly(2026, 7, 15)), "series", default);

        var masterAfter = await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == master.Id);
        Assert.Equal(masterBefore.DtStart.UtcDateTime, masterAfter.DtStart.UtcDateTime);
        Assert.Equal(masterBefore.DtEnd.UtcDateTime, masterAfter.DtEnd.UtcDateTime);
        Assert.Equal(new DateOnly(2026, 7, 6), masterAfter.AllDayStartDate);
        Assert.Equal(new DateOnly(2026, 7, 8), masterAfter.AllDayEndDateExclusive);
    }

    [Fact]
    public async Task EndpointScope_Series_FromException_DelegatesToMaster()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var recId = D(2026, 1, 12).ToString("O");
        var ex = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Ex", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null,
            IsException: true, SeriesMasterId: master.Id, RecurrenceId: recId), default);
        // Simulate endpoint: PUT /events/{exId}?scope=series (query scope binding)
        var req = new UpdateEventRequest(cal.Id, "ViaEndpointSeries", null, null, D(2026, 1, 5, 9), D(2026, 1, 5, 10), "FREQ=WEEKLY;COUNT=5");
        // endpoint would merge recurrenceId if present; for series it should not be required
        var result = await svc.UpdateEventAsync(ex.Id, req, "series", default);
        Assert.Equal(master.Id, result.Id);
        Assert.Equal("ViaEndpointSeries", result.Title);
        Assert.Equal("FREQ=WEEKLY;COUNT=5", result.RRule);
    }

    // Minimal endpoint-scope wiring test — verifies service overload is reachable with scope param.
    // Full HTTP integration test requires WebApplicationFactory; service-level coverage is sufficient for PR3.
    // See note in report: endpoint binds scope/recurrenceId query and delegates to CalendarService.
    [Fact]
    public async Task EndpointScope_This_DelegatesToServiceOverload()
    {
        await using var db = CreateDb();
        var cal = SeedCal(db);
        await db.SaveChangesAsync();
        var svc = Svc(db);
        var master = await svc.CreateEventAsync(new CreateEventRequest(
            cal.Id, "Weekly", null, null, D(2026, 1, 5), D(2026, 1, 5).AddHours(1), "FREQ=WEEKLY;COUNT=2"), default);
        var recId = D(2026, 1, 12).ToString("O");
        // Simulate endpoint: PUT /events/{id}?scope=this&recurrenceId=xxx with body lacking RecurrenceId
        // Endpoint merges query recurrenceId into request — we mimic that here.
        var req = new UpdateEventRequest(cal.Id, "ViaEndpoint", null, null, D(2026, 1, 12, 11), D(2026, 1, 12, 12), null, RecurrenceId: null);
        if (string.IsNullOrEmpty(req.RecurrenceId)) req = req with { RecurrenceId = recId };
        var result = await svc.UpdateEventAsync(master.Id, req, "this", default);
        Assert.True(result.IsException);
        Assert.Equal(recId, result.RecurrenceId);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset now) => _now = now;
        public void Advance(TimeSpan d) => _now = _now.Add(d);
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
