using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Api.DTOs;
using Pim.Api.Endpoints;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Pim.UnitTests.Api;
using Pim.Module.Calendar.Entities;
using Xunit;

namespace Pim.UnitTests.RecycleBin;

public sealed class RecycleBinEndpointsTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory = AuthRegistrationTestHost.Create(
        AuthRegistrationTestHost.NewDbName("q03-http"));

    [Fact]
    public async Task UnifiedRoutes_RequireAuthenticationAndValidatePurgeRequest()
    {
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/v1/recycle-bin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync("/api/v1/recycle-bin/purge", new { })).StatusCode);

        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "q03-http-user");
        using var client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);

        var listed = await client.GetAsync("/api/v1/recycle-bin?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var page = (await listed.Content
            .ReadFromJsonAsync<ApiResponse<UnifiedRecycleBinPageDto>>())!.Data!;
        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);

        var invalid = await client.GetAsync("/api/v1/recycle-bin?domain=unknown");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(40001, (await invalid.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        var empty = await client.PostAsJsonAsync(
            "/api/v1/recycle-bin/purge",
            new RecycleBinPurgeRequest([], Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(40001, (await empty.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        var missingOperation = await client.PostAsJsonAsync(
            "/api/v1/recycle-bin/purge",
            new
            {
                items = new[]
                {
                    new
                    {
                        domain = RecycleBinDomains.Note,
                        id = Guid.NewGuid(),
                        expectedDeletedAt = DateTimeOffset.UtcNow
                    }
                }
            });
        Assert.Equal(HttpStatusCode.BadRequest, missingOperation.StatusCode);
        Assert.Equal(40001,
            (await missingOperation.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        var missingDeletedAt = await client.PostAsJsonAsync(
            "/api/v1/recycle-bin/purge",
            new
            {
                items = new[] { new { domain = RecycleBinDomains.Note, id = Guid.NewGuid() } },
                operationId = Guid.NewGuid()
            });
        Assert.Equal(HttpStatusCode.BadRequest, missingDeletedAt.StatusCode);
        Assert.Equal(40001,
            (await missingDeletedAt.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        var nullItems = await client.PostAsJsonAsync(
            "/api/v1/recycle-bin/purge",
            new { items = (object?)null, operationId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, nullItems.StatusCode);
        Assert.Equal(40001, (await nullItems.Content.ReadFromJsonAsync<ApiResponse<string>>())!.Code);

        var invalidRestore = await client.PostAsJsonAsync(
            "/api/v1/recycle-bin/restore",
            new { items = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, invalidRestore.StatusCode);
    }

    [Fact]
    public async Task CalendarImpactCountsOnlyMembersOfTheSelectedBookAndDeletionGroup()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "q03-impact");
        using var client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var deletedAt = DateTimeOffset.UtcNow;
        var group = Guid.NewGuid();
        var earlier = Guid.NewGuid();
        CalendarEntity Book() => new()
        {
            UserId = session.UserId, Name = "同名日历", Kind = "calendar",
            DeletedAt = deletedAt, DeletedByOperationId = group
        };
        EventEntity Member(CalendarEntity book, Guid operation) => new()
        {
            Calendar = book, CalendarId = book.Id, Uid = Guid.NewGuid().ToString("N"),
            Title = "已回收日程", DtStart = deletedAt, DtEnd = deletedAt.AddHours(1),
            DeletedAt = deletedAt, DeletedByOperationId = operation
        };
        TaskEntity DeletedTask() => new()
        {
            UserId = session.UserId, Uid = Guid.NewGuid().ToString("N"), Title = "批量回收任务",
            DeletedAt = deletedAt, DeletedByOperationId = earlier
        };
        TaskEntity BookTask(CalendarEntity book, Guid operation) => new()
        {
            UserId = session.UserId, Calendar = book, CalendarId = book.Id,
            Uid = Guid.NewGuid().ToString("N"), Title = "任务本成员",
            DeletedAt = deletedAt, DeletedByOperationId = operation
        };

        // One deletion operation can contain multiple books and independent items.
        var first = Book();
        var second = Book();
        var taskBook = new CalendarEntity
        {
            UserId = session.UserId, Name = "任务本", Kind = "task",
            DeletedAt = deletedAt, DeletedByOperationId = group
        };
        var independent = new[] { Member(first, earlier), Member(first, earlier) };
        var tasks = new[] { DeletedTask(), DeletedTask() };
        db.AddRange(first, second, taskBook, Member(first, group), Member(second, group),
            Member(second, group), BookTask(taskBook, group), BookTask(taskBook, group));
        db.AddRange(independent);
        db.AddRange(tasks);
        await db.SaveChangesAsync();

        var page = (await client.GetFromJsonAsync<ApiResponse<UnifiedRecycleBinPageDto>>(
            "/api/v1/recycle-bin"))!.Data!;
        Assert.Equal(7, page.TotalCount);
        var counts = page.Items.ToDictionary(item => item.Id, item => item.AffectedCount);
        Assert.Equal(2, counts[first.Id]);
        Assert.Equal(3, counts[second.Id]);
        Assert.Equal(3, counts[taskBook.Id]);
        Assert.All(independent, item => Assert.Equal(1, counts[item.Id]));
        Assert.All(tasks, item => Assert.Equal(1, counts[item.Id]));
    }

    [Fact]
    public async Task CalendarImpactUsesCompleteGroupsBeforePagingAndKeepsIndependentIdentities()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "q03-calendar-pages");
        using var client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var deletedAt = DateTimeOffset.UtcNow;
        var group = Guid.NewGuid();
        var book = new CalendarEntity
        {
            UserId = session.UserId, Name = "跨页回收", Kind = "calendar",
            DeletedAt = deletedAt, DeletedByOperationId = group
        };
        db.Add(book);
        var independent = new List<Guid>();
        for (var index = 0; index < 218; index++)
        {
            var belongsToBook = index < 113;
            var entry = new EventEntity
            {
                Id = index == 113 ? book.Id : Guid.NewGuid(), Calendar = book, CalendarId = book.Id,
                Uid = Guid.NewGuid().ToString("N"), Title = $"日程 {index}",
                DtStart = deletedAt, DtEnd = deletedAt.AddHours(1), DeletedAt = deletedAt,
                DeletedByOperationId = belongsToBook ? group : Guid.Empty
            };
            db.Add(entry);
            if (!belongsToBook) independent.Add(entry.Id);
        }
        // A legacy task linked to a calendar of the wrong kind must stay separately visible.
        var misplaced = new TaskEntity
        {
            UserId = session.UserId, Calendar = book, CalendarId = book.Id,
            Uid = Guid.NewGuid().ToString("N"), Title = "单独回收的任务",
            DeletedAt = deletedAt, DeletedByOperationId = group
        };
        db.Add(misplaced);
        await db.SaveChangesAsync();

        var items = new List<UnifiedRecycleBinItemDto>();
        for (var pageNumber = 1; pageNumber <= 3; pageNumber++)
        {
            var page = (await client.GetFromJsonAsync<ApiResponse<UnifiedRecycleBinPageDto>>(
                $"/api/v1/recycle-bin?page={pageNumber}&pageSize=50"))!.Data!;
            Assert.Equal(107, page.TotalCount);
            items.AddRange(page.Items);
        }
        Assert.Equal(107, items.DistinctBy(item => (item.Type, item.Id)).Count());
        Assert.Equal(114, Assert.Single(items, item => item.Type == "calendar" && item.Id == book.Id).AffectedCount);
        Assert.Equal(1, Assert.Single(items, item => item.Type == "task" && item.Id == misplaced.Id).AffectedCount);
        var events = items.Where(item => item.Type == "event").ToArray();
        Assert.Equal(independent.OrderBy(id => id), events.Select(item => item.Id));
        Assert.All(events, item => Assert.Equal(1, item.AffectedCount));

        // The current purge contract identifies an item by domain, id and deletion time.
        // It cannot disambiguate this pair, so neither object may be removed.
        using var purge = await client.PostAsJsonAsync("/api/v1/recycle-bin/purge",
            new RecycleBinPurgeRequest([new(RecycleBinDomains.Calendar, book.Id, deletedAt)], Guid.NewGuid()));
        var result = (await purge.Content.ReadFromJsonAsync<ApiResponse<RecycleBinBatchReceiptDto>>())!.Data!;
        var refused = Assert.Single(result.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, refused.Status);
        Assert.Equal(40901, refused.ErrorCode);
        Assert.True(await db.Set<CalendarEntity>().IgnoreQueryFilters().AnyAsync(row => row.Id == book.Id));
        Assert.True(await db.Set<EventEntity>().IgnoreQueryFilters().AnyAsync(row => row.Id == book.Id));
    }

    [Fact]
    public async Task Purge_SameOperationIdReplaysReceiptAndDifferentPayloadIs409()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "q03-http-operation");
        Guid eventId;
        DateTimeOffset deletedAt;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var calendar = new CalendarEntity
            {
                UserId = session.UserId,
                Name = "幂等回执日历",
                Kind = "calendar",
                Color = "#2563EB"
            };
            deletedAt = DateTimeOffset.FromUnixTimeMilliseconds(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var evt = new EventEntity
            {
                Calendar = calendar,
                CalendarId = calendar.Id,
                Title = "幂等回执日程",
                Uid = Guid.NewGuid().ToString("N"),
                DtStart = deletedAt.AddHours(1),
                DtEnd = deletedAt.AddHours(2),
                DeletedAt = deletedAt,
                DeletedByOperationId = Guid.NewGuid(),
                DeletedByOperationKind = "single"
            };
            var otherDomain = new TaskEntity
            {
                Id = evt.Id, UserId = session.UserId, Uid = Guid.NewGuid().ToString("N"),
                Title = "与日程同标识的任务", DeletedAt = deletedAt, DeletedByOperationId = Guid.NewGuid()
            };
            db.AddRange(calendar, evt, otherDomain);
            await db.SaveChangesAsync();
            eventId = evt.Id;
        }

        using var client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);
        var operationId = Guid.NewGuid();
        var request = new RecycleBinPurgeRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Calendar, eventId, deletedAt)
        ], operationId);

        var firstResponse = await client.PostAsJsonAsync("/api/v1/recycle-bin/purge", request);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = (await firstResponse.Content
            .ReadFromJsonAsync<ApiResponse<RecycleBinBatchReceiptDto>>())!.Data!;
        Assert.Equal("purge", first.Action);
        Assert.Equal(1, first.Succeeded);
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(first.Items).Status);
        using (var verify = _factory.Services.CreateScope())
        {
            var db = verify.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.False(await db.Set<EventEntity>().IgnoreQueryFilters().AnyAsync(row => row.Id == eventId));
            Assert.True(await db.Set<TaskEntity>().IgnoreQueryFilters().AnyAsync(row => row.Id == eventId));
        }

        var replayResponse = await client.PostAsJsonAsync("/api/v1/recycle-bin/purge", request);
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        var replay = (await replayResponse.Content
            .ReadFromJsonAsync<ApiResponse<RecycleBinBatchReceiptDto>>())!.Data!;
        Assert.Equal(first.ReceiptId, replay.ReceiptId);
        Assert.Equal(operationId, replay.OperationId);
        Assert.Equal(first.Items, replay.Items);

        var conflictResponse = await client.PostAsJsonAsync(
            "/api/v1/recycle-bin/purge",
            new RecycleBinPurgeRequest(
            [
                new RecycleBinItemRef(
                    RecycleBinDomains.Calendar,
                    eventId,
                    deletedAt.AddSeconds(-1))
            ], operationId));
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        var (code, _) = await AuthRegistrationTestHost.ReadErrorAsync(conflictResponse);
        Assert.Equal(40902, code);
    }

    public void Dispose() => _factory.Dispose();
}
