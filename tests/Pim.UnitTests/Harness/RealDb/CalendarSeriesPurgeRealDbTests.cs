using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Operations;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Xunit;

namespace Pim.UnitTests.Harness.RealDb;

[Trait("DataSource", "RealDb")]
public sealed class CalendarSeriesPurgeRealDbTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

    [SkippableFact]
    public async Task DeleteSeries_MasterWaitsForEveryException_AndOnlyPurgedItemsGetReceipts()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_series");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity { UserId = Guid.NewGuid(), Name = "日历" };
        var master = Event(book, "系列");
        var occurrence = Event(book, "一起回收的例外", master);
        var older = Event(book, "较早回收的例外", master);
        older.DeletedAt = Start.AddDays(-1);
        older.DeletedByOperationId = Guid.NewGuid();
        db.AddRange(book, master, occurrence, older);
        await db.SaveChangesAsync();

        var user = new CurrentUser(book.UserId);
        var service = new CalendarService(db, user, new RecurrenceService(NullLogger<RecurrenceService>.Instance));
        await service.DeleteEventAsync(master.Id, "series", default);
        var recycle = new CalendarRecycleBinService(db, user, new CalendarAuditWriter(new AuditLogService(db)));
        var events = db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking();
        var rows = await events.ToDictionaryAsync(e => e.Id);
        var deletedAt = rows[master.Id].DeletedAt!.Value;
        Assert.NotNull(rows[master.Id].DeletedByOperationId);
        Assert.Equal(rows[master.Id].DeletedByOperationId, rows[occurrence.Id].DeletedByOperationId);
        Assert.NotEqual(rows[master.Id].DeletedByOperationId, rows[older.Id].DeletedByOperationId);

        var blocked = await Assert.ThrowsAsync<DomainException>(() => recycle.PurgeAsync("event", master.Id, deletedAt));
        Assert.Equal(40901, blocked.ErrorCode);
        Assert.Contains("先在回收站单独永久删除例外日程", blocked.Message);
        Assert.Equal(2, await events.CountAsync(e => e.SeriesMasterId == master.Id));
        Assert.False(await db.RecycleBinPurgeIntents.AnyAsync());
        var audit = db.AuditLogs.Where(log => log.Action == "calendar.recycle_bin.purge");
        Assert.False(await audit.AnyAsync());

        Assert.Equal(1, await recycle.PurgeAsync("event", occurrence.Id, deletedAt));
        await Assert.ThrowsAsync<DomainException>(() => recycle.PurgeAsync("event", master.Id, deletedAt));
        Assert.Equal(master.Id, (await events.SingleAsync(e => e.Id == older.Id)).SeriesMasterId);
        Assert.Equal(occurrence.Id, (await db.RecycleBinPurgeIntents.SingleAsync()).ItemId);
        Assert.Equal(1, await recycle.PurgeAsync("event", older.Id, older.DeletedAt));

        // The FK check for a concurrent exception must be blocked until the master receipt commits.
        await using var observer = new NpgsqlConnection(temp.ConnectionString);
        await observer.OpenAsync();
        var lockChecked = false;
        db.SavingChanges += (_, _) =>
        {
            if (!db.ChangeTracker.Entries<RecycleBinPurgeIntentEntity>().Any(entry =>
                    entry.State == EntityState.Added && entry.Entity.ItemId == master.Id)) return;
            using var probe = new NpgsqlCommand("SELECT id FROM events WHERE id = @id FOR KEY SHARE NOWAIT", observer);
            probe.Parameters.AddWithValue("id", master.Id);
            var error = Assert.Throws<PostgresException>(() => probe.ExecuteScalar());
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
            lockChecked = true;
        };
        Assert.Equal(1, await recycle.PurgeAsync("event", master.Id, deletedAt));
        Assert.True(lockChecked);
        Assert.False(await events.AnyAsync());
        var receipts = await db.RecycleBinPurgeIntents.AsNoTracking().ToDictionaryAsync(row => row.ItemId);
        Assert.Equal(3, receipts.Count);
        foreach (var row in rows.Values)
        {
            var receipt = receipts[row.Id];
            Assert.Equal(RecycleBinPurgePhases.Completed, receipt.Phase);
            Assert.Equal(row.DeletedAt, receipt.ExpectedDeletedAt);
            Assert.Equal(book.UserId, receipt.UserId);
        }
        Assert.Equal(3, await audit.CountAsync());
    }

    [SkippableFact]
    public async Task PurgeBook_ProtectsExternalReferences_ButAcceptsItsOwnSeriesMembers()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_series_book");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity
        {
            UserId = Guid.NewGuid(), Name = "回收本", DeletedAt = Start, DeletedByOperationId = Guid.NewGuid()
        };
        var master = Event(book, "主项");
        var member = Event(book, "同组例外", master);
        var otherBook = new CalendarEntity { UserId = Guid.NewGuid(), Name = "其他账号" };
        var outside = Event(otherBook, "其他用户的旧数据", master);
        outside.IsException = false; // The FK is authoritative even when a legacy flag is inconsistent.
        db.AddRange(book, master, member, otherBook, outside);
        await db.SaveChangesAsync();
        var audit = new CalendarAuditWriter(new AuditLogService(db));
        var recycle = new CalendarRecycleBinService(db, new CurrentUser(book.UserId), audit);
        var blocked = await Assert.ThrowsAsync<DomainException>(() => recycle.PurgeAsync("calendar", book.Id, Start));
        Assert.Equal(40901, blocked.ErrorCode);
        Assert.Contains("未回收的例外日程", blocked.Message);
        Assert.DoesNotContain(outside.Title, blocked.Message);
        Assert.False(await db.RecycleBinPurgeIntents.AnyAsync());
        Assert.Equal(master.Id, (await db.Set<EventEntity>().AsNoTracking().SingleAsync()).SeriesMasterId);

        await db.Set<EventEntity>().Where(e => e.Id == outside.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.DeletedAt, (DateTimeOffset?)Start));
        await Assert.ThrowsAsync<DomainException>(() => recycle.PurgeAsync("calendar", book.Id, Start));
        await Assert.ThrowsAsync<DomainException>(() => recycle.PurgeAsync("event", outside.Id, Start));
        Assert.False(await db.RecycleBinPurgeIntents.AnyAsync());
        var other = new CalendarRecycleBinService(db, new CurrentUser(otherBook.UserId), audit);
        Assert.Equal(1, await other.PurgeAsync("event", outside.Id, Start));
        Assert.Equal(3, await recycle.PurgeAsync("calendar", book.Id, Start));
        Assert.False(await db.Set<EventEntity>().IgnoreQueryFilters().AnyAsync());
        Assert.Equal(otherBook.Id, (await db.Set<CalendarEntity>().IgnoreQueryFilters().SingleAsync()).Id);
        Assert.Equal(3, await db.RecycleBinPurgeIntents.CountAsync(row => row.UserId == book.UserId));
    }

    private static EventEntity Event(CalendarEntity book, string title, EventEntity? master = null) => new()
    {
        CalendarId = book.Id, Uid = master?.Uid ?? Guid.NewGuid().ToString("N"), Title = title,
        DtStart = Start, DtEnd = Start.AddHours(1), DeletedAt = book.DeletedAt,
        DeletedByOperationId = book.DeletedByOperationId, IsSeriesMaster = master is null,
        RRule = master is null ? "FREQ=DAILY;COUNT=3" : null, SeriesMasterId = master?.Id,
        IsException = master is not null, RecurrenceId = master is null ? null : Start.ToString("O")
    };

    private sealed class CurrentUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId => id;
        public string? Role => "user";
    }
}
