using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Harness;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Calendar;

public sealed class TaskListQueryTests : ServiceTestBase
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 20, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(1);

    private static TaskEntity Item(string title, int priority = 5, DateTimeOffset? due = null) => new()
    {
        UserId = UserId, Title = title, Uid = $"{title}@pim", Priority = priority, Due = due,
    };

    [Fact]
    public async Task SortsTheFullUnionBeforePagingAndUsesIdAfterBothKeys()
    {
        await using var db = CreateDb();
        var book = new TaskBookEntity { UserId = UserId, Name = "Project" };
        var tied = Enumerable.Range(0, 101).Select(i => Item($"match {i}", 5, Start)).ToList();
        var earlier = Item("match earlier", 1, Start.AddDays(-1));
        earlier.Status = TaskStatuses.Completed;
        var higher = Item("match higher", 9, Start);
        var later = Item("match later", 9, End);
        var noDue = Item("match no due", 9);
        var excluded = Item("match excluded", 9, Start.AddDays(-2));
        excluded.Status = TaskStatuses.Cancelled;
        var descriptionOnly = Item("unrelated", 9, Start.AddDays(-2));
        descriptionOnly.Description = "match";
        var members = tied.Concat([earlier, higher, later, noDue, excluded, descriptionOnly]).ToList();
        foreach (var task in members)
            task.TaskBookId = book.Id;
        var sortedIds = tied.Select(t => t.Id).Order().ToArray();
        tied.Single(t => t.Id == sortedIds[0]).SortOrder = 1000;
        db.Add(book);
        db.AddRange(members);
        db.Add(Item("match other book", 9, Start.AddDays(-3)));
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        async Task<Guid[]> ReadAsync(string? sortBy)
        {
            var ids = new List<Guid>();
            for (var page = 1; page <= 2; page++)
            {
                var result = await service.GetTasksPagedAsync(null, "match", null,
                    [TaskStatuses.NeedsAction, TaskStatuses.Completed, TaskStatuses.NeedsAction],
                    null, null, null, null, null, book.Id, page, 100, sortBy: sortBy);
                Assert.Equal(105, result.TotalCount);
                Assert.Equal(2, result.TotalPages);
                ids.AddRange(result.Items.Select(t => t.Id));
            }
            return ids.ToArray();
        }

        Guid[] byDue = [earlier.Id, higher.Id, .. sortedIds, later.Id, noDue.Id];
        Guid[] byPriority = [higher.Id, later.Id, noDue.Id, .. sortedIds, earlier.Id];
        Assert.Equal(byDue, await ReadAsync("due"));
        Assert.Equal(byPriority, await ReadAsync("priority"));
        Assert.Equal(earlier.Id, (await ReadAsync(null))[^1]);
    }

    [Fact]
    public async Task IndependentBookWinsOverLegacyBookAndUnassignedIgnoresInboxFlag()
    {
        await using var db = CreateDb();
        var book = new TaskBookEntity { UserId = UserId, Name = "Same" };
        var legacy = new CalendarEntity { UserId = UserId, Name = "Same", Kind = "task" };
        var calendar = new CalendarEntity { UserId = UserId, Name = "Calendar" };
        var retired = new CalendarEntity { UserId = UserId, Name = "Deleted", Kind = "task", DeletedAt = Start };
        var foreign = new CalendarEntity { UserId = Guid.NewGuid(), Name = "Other", Kind = "task" };
        var old = Item("old");
        old.CalendarId = legacy.Id;
        var both = Item("both");
        both.TaskBookId = book.Id;
        both.CalendarId = legacy.Id;
        var noBook = Item("no book");
        noBook.IsInbox = false;
        var linked = Item("calendar");
        linked.CalendarId = calendar.Id;
        var inaccessible = Item("unavailable");
        inaccessible.CalendarId = retired.Id;
        var invalidOwner = Item("foreign");
        invalidOwner.CalendarId = foreign.Id;
        db.AddRange(book, legacy, calendar, retired, foreign, old, both, noBook, linked, inaccessible, invalidOwner);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = CreateCalendarService(db);

        async Task<string[]> TitlesAsync(Guid? id = null, bool withoutBook = false, Guid? calendarId = null)
        {
            var result = await service.GetTasksPagedAsync(null, null, calendarId, null, null, null, null,
                null, null, taskBookId: id, withoutTaskBook: withoutBook);
            return result.Items.Select(t => t.Title).Order(StringComparer.Ordinal).ToArray();
        }

        Assert.Equal(new[] { "old" }, await TitlesAsync(legacy.Id));
        Assert.Equal(new[] { "both" }, await TitlesAsync(book.Id));
        Assert.Equal(new[] { "calendar", "no book" }, await TitlesAsync(withoutBook: true));
        Assert.Equal(new[] { "both", "old" }, await TitlesAsync(calendarId: legacy.Id));
        Assert.Empty(await TitlesAsync(retired.Id));
        Assert.Empty(await TitlesAsync(foreign.Id));
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task PlannedTodayIntersectsLiveSegmentsOnceAndOnlyFallsBackToLegacyPlans()
    {
        // Exercise the correlated EXISTS and soft-delete predicates on PostgreSQL with session-local tables.
        PimDbContext.RegisterModuleAssembly(typeof(TaskEntity).Assembly);
        await using var db = new PimDbContext(new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(RealDbTestConnection.Require()).Options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE tasks (LIKE public.tasks INCLUDING ALL) ON COMMIT DROP;
            CREATE TEMP TABLE task_execution_segments (LIKE public.task_execution_segments INCLUDING ALL) ON COMMIT DROP;
            CREATE TEMP TABLE task_books (LIKE public.task_books INCLUDING ALL) ON COMMIT DROP;
            CREATE TEMP TABLE calendars (LIKE public.calendars INCLUDING ALL) ON COMMIT DROP;
            """);

        TaskEntity Seed(string title, DateTimeOffset? start = null, DateTimeOffset? end = null)
        {
            var task = Item(title, 9, Start);
            task.DtStart = start;
            task.PlannedEnd = end;
            db.Add(task);
            return task;
        }

        TaskExecutionSegmentEntity Plan(TaskEntity task, DateTimeOffset start, DateTimeOffset end)
        {
            var segment = new TaskExecutionSegmentEntity
            {
                UserId = task.UserId, TaskId = task.Id, StartsAt = start, EndsAt = end,
            };
            db.Add(segment);
            return segment;
        }

        var multiple = Seed("multiple", End, End.AddHours(1));
        Plan(multiple, Start.AddHours(-2), Start.AddMinutes(1));
        Plan(multiple, End.AddMinutes(-1), End.AddHours(2));
        Plan(Seed("ended"), Start.AddHours(-1), Start);
        Plan(Seed("future", Start, Start.AddMinutes(5)), End, End.AddHours(1));
        Plan(Seed("removed", Start, End), Start, End).DeletedAt = Start;
        Plan(Seed("actual", Start, End), Start, End).Status = TaskSegmentStatuses.Completed;
        Plan(Seed("foreign segment"), Start, End).UserId = Guid.NewGuid();
        var deleted = Seed("deleted task");
        deleted.DeletedAt = End;
        Plan(deleted, Start, End);
        var other = Seed("other user");
        other.UserId = Guid.NewGuid();
        Plan(other, Start, End);
        Seed("legacy range", Start.AddHours(-1), Start.AddMinutes(1));
        Seed("legacy instant", Start);
        Seed("next instant", End);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = CreateCalendarService(db, time: Time(Start));
        var titles = new List<string>();
        for (var page = 1; page <= 2; page++)
        {
            var result = await service.GetTasksPagedAsync(null, null, null,
                [TaskStatuses.NeedsAction, TaskStatuses.InProcess], 9, null, null, null, null,
                page: page, pageSize: 2, sortBy: "due", withoutTaskBook: true, dueToday: true, plannedToday: true);
            Assert.Equal(3, result.TotalCount);
            Assert.Equal(2, result.TotalPages);
            titles.AddRange(result.Items.Select(t => t.Title));
        }
        Assert.Equal(new[] { "legacy instant", "legacy range", "multiple" }, titles.Order(StringComparer.Ordinal));
    }
}
