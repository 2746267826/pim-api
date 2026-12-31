using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Search;

public sealed class CalendarSearchDetailEndpointTests
{
    [Fact]
    public async Task SearchResultDetailsAreOwnerScopedAndNeverRevealAnotherAccount()
    {
        using var factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("search-detail"))
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("Database:Migrations:FailFast", "false");
            });
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "search-detail-owner-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "search-detail-other-" + Guid.NewGuid().ToString("N"));
        using var ownerClient = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(factory, other.AccessToken);

        var calendar = new CalendarEntity { UserId = owner.UserId, Name = "搜索详情日历" };
        var task = new TaskEntity
        {
            UserId = owner.UserId,
            Title = "搜索详情任务",
            Due = DateTimeOffset.Parse("2026-12-01T09:00:00Z")
        };
        var calendarEvent = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Title = "搜索详情日程",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z")
        };
        const string recurrenceId = "2026-12-02T10:00:00.0000000+00:00";
        var seriesMaster = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Title = "搜索详情重复日程",
            Location = "主事件会议室",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z"),
            RRule = "FREQ=DAILY;COUNT=4",
            IsSeriesMaster = true
        };
        var occurrenceException = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Uid = seriesMaster.Uid,
            Title = "搜索详情重复日程例外",
            Location = "例外会议室",
            DtStart = DateTimeOffset.Parse("2026-12-02T13:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-02T14:00:00Z"),
            IsException = true,
            SeriesMasterId = seriesMaster.Id,
            RecurrenceId = recurrenceId
        };
        const string deletedRecurrenceId = "2026-12-03T10:00:00.0000000+00:00";
        var deletedException = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Uid = seriesMaster.Uid,
            Title = "不得显示的已删除例外",
            DtStart = DateTimeOffset.Parse("2026-12-03T15:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-03T16:00:00Z"),
            IsException = true,
            SeriesMasterId = seriesMaster.Id,
            RecurrenceId = deletedRecurrenceId,
            DeletedAt = DateTimeOffset.UtcNow
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AddRange(calendar, task, calendarEvent, seriesMaster, occurrenceException, deletedException);
            await db.SaveChangesAsync();
        }

        using (var taskResponse = await ownerClient.GetAsync($"/api/v1/calendar/tasks/{task.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.OK, taskResponse.StatusCode);
            var root = await AuthRegistrationTestHost.ReadJsonAsync(taskResponse);
            Assert.Equal(task.Id, root.GetProperty("data").GetProperty("id").GetGuid());
            Assert.Equal("搜索详情任务", root.GetProperty("data").GetProperty("title").GetString());
        }
        using (var eventResponse = await ownerClient.GetAsync(
                   $"/api/v1/calendar/events/{calendarEvent.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.OK, eventResponse.StatusCode);
            var root = await AuthRegistrationTestHost.ReadJsonAsync(eventResponse);
            Assert.Equal(calendarEvent.Id, root.GetProperty("data").GetProperty("id").GetGuid());
            Assert.Equal("搜索详情日程", root.GetProperty("data").GetProperty("title").GetString());
        }
        using (var occurrenceResponse = await ownerClient.GetAsync(
                   $"/api/v1/calendar/events/{seriesMaster.Id:D}?occurrence={Uri.EscapeDataString(recurrenceId)}"))
        {
            Assert.Equal(HttpStatusCode.OK, occurrenceResponse.StatusCode);
            var data = (await AuthRegistrationTestHost.ReadJsonAsync(occurrenceResponse))
                .GetProperty("data");
            Assert.Equal(occurrenceException.Id, data.GetProperty("id").GetGuid());
            Assert.Equal("搜索详情重复日程例外", data.GetProperty("title").GetString());
            Assert.Equal("例外会议室", data.GetProperty("location").GetString());
            Assert.Equal(
                DateTimeOffset.Parse("2026-12-02T13:00:00Z"),
                DateTimeOffset.Parse(data.GetProperty("dtStart").GetString()!));
            Assert.Equal(recurrenceId, data.GetProperty("recurrenceId").GetString());
            Assert.True(data.GetProperty("isException").GetBoolean());
            Assert.Equal(seriesMaster.Id, data.GetProperty("seriesMasterId").GetGuid());
        }
        using (var missingOccurrenceResponse = await ownerClient.GetAsync(
                   $"/api/v1/calendar/events/{seriesMaster.Id:D}?occurrence={Uri.EscapeDataString("2026-12-20T10:00:00.0000000+00:00")}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingOccurrenceResponse.StatusCode);
            Assert.Equal(40401, (await AuthRegistrationTestHost.ReadErrorAsync(missingOccurrenceResponse)).Code);
        }
        using (var deletedOccurrenceResponse = await ownerClient.GetAsync(
                   $"/api/v1/calendar/events/{seriesMaster.Id:D}?occurrence={Uri.EscapeDataString(deletedRecurrenceId)}"))
        {
            Assert.Equal(HttpStatusCode.OK, deletedOccurrenceResponse.StatusCode);
            var data = (await AuthRegistrationTestHost.ReadJsonAsync(deletedOccurrenceResponse))
                .GetProperty("data");
            Assert.NotEqual(deletedException.Id, data.GetProperty("id").GetGuid());
            Assert.Equal("搜索详情重复日程", data.GetProperty("title").GetString());
            Assert.Equal(
                DateTimeOffset.Parse("2026-12-03T10:00:00Z"),
                DateTimeOffset.Parse(data.GetProperty("dtStart").GetString()!));
            Assert.Equal(deletedRecurrenceId, data.GetProperty("recurrenceId").GetString());
            Assert.Equal(seriesMaster.Id, data.GetProperty("seriesMasterId").GetGuid());
            Assert.False(data.GetProperty("isException").GetBoolean());
        }

        using (var taskResponse = await otherClient.GetAsync($"/api/v1/calendar/tasks/{task.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, taskResponse.StatusCode);
            Assert.Equal(40401, (await AuthRegistrationTestHost.ReadErrorAsync(taskResponse)).Code);
        }
        using (var eventResponse = await otherClient.GetAsync(
                   $"/api/v1/calendar/events/{calendarEvent.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, eventResponse.StatusCode);
            Assert.Equal(40401, (await AuthRegistrationTestHost.ReadErrorAsync(eventResponse)).Code);
        }
        using (var occurrenceResponse = await otherClient.GetAsync(
                   $"/api/v1/calendar/events/{seriesMaster.Id:D}?occurrence={Uri.EscapeDataString(recurrenceId)}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, occurrenceResponse.StatusCode);
            Assert.Equal(40401, (await AuthRegistrationTestHost.ReadErrorAsync(occurrenceResponse)).Code);
        }
    }
}
