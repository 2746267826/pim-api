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

public class CalendarTaskPlanningTests
{
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Fact]
    public async Task PlanTaskAsync_SetsPlannedRangeWithoutCreatingEvent()
    {
        await using var db = CreateDb();
        var task = new TaskEntity { UserId = UserId, Uid = "task@pim", Title = "Write plan", IsInbox = true };
        db.Set<TaskEntity>().Add(task);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var planned = await service.PlanTaskAsync(task.Id, new PlanTaskRequest(
            new DateTimeOffset(2026, 5, 26, 9, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 5, 26, 10, 30, 0, TimeSpan.Zero),
            "PT1H30M"));

        Assert.Equal(task.Id, planned.Id);
        Assert.False(planned.IsInbox);
        Assert.Equal(new DateTimeOffset(2026, 5, 26, 9, 0, 0, TimeSpan.Zero), planned.DtStart);
        Assert.Equal(new DateTimeOffset(2026, 5, 26, 10, 30, 0, TimeSpan.Zero), planned.PlannedEnd);
        Assert.Equal("01:30:00", planned.EstimatedDuration);
        Assert.Empty(await db.Set<EventEntity>().ToListAsync());
    }

    [Fact]
    public async Task PlanTaskAsync_NormalizesOffsetPlannedRangeToUtc()
    {
        await using var db = CreateDb();
        var task = new TaskEntity { UserId = UserId, Uid = "offset-task@pim", Title = "Drag task", IsInbox = true };
        db.Set<TaskEntity>().Add(task);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var planned = await service.PlanTaskAsync(task.Id, new PlanTaskRequest(
            new DateTimeOffset(2026, 5, 28, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 5, 28, 10, 0, 0, TimeSpan.FromHours(8)),
            null));

        Assert.Equal(new DateTimeOffset(2026, 5, 28, 1, 0, 0, TimeSpan.Zero), planned.DtStart);
        Assert.Equal(new DateTimeOffset(2026, 5, 28, 2, 0, 0, TimeSpan.Zero), planned.PlannedEnd);
        var stored = await db.Set<TaskEntity>().SingleAsync(t => t.Id == task.Id);
        Assert.Equal(TimeSpan.Zero, stored.DtStart!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, stored.PlannedEnd!.Value.Offset);
    }

    [Fact]
    public async Task PlanTaskAsync_PreservesExistingEstimatedDurationWhenOmitted()
    {
        await using var db = CreateDb();
        var task = new TaskEntity
        {
            UserId = UserId,
            Uid = "task@pim",
            Title = "Write plan",
            IsInbox = true,
            EstimatedDuration = TimeSpan.FromHours(2)
        };
        db.Set<TaskEntity>().Add(task);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var planned = await service.PlanTaskAsync(task.Id, new PlanTaskRequest(
            new DateTimeOffset(2026, 5, 26, 9, 0, 0, TimeSpan.Zero),
            null,
            null));

        Assert.Equal("02:00:00", planned.EstimatedDuration);
        Assert.Equal(TimeSpan.FromHours(2), (await db.Set<TaskEntity>().SingleAsync(t => t.Id == task.Id)).EstimatedDuration);
    }

    [Fact]
    public async Task GetTasksPagedAsync_FiltersSearchStatusAndPriority()
    {
        await using var db = CreateDb();
        db.Set<TaskEntity>().AddRange(
            new TaskEntity { UserId = UserId, Uid = "a@pim", Title = "Alpha deep work", Priority = 1, Status = "NEEDS-ACTION" },
            new TaskEntity { UserId = UserId, Uid = "b@pim", Title = "Beta admin", Priority = 3, Status = "COMPLETED" });
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var result = await service.GetTasksPagedAsync(
            inbox: null,
            search: "Alpha",
            calendarId: null,
            statuses: ["NEEDS-ACTION"],
            priority: 1,
            plannedFrom: null,
            plannedTo: null,
            dueFrom: null,
            dueTo: null,
            page: 1,
            pageSize: 20);

        var item = Assert.Single(result.Items);
        Assert.Equal("Alpha deep work", item.Title);
        Assert.Equal(1, result.TotalCount);
    }

    [Fact]
    public async Task GetTasksPagedAsync_RejectsInvalidStatusEvenWithoutMatchingRows()
    {
        await using var db = CreateDb();
        var service = CreateCalendarService(db);

        foreach (var statuses in new[]
                 {
                     new[] { "NEEDS-ACTION,IN-PROCESS" },
                     new[] { "UNKNOWN" },
                     new[] { "needs-action" },
                     new[] { " NEEDS-ACTION " },
                     new[] { "NEEDS-ACTION", "" },
                     new[] { "NEEDS-ACTION", "UNKNOWN" },
                 })
        {
            var error = await Assert.ThrowsAsync<DomainException>(() => service.GetTasksPagedAsync(
                null, null, null, statuses, null, null, null, null, null));
            Assert.Equal(CalendarService.InvalidTaskStatusErrorCode, error.ErrorCode);
            Assert.Contains("NEEDS-ACTION", error.Message);
        }
    }

    [Fact]
    public async Task GetTasksPagedAsync_BlankStatusPreservesUnfilteredReads()
    {
        await using var db = CreateDb();
        db.AddRange(
            new TaskEntity { UserId = UserId, Uid = "open@pim", Title = "Open", Status = "NEEDS-ACTION" },
            new TaskEntity { UserId = UserId, Uid = "done@pim", Title = "Done", Status = "COMPLETED" });
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        foreach (var statuses in new IReadOnlyList<string>?[]
                 {
                     null,
                     Array.Empty<string>(),
                     [""],
                     ["  "],
                 })
        {
            var page = await service.GetTasksPagedAsync(null, null, null, statuses, null, null, null, null, null);
            Assert.Equal(2, page.TotalCount);
            Assert.Equal(2, page.Items.Count);
        }
    }

    [Fact]
    public async Task GetTasksPagedAsync_MultiStatusUsesOrDeduplicatesAndKeepsOwnerAndStableOrder()
    {
        await using var db = CreateDb();
        var sameDue = new DateTimeOffset(2026, 11, 24, 8, 0, 0, TimeSpan.Zero);
        var ids = new[]
        {
            Guid.Parse("00000000-0000-0000-0000-000000000003"),
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
        };
        db.Set<TaskEntity>().AddRange(
            new TaskEntity { Id = ids[0], UserId = UserId, Uid = "c@pim", Title = "Cancelled", Status = "CANCELLED", Due = sameDue },
            new TaskEntity { Id = ids[1], UserId = UserId, Uid = "a@pim", Title = "Open", Status = "NEEDS-ACTION", Due = sameDue },
            new TaskEntity { Id = ids[2], UserId = UserId, Uid = "b@pim", Title = "Done", Status = "COMPLETED", Due = sameDue },
            new TaskEntity { Uid = "other@pim", Title = "Other owner", Status = "NEEDS-ACTION", Due = sameDue, UserId = Guid.NewGuid() });
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var page = await service.GetTasksPagedAsync(
            null,
            null,
            null,
            ["NEEDS-ACTION", "COMPLETED", "NEEDS-ACTION"],
            null,
            null,
            null,
            null,
            null,
            page: 1,
            pageSize: 10);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal(new[] { "Open", "Done" }, page.Items.Select(t => t.Title).ToArray());
        Assert.DoesNotContain(page.Items, t => t.Title == "Other owner" || t.Title == "Cancelled");
    }

    [Fact]
    public async Task GetTasksPagedAsync_UsesTaskIdAsFinalStablePagingKey()
    {
        await using var db = CreateDb();
        var due = new DateTimeOffset(2026, 11, 24, 8, 0, 0, TimeSpan.Zero);
        var ids = new[]
        {
            Guid.Parse("00000000-0000-0000-0000-000000000003"),
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
        };
        foreach (var id in ids)
            db.Set<TaskEntity>().Add(new TaskEntity
            {
                Id = id,
                UserId = UserId,
                Uid = $"{id}@pim",
                Title = id.ToString(),
                Status = "NEEDS-ACTION",
                Due = due,
                SortOrder = 0,
            });
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var first = await service.GetTasksPagedAsync(
            null, null, null, ["NEEDS-ACTION"], null, null, null, null, null,
            page: 1, pageSize: 2);
        var second = await service.GetTasksPagedAsync(
            null, null, null, ["NEEDS-ACTION"], null, null, null, null, null,
            page: 2, pageSize: 2);

        Assert.Equal(new[] { ids[1], ids[2] }, first.Items.Select(t => t.Id).ToArray());
        Assert.Equal(new[] { ids[0] }, second.Items.Select(t => t.Id).ToArray());
    }

    [Fact]
    public async Task GetTasksPagedAsync_TaskBookFiltersBeforePagingAndCombinesStatusOrWithOwner()
    {
        await using var db = CreateDb();
        var otherUser = Guid.NewGuid();
        var a1 = new TaskBookEntity { UserId = UserId, Name = "A1" };
        var a2 = new TaskBookEntity { UserId = UserId, Name = "A2" };
        var foreignBook = new TaskBookEntity { UserId = otherUser, Name = "B1" };
        db.AddRange(a1, a2, foreignBook);

        var due = new DateTimeOffset(2026, 11, 24, 8, 0, 0, TimeSpan.Zero);
        var ids = new[]
        {
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("00000000-0000-0000-0000-000000000003"),
            Guid.Parse("00000000-0000-0000-0000-000000000004"),
        };
        for (var i = 0; i < ids.Length; i++)
            db.Set<TaskEntity>().Add(new TaskEntity
            {
                Id = ids[i], UserId = UserId, Uid = $"a1-{i}@pim", Title = $"A1 open {i}",
                Status = "NEEDS-ACTION", TaskBookId = a1.Id, Due = due, SortOrder = 0,
            });
        db.Set<TaskEntity>().AddRange(
            new TaskEntity
            {
                UserId = UserId, Uid = "a1-done@pim", Title = "A1 done", Status = "COMPLETED",
                TaskBookId = a1.Id, Due = due, SortOrder = 0,
            },
            new TaskEntity
            {
                UserId = UserId, Uid = "a2-open@pim", Title = "A2 open", Status = "NEEDS-ACTION",
                TaskBookId = a2.Id, Due = due, SortOrder = 0,
            },
            new TaskEntity
            {
                // 同一个任务本 ID 挂在他人任务上：owner 条件仍必须先胜出，不能串号。
                UserId = otherUser, Uid = "foreign@pim", Title = "Foreign", Status = "NEEDS-ACTION",
                TaskBookId = a1.Id, Due = due, SortOrder = 0,
            });
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var first = await service.GetTasksPagedAsync(
            null, null, null, ["NEEDS-ACTION"], null, null, null, null, null,
            taskBookId: a1.Id, page: 1, pageSize: 2);
        var second = await service.GetTasksPagedAsync(
            null, null, null, ["NEEDS-ACTION"], null, null, null, null, null,
            taskBookId: a1.Id, page: 2, pageSize: 2);

        Assert.Equal(4, first.TotalCount);
        Assert.Equal(2, first.TotalPages);
        Assert.Equal(2, first.Items.Count);
        Assert.Equal(2, second.Items.Count);
        Assert.All(first.Items.Concat(second.Items), item =>
        {
            Assert.Equal(a1.Id, item.TaskBookId);
            Assert.Equal("NEEDS-ACTION", item.Status);
        });
        Assert.Equal(
            ids,
            first.Items.Concat(second.Items).Select(item => item.Id).ToArray());

        var twoStatuses = await service.GetTasksPagedAsync(
            null, null, null, ["NEEDS-ACTION", "COMPLETED"], null, null, null, null, null,
            taskBookId: a1.Id, page: 1, pageSize: 100);
        Assert.Equal(5, twoStatuses.TotalCount);
        Assert.DoesNotContain(twoStatuses.Items, item => item.Title == "A2 open" || item.Title == "Foreign");

        var foreign = await service.GetTasksPagedAsync(
            null, null, null, ["NEEDS-ACTION"], null, null, null, null, null,
            taskBookId: foreignBook.Id, page: 1, pageSize: 100);
        Assert.Equal(0, foreign.TotalCount);
        Assert.Empty(foreign.Items);
    }

    [Fact]
    public async Task GetTasksPagedAsync_TaskBookStillRejectsInvalidStatus()
    {
        await using var db = CreateDb();
        var service = CreateCalendarService(db);

        var error = await Assert.ThrowsAsync<DomainException>(() => service.GetTasksPagedAsync(
            null, null, null, ["UNKNOWN"], null, null, null, null, null,
            taskBookId: Guid.NewGuid()));

        Assert.Equal(CalendarService.InvalidTaskStatusErrorCode, error.ErrorCode);
    }

    [Fact]
    public async Task BatchUpdateTasksAsync_UpdatesStatusForRequestedTasksOnly()
    {
        await using var db = CreateDb();
        var a = new TaskEntity { UserId = UserId, Uid = "a@pim", Title = "A", Status = "NEEDS-ACTION" };
        var b = new TaskEntity { UserId = UserId, Uid = "b@pim", Title = "B", Status = "NEEDS-ACTION" };
        db.Set<TaskEntity>().AddRange(a, b);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var result = await service.BatchUpdateTasksAsync(new BatchTaskUpdateRequest(new[] { a.Id }, "COMPLETED", null, null));

        Assert.Equal(1, result.AffectedCount);
        Assert.Equal("COMPLETED", (await db.Set<TaskEntity>().SingleAsync(t => t.Id == a.Id)).Status);
        Assert.Equal("NEEDS-ACTION", (await db.Set<TaskEntity>().SingleAsync(t => t.Id == b.Id)).Status);
    }

    [Fact]
    public async Task BatchUpdateTasksAsync_RejectsAnotherUsersCalendar()
    {
        await using var db = CreateDb();
        var task = new TaskEntity { UserId = UserId, Uid = "a@pim", Title = "A", IsInbox = true };
        var otherUsersCalendar = new CalendarEntity
        {
            UserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Name = "Other user's tasks",
            Kind = "task"
        };
        db.Set<TaskEntity>().Add(task);
        db.Set<CalendarEntity>().Add(otherUsersCalendar);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            service.BatchUpdateTasksAsync(new BatchTaskUpdateRequest(new[] { task.Id }, null, null, otherUsersCalendar.Id)));

        Assert.Equal(02003, exception.ErrorCode);
        Assert.Equal("日历不存在", exception.Message);
        var stored = await db.Set<TaskEntity>().SingleAsync(t => t.Id == task.Id);
        Assert.Null(stored.CalendarId);
        Assert.True(stored.IsInbox);
    }

    [Fact]
    public async Task BatchUpdateTasksAsync_AssignsCurrentUsersCalendarAndClearsInbox()
    {
        await using var db = CreateDb();
        var task = new TaskEntity { UserId = UserId, Uid = "a@pim", Title = "A", IsInbox = true };
        var calendar = new CalendarEntity
        {
            UserId = UserId,
            Name = "Planning",
            Kind = "task"
        };
        db.Set<TaskEntity>().Add(task);
        db.Set<CalendarEntity>().Add(calendar);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var result = await service.BatchUpdateTasksAsync(new BatchTaskUpdateRequest(new[] { task.Id }, null, null, calendar.Id));

        Assert.Equal(1, result.AffectedCount);
        var stored = await db.Set<TaskEntity>().SingleAsync(t => t.Id == task.Id);
        Assert.Equal(calendar.Id, stored.CalendarId);
        Assert.False(stored.IsInbox);
        Assert.Equal("Planning", Assert.Single(result.Samples).BookName);
    }

    [Fact]
    public async Task BatchUpdateTasksAsync_ReturnsNoTasksUpdatedWhenNoTasksMatch()
    {
        await using var db = CreateDb();
        var service = CreateCalendarService(db);

        var result = await service.BatchUpdateTasksAsync(
            new BatchTaskUpdateRequest(new[] { Guid.NewGuid() }, "COMPLETED", null, null));

        Assert.Equal(0, result.AffectedCount);
        Assert.Equal("没有更新任务", result.Message);
    }

    [Fact]
    public async Task BatchUpdateTasksAsync_ReturnsNoTasksUpdatedWhenNoMutationFields()
    {
        await using var db = CreateDb();
        var updatedAt = new DateTimeOffset(2026, 5, 26, 8, 0, 0, TimeSpan.Zero);
        var task = new TaskEntity
        {
            UserId = UserId,
            Uid = "a@pim",
            Title = "A",
            UpdatedAt = updatedAt
        };
        db.Set<TaskEntity>().Add(task);
        await db.SaveChangesAsync();
        var service = CreateCalendarService(db);

        var result = await service.BatchUpdateTasksAsync(
            new BatchTaskUpdateRequest(new[] { task.Id }, null, null, null));

        Assert.Equal(0, result.AffectedCount);
        Assert.Empty(result.AffectedIds);
        Assert.Empty(result.Samples);
        Assert.Equal("没有更新任务", result.Message);
        Assert.Equal(updatedAt, (await db.Set<TaskEntity>().SingleAsync(t => t.Id == task.Id)).UpdatedAt);
    }

    private static PimDbContext CreateDb()
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"calendar-task-planning-{Guid.NewGuid()}")
            .Options;
        return new PimDbContext(options);
    }

    private static CalendarService CreateCalendarService(PimDbContext db)
        => new(db, new FixedCurrentUserService(UserId), new RecurrenceService(NullLogger<RecurrenceService>.Instance));

    private sealed class FixedCurrentUserService(Guid userId) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Role => "user";
    }
}
