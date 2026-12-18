using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pim.Api.DTOs;
using Pim.Api.Endpoints;
using Pim.Core.Common;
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
public sealed class CalendarBookPurgeRealDbTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

    [SkippableTheory]
    [InlineData("calendar", "events", "calendar", RecycleBinDomains.Calendar)]
    [InlineData("task", "tasks", "tasks", RecycleBinDomains.Task)]
    public async Task PurgeBook_RequiresSeparatePurgeOfEarlierMember_AndReplaysBothOutcomes(
        string kind, string childRoute, string listDomain, string purgeDomain)
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_book_scope");
        await temp.MigrateAsync();
        var db = temp.Db;
        var owner = new UserEntity
        {
            Username = "q03-book-owner",
            Email = "q03-book-owner@example.com",
            PasswordHash = "hash"
        };
        var book = new CalendarEntity { UserId = owner.Id, Kind = kind, Name = "待清理的本" };
        db.AddRange(owner, book);
        var firstId = AddMember(db, book, "先单独删除的 A");
        var groupedId = AddMember(db, book, "随本删除的 B");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var root = Directory.CreateTempSubdirectory("pim-q03-book-");
        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("DisableHangfire", "true");
                builder.UseSetting("ConnectionStrings:DefaultConnection", temp.ConnectionString);
                builder.UseSetting("DataProtection:KeysPath", Path.Combine(root.FullName, "dp"));
                builder.UseSetting("ManagedStorage:Root", Path.Combine(root.FullName, "managed"));
                builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(root.FullName, "notes"));
            });
            using var client = factory.CreateClient();
            var jwt = factory.Services.GetRequiredService<JwtService>();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", jwt.GenerateAccessToken(owner.Id, owner.Username, owner.Role));

            using var deleteFirst = await client.DeleteAsync($"/api/v1/calendar/{childRoute}/{firstId}");
            deleteFirst.EnsureSuccessStatusCode();
            using var deleteBook = await client.DeleteAsync($"/api/v1/calendar/calendars/{book.Id}");
            deleteBook.EnsureSuccessStatusCode();
            var page = (await client.GetFromJsonAsync<ApiResponse<UnifiedRecycleBinPageDto>>(
                $"/api/v1/recycle-bin?domain={listDomain}"))!.Data!;
            Assert.Equal(2, page.TotalCount);
            var first = Assert.Single(page.Items, item => item.Id == firstId);
            var parent = Assert.Single(page.Items, item => item.Id == book.Id);
            Assert.Equal(1, first.AffectedCount);
            Assert.Equal(2, parent.AffectedCount);
            Assert.DoesNotContain(page.Items, item => item.Id == groupedId);

            var bookDeletedAt = parent.RecycledAt!.Value;
            var firstDeletedAt = first.RecycledAt!.Value;
            var request = new RecycleBinPurgeRequest(
                [new RecycleBinItemRef(purgeDomain, book.Id, bookDeletedAt)], Guid.NewGuid());
            var blocked = await PurgeAsync(client, request);
            Assert.Equal(0, blocked.Succeeded);
            Assert.Equal(1, blocked.Failed);
            var error = Assert.Single(blocked.Items);
            Assert.Equal(book.Id, error.Id);
            Assert.Equal(RecycleBinItemStatuses.Failed, error.Status);
            Assert.Equal(40901, error.ErrorCode);
            Assert.Contains("其他删除组", error.Message);
            Assert.Contains(kind == "task" ? "任务" : "日程", error.Message);
            var books = db.Set<CalendarEntity>().IgnoreQueryFilters().Where(b => b.Id == book.Id);
            var members = kind == "task"
                ? db.Set<TaskEntity>().IgnoreQueryFilters().Where(t => t.CalendarId == book.Id).Select(t => t.Id)
                : db.Set<EventEntity>().IgnoreQueryFilters().Where(e => e.CalendarId == book.Id).Select(e => e.Id);
            Assert.True(await books.AnyAsync());
            Assert.Equal(2, await members.CountAsync());
            Assert.False(await db.RecycleBinPurgeIntents.AnyAsync());
            var audit = db.AuditLogs.Where(row => row.Action == "calendar.recycle_bin.purge");
            Assert.False(await audit.AnyAsync());

            var separate = await PurgeAsync(client, new RecycleBinPurgeRequest(
                [new RecycleBinItemRef(purgeDomain, firstId, firstDeletedAt)], Guid.NewGuid()));
            Assert.Equal(1, separate.Succeeded);
            Assert.Equal(groupedId, await members.SingleAsync());
            var firstReceipt = await db.RecycleBinPurgeIntents.AsNoTracking().SingleAsync();
            Assert.Equal(firstId, firstReceipt.ItemId);
            Assert.Equal(first.RecycledAt, firstReceipt.ExpectedDeletedAt);

            // 条件已经满足，重放原失败请求仍须返回原回执，只有新确认才能清理本和 B。
            var failedReplay = await PurgeAsync(client, request);
            Assert.Equal(blocked.ReceiptId, failedReplay.ReceiptId);
            Assert.Equal(error, Assert.Single(failedReplay.Items));
            Assert.True(await books.AnyAsync());
            Assert.Equal(groupedId, await members.SingleAsync());

            var confirmed = request with { OperationId = Guid.NewGuid() };
            var success = await PurgeAsync(client, confirmed);
            Assert.Equal(1, success.Succeeded);
            var replay = await PurgeAsync(client, confirmed);
            Assert.Equal(success.ReceiptId, replay.ReceiptId);
            Assert.Equal(success.Items, replay.Items);
            Assert.False(await books.AnyAsync());
            Assert.False(await members.AnyAsync());
            var receipts = await db.RecycleBinPurgeIntents.AsNoTracking().ToDictionaryAsync(row => row.ItemId);
            Assert.Equal(3, receipts.Count);
            Assert.Equal(firstReceipt.Id, receipts[firstId].Id);
            foreach (var id in new[] { firstId, book.Id, groupedId })
            {
                var row = receipts[id];
                var deletedAt = id == firstId ? firstDeletedAt : bookDeletedAt;
                Assert.Equal(owner.Id, row.UserId);
                Assert.Equal(purgeDomain, row.Domain);
                Assert.Equal(RecycleBinPurgePhases.Completed, row.Phase);
                Assert.Equal(deletedAt, row.ExpectedDeletedAt);
                Assert.Equal(RecycleBinPurgeGenerations.FromDeletedAt(deletedAt), row.Generation);
            }
            Assert.Equal(2, await audit.CountAsync());
            var bookAudit = await audit.SingleAsync(row => row.ResourceId == book.Id.ToString("D"));
            using var metadata = JsonDocument.Parse(bookAudit.MetadataJson);
            Assert.Equal("2", metadata.RootElement.GetProperty("affectedCount").GetString());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task LegacyBooks_MissingOrEmptyGroupCannotAuthorizeChildren_ButEmptyBookCanBePurged()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_book_legacy");
        await temp.MigrateAsync();
        var db = temp.Db;
        var ownerId = Guid.NewGuid();
        var service = CreateService(db, ownerId);

        // 即使时间戳完全相同，双方都缺组或只有成员缺组也不能推断为同一次删除。
        (string Kind, Guid? BookGroup, Guid? MemberGroup)[] cases =
        [
            ("calendar", null, null),
            ("task", Guid.Empty, Guid.Empty),
            ("calendar", Guid.NewGuid(), null),
            ("task", Guid.NewGuid(), Guid.Empty)
        ];
        foreach (var (kind, bookGroup, memberGroup) in cases)
        {
            var book = new CalendarEntity
            {
                UserId = ownerId,
                Kind = kind,
                Name = "旧本",
                DeletedAt = Now,
                DeletedByOperationId = bookGroup
            };
            db.Add(book);
            var childId = AddMember(db, book, "旧条目", memberGroup);
            await db.SaveChangesAsync();
            var page = await service.ListAsync("all", null, null, null, 1, 10);
            Assert.Equal(2, page.TotalCount);
            var parent = Assert.Single(page.Items, item => item.Id == book.Id);
            Assert.Equal(bookGroup == Guid.Empty ? null : bookGroup, parent.DeletedByOperationId);
            Assert.Null(Assert.Single(page.Items, item => item.Id == childId).DeletedByOperationId);
            var type = kind == "task" ? "task-book" : "calendar";
            var preview = await service.PreviewRestoreAsync(type, book.Id);
            Assert.Equal(1, preview.RestoreCount);
            Assert.Empty(preview.Samples);
            var error = await Assert.ThrowsAsync<DomainException>(() => service.PurgeAsync(type, book.Id, Now));
            Assert.Equal(40901, error.ErrorCode);
            Assert.Contains("无法确认", error.Message);
            Assert.False(await db.RecycleBinPurgeIntents.AnyAsync(r => r.ItemId == book.Id || r.ItemId == childId));

            Assert.Equal(1, await service.PurgeAsync(kind == "task" ? "task" : "event", childId, Now));
            Assert.Equal(1, await service.PurgeAsync(type, book.Id, Now));
        }
    }

    [SkippableTheory]
    [InlineData("calendar", "calendar")]
    [InlineData("task", "task-book")]
    public async Task PurgeBook_HoldsParentAndMemberLocksThroughReceiptWrite(string kind, string type)
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_book_locks");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity
        {
            UserId = Guid.NewGuid(), Kind = kind, Name = "并发清理",
            DeletedAt = Now, DeletedByOperationId = Guid.NewGuid()
        };
        db.Add(book);
        var memberId = AddMember(db, book, "同组条目", book.DeletedByOperationId);
        await db.SaveChangesAsync();

        await using var observer = new NpgsqlConnection(temp.ConnectionString);
        await observer.OpenAsync();
        var checkedLocks = false;
        db.SavingChanges += (_, _) =>
        {
            if (!db.ChangeTracker.Entries<RecycleBinPurgeIntentEntity>().Any(e => e.State == EntityState.Added))
                return;
            // 另一连接分别尝试新增成员的外键检查、改写已有成员。NOWAIT 消除对时序和超时的依赖。
            AssertLocked("SELECT id FROM calendars WHERE id = @id FOR KEY SHARE NOWAIT", book.Id);
            var memberSql = kind == "task"
                ? "SELECT id FROM tasks WHERE id = @id FOR NO KEY UPDATE NOWAIT"
                : "SELECT id FROM events WHERE id = @id FOR NO KEY UPDATE NOWAIT";
            AssertLocked(memberSql, memberId);
            checkedLocks = true;
        };

        Assert.Equal(2, await CreateService(db, book.UserId).PurgeAsync(type, book.Id, Now));
        Assert.True(checkedLocks);

        void AssertLocked(string sql, Guid id)
        {
            using var command = new NpgsqlCommand(sql, observer);
            command.Parameters.AddWithValue("id", id);
            var error = Assert.Throws<PostgresException>(() => command.ExecuteScalar());
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
        }
    }

    private static CalendarRecycleBinService CreateService(PimDbContext db, Guid ownerId) =>
        new(db, new CurrentUser(ownerId), new CalendarAuditWriter(new AuditLogService(db)));

    private static async Task<RecycleBinBatchReceiptDto> PurgeAsync(HttpClient client, RecycleBinPurgeRequest request)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/recycle-bin/purge", request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ApiResponse<RecycleBinBatchReceiptDto>>())!.Data!;
    }

    private static Guid AddMember(PimDbContext db, CalendarEntity book, string title, Guid? group = null)
    {
        var id = Guid.NewGuid();
        if (book.Kind == "task")
        {
            db.Add(new TaskEntity
            {
                Id = id, UserId = book.UserId, CalendarId = book.Id, Uid = id.ToString("N"), Title = title,
                DeletedAt = book.DeletedAt, DeletedByOperationId = group
            });
        }
        else
        {
            db.Add(new EventEntity
            {
                Id = id, CalendarId = book.Id, Uid = id.ToString("N"), Title = title,
                DtStart = Now, DtEnd = Now.AddHours(1),
                DeletedAt = book.DeletedAt, DeletedByOperationId = group
            });
        }
        return id;
    }

    private sealed class CurrentUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId => id;
        public string? Role => "user";
    }
}
