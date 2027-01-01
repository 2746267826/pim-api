using System.Data.Common;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Operations;
using Pim.Infrastructure.Storage;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;
using Pim.UnitTests.Calendar;
using Xunit;

namespace Pim.UnitTests.Harness.RealDb;

[Trait("DataSource", "RealDb")]
public sealed class CalendarAttachmentLockRealDbTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
    private const string Rule = "FREQ=DAILY;COUNT=3";
    private const string GraphEvent = """
        {"@odata.etag":"after","id":"remote","subject":"服务端变更","type":"singleInstance","iCalUId":"remote@outlook",
         "start":{"dateTime":"2026-11-25T10:00:00Z","timeZone":"UTC"},
         "end":{"dateTime":"2026-11-25T11:00:00Z","timeZone":"UTC"},
         "changeKey":"after","hasAttachments":true}
        """;
    private const string GraphSeriesMaster = """
        {"id":"remote","subject":"系列服务端变更","type":"seriesMaster","iCalUId":"remote@outlook",
         "start":{"dateTime":"2026-11-25T10:00:00Z","timeZone":"UTC"},
         "end":{"dateTime":"2026-11-25T11:00:00Z","timeZone":"UTC"},
         "recurrence":{"pattern":{"type":"daily","interval":1},
         "range":{"type":"numbered","startDate":"2026-11-25","numberOfOccurrences":3}},
         "changeKey":"after","hasAttachments":false}
        """;

    [SkippableFact]
    public async Task NativeWrites_HoldNewFileLocksThroughSave_AndOnlyKeepOldLinksOnTheirOwnEvent()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_event_files");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity { UserId = Guid.NewGuid(), Name = "日历" };
        var first = Provider(book.UserId);
        var second = Provider(book.UserId);
        var files = Enumerable.Range(0, 7).Select(i => File(i % 2 == 0 ? first : second)).ToArray();
        db.AddRange(book, first, second);
        db.AddRange(files);
        await db.SaveChangesAsync();

        await using var writer = new PimDbContext(WriterOptions(temp).Options);
        var calendar = Service(writer, book.UserId);
        await using var observer = new NpgsqlConnection(temp.ConnectionString);
        await observer.OpenAsync();
        Guid[] expected = [files[0].Id, files[1].Id];
        var checks = 0;
        writer.SavedChanges += (_, _) =>
        {
            // Probe after EF has written the event, while the surrounding transaction must still be open.
            if (expected.Length == 0) return;
            Assert.NotNull(writer.Database.CurrentTransaction);
            foreach (var id in expected)
            {
                using var probe = new NpgsqlCommand("SELECT id FROM file_items WHERE id = @id FOR UPDATE NOWAIT", observer);
                probe.Parameters.AddWithValue("id", id);
                var error = Assert.Throws<PostgresException>(() => probe.ExecuteScalar());
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
                checks++;
            }
        };

        var master = await calendar.CreateEventAsync(new CreateEventRequest(
            book.Id, "主项", null, null, Start, Start.AddHours(1), Rule,
            AttachmentReferences: [Reference(files[1]), Reference(files[0])]), default);
        var edit = new UpdateEventRequest(book.Id, "例外", null, null, Start, Start.AddHours(1), Rule,
            RecurrenceId: Start.ToString("O"), AttachmentReferences: [Reference(files[2])]);
        expected = [files[2].Id];
        var occurrence = await calendar.UpdateEventAsync(master.Id, edit, "this", default);
        Assert.NotEqual(master.Id, occurrence.Id);
        expected = [files[3].Id];
        var fromMaster = await calendar.UpdateEventAsync(occurrence.Id,
            edit with { AttachmentReferences = [Reference(files[3])] }, "this", master.Id, occurrence.UpdatedAt, default);
        Assert.Equal(occurrence.Id, fromMaster.Id);
        expected = [files[4].Id];
        occurrence = await calendar.UpdateEventAsync(occurrence.Id,
            edit with { AttachmentReferences = [Reference(files[4])] }, "this", master.Id, fromMaster.UpdatedAt, default);
        expected = [files[5].Id];
        var fromOccurrence = await calendar.UpdateEventAsync(occurrence.Id,
            edit with { AttachmentReferences = [Reference(files[5])] }, "series", default);
        Assert.Equal(master.Id, fromOccurrence.Id);
        expected = [files[6].Id];
        var replace = edit with { Title = "系列", RecurrenceId = null, AttachmentReferences = [Reference(files[6])] };
        await calendar.UpdateEventAsync(master.Id, replace, default);
        Assert.Equal(files.Length, checks);

        expected = [];
        await db.Set<FileItemEntity>().Where(item => item.Id == files[6].Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsDeleted, true));
        var retained = await calendar.UpdateEventAsync(master.Id, replace with { Title = "仅改标题" }, default);
        Assert.Equal(Reference(files[6]), Assert.Single(retained.AttachmentReferences!));
        var copy = replace with { RecurrenceId = Start.AddDays(1).ToString("O") };
        await Assert.ThrowsAsync<DomainException>(() => calendar.UpdateEventAsync(master.Id, copy, "this", default));
        await writer.SaveChangesAsync();
        Assert.Equal(2, await db.Set<EventEntity>().CountAsync());
        var stored = await db.Set<EventEntity>().AsNoTracking().SingleAsync(e => e.Id == master.Id);
        Assert.Equal("仅改标题", stored.Title);
        Assert.Equal(Reference(files[6]), Assert.Single(EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson)));
    }

    [SkippableFact]
    public async Task FileChangesAfterFirstRead_CannotCommitNewLinksOrLeakFailedDraftsIntoAnotherSave()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_event_file_race");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity { UserId = Guid.NewGuid(), Name = "日历" };
        var other = Provider(Guid.NewGuid());
        var original = new EventEntity
        {
            CalendarId = book.Id, Uid = "original", Title = "原始日程", DtStart = Start, DtEnd = Start.AddHours(1)
        };
        db.AddRange(book, other, original);
        await db.SaveChangesAsync();

        foreach (var change in new[] { "purge", "trash", "transfer", "disconnect" })
        {
            var provider = Provider(book.UserId);
            var file = File(provider);
            db.AddRange(provider, file);
            await db.SaveChangesAsync();
            var row = db.Set<FileItemEntity>().Where(item => item.Id == file.Id);
            var race = new AfterFirstFileRead(() => change switch
            {
                "purge" => row.ExecuteDeleteAsync(),
                "trash" => row.ExecuteUpdateAsync(s => s.SetProperty(item => item.IsDeleted, true)),
                "transfer" => row.ExecuteUpdateAsync(s => s.SetProperty(item => item.ProviderId, other.Id)),
                _ => db.Set<FileProviderEntity>().Where(p => p.Id == provider.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "disconnected"))
            });
            await using var writer = new PimDbContext(WriterOptions(temp).AddInterceptors(race).Options);
            var calendar = Service(writer, book.UserId);
            Task<EventResponse> WriteAsync() => change == "purge"
                ? calendar.CreateEventAsync(new CreateEventRequest(book.Id, "新建", null, null,
                    Start, Start.AddHours(1), null, AttachmentReferences: [Reference(file)]), default)
                : calendar.UpdateEventAsync(original.Id, new UpdateEventRequest(book.Id, "修改", null, null,
                    Start, Start.AddHours(1), null, AttachmentReferences: [Reference(file)]), default);
            var error = await Assert.ThrowsAsync<DomainException>(WriteAsync);
            Assert.True(race.Fired);
            Assert.Equal(02009, error.ErrorCode);
            Assert.Contains(file.Name, error.Message);
            await writer.SaveChangesAsync();
            var persisted = await db.Set<EventEntity>().AsNoTracking().SingleAsync();
            Assert.Equal("原始日程", persisted.Title);
            Assert.Equal("[]", persisted.AttachmentReferencesJson);
        }
    }

    [SkippableFact]
    public async Task NativeWrites_CommitAcknowledgementLoss_DoesNotReplayOrRejectCommittedEvents()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_event_commit_ack");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity { UserId = Guid.NewGuid(), Name = "日历" };
        var provider = Provider(book.UserId);
        var first = File(provider);
        var second = File(provider);
        db.AddRange(book, provider, first, second);
        await db.SaveChangesAsync();

        var lostAcknowledgements = new CommitAcknowledgementLoss(2);
        await using var writer = new PimDbContext(WriterOptions(temp).AddInterceptors(lostAcknowledgements).Options);
        var calendar = Service(writer, book.UserId);
        var created = await calendar.CreateEventAsync(new CreateEventRequest(
            book.Id, "新建", null, null, Start, Start.AddHours(1), null,
            AttachmentReferences: [Reference(first)]), default);
        var updated = await calendar.UpdateEventAsync(created.Id, new UpdateEventRequest(
            book.Id, "更新", null, null, Start, Start.AddHours(1), null,
            AttachmentReferences: [Reference(second)]), default);

        Assert.Equal(2, lostAcknowledgements.LostCount);
        Assert.Equal("更新", updated.Title);
        Assert.Equal(Reference(second), Assert.Single(updated.AttachmentReferences!));
        var stored = await db.Set<EventEntity>().AsNoTracking().SingleAsync(evt => evt.Id == created.Id);
        Assert.Equal("更新", stored.Title);
        Assert.Equal(Reference(second), Assert.Single(EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson)));
        Assert.Equal(1, await db.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task BuiltinSourceAlreadyTrashed_ActiveIndexAloneCannotAuthorizeANewLink()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_local_attachment");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity { UserId = Guid.NewGuid(), Name = "日历" };
        var account = new FileProviderEntity
        {
            Id = LocalFileProvider.IdFor(book.UserId), UserId = book.UserId,
            Provider = LocalFileProvider.Key, Status = "connected"
        };
        var root = Directory.CreateTempSubdirectory("q03-local-link-");
        try
        {
            var store = new LocalFileStore(new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions { Root = root.FullName })));
            var item = File(account);
            using var content = new MemoryStream([1, 2]);
            var entry = await store.CreateAsync(book.UserId, account.Id, LocalFileStore.RootId, "/",
                item.Name, false, content, "application/pdf", 2);
            item.ExternalFileId = entry.Id;
            db.AddRange(book, account, item);
            await db.SaveChangesAsync();
            var attachments = new EventAttachmentService(db, localFiles: store);
            var calendar = new CalendarService(db, new CurrentUser(book.UserId),
                new RecurrenceService(NullLogger<RecurrenceService>.Instance), attachments);
            await attachments.ValidatePimFileReferenceAsync(book.UserId, Reference(item), default);
            await store.SetTrashedAsync(book.UserId, account.Id, entry.Id, true);
            var draft = new CreateEventRequest(book.Id, "新建", null, null, Start, Start.AddHours(1), null,
                AttachmentReferences: [Reference(item)]);
            await Assert.ThrowsAsync<DomainException>(() => calendar.CreateEventAsync(draft, default));
            Assert.False(await db.Set<EventEntity>().AnyAsync());
            await store.SetTrashedAsync(book.UserId, account.Id, entry.Id, false);
            var result = await calendar.CreateEventAsync(draft, default);
            Assert.Equal(Reference(item), Assert.Single(result.AttachmentReferences!));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task BuiltinTrash_WaitsUntilCalendarAttachmentTransactionCommits()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_local_attachment_race");
        await temp.MigrateAsync();
        var db = temp.Db;
        var book = new CalendarEntity { UserId = Guid.NewGuid(), Name = "日历" };
        var account = new FileProviderEntity
        {
            Id = LocalFileProvider.IdFor(book.UserId), UserId = book.UserId,
            Provider = LocalFileProvider.Key, Status = "connected"
        };
        var root = Directory.CreateTempSubdirectory("q03-local-attachment-race-");
        try
        {
            var store = new LocalFileStore(new ManagedBinaryStore(
                Options.Create(new ManagedBinaryOptions { Root = root.FullName })));
            using var content = new MemoryStream([1, 2]);
            var entry = await store.CreateAsync(book.UserId, account.Id, LocalFileStore.RootId, "/",
                "会议资料.pdf", false, content, "application/pdf", 2);
            var file = new FileItemEntity
            {
                ProviderId = account.Id, ExternalFileId = entry.Id, Name = entry.Name,
                Path = "/" + entry.Name
            };
            db.AddRange(book, account, file);
            await db.SaveChangesAsync();

            await using var writer = new PimDbContext(WriterOptions(temp).Options);
            var attachments = new EventAttachmentService(writer, localFiles: store);
            var calendar = new CalendarService(writer, new CurrentUser(book.UserId),
                new RecurrenceService(NullLogger<RecurrenceService>.Instance), attachments);
            var reference = Reference(file);
            Task<bool>? directoryRead = null;
            Task? trash = null;
            writer.SavedChanges += (_, _) =>
            {
                if (directoryRead is not null) return;
                Assert.NotNull(writer.Database.CurrentTransaction);
                directoryRead = store.TransactionAsync(book.UserId, account.Id,
                    entries => Task.FromResult(entries[entry.Id].Trashed), write: false, default);
                trash = store.SetTrashedAsync(book.UserId, account.Id, entry.Id, true);
                Assert.False(directoryRead.IsCompleted);
                Assert.False(trash.IsCompleted);
            };

            await calendar.CreateEventAsync(new CreateEventRequest(book.Id, "使用内置文件", null, null,
                Start, Start.AddHours(1), null, AttachmentReferences: [reference]), default);

            Assert.NotNull(directoryRead);
            Assert.NotNull(trash);
            await Task.WhenAll(directoryRead!, trash!);
            await using var indexWriter = new PimDbContext(WriterOptions(temp).Options);
            Assert.Equal(1, await indexWriter.Set<FileItemEntity>().Where(item => item.Id == file.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsDeleted, true)));
            var stored = await indexWriter.Set<EventEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(reference, Assert.Single(EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson)));
            Assert.DoesNotContain(await store.ListAsync(book.UserId, account.Id), item => item.Id == entry.Id);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task OutlookWriteback_FilePurgedDuringGraphCall_DoesNotSaveLinkOrReportSuccess()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_outlook_write");
        await temp.MigrateAsync();
        var db = temp.Db;
        foreach (var operation in new[] { "create", "update" })
        {
            var (owner, binding, target, file) = await SeedOutlookAsync(db, operation == "update");
            await using var writer = new PimDbContext(WriterOptions(temp).Options);
            using var handler = new ScriptedHttpMessageHandler();
            var removed = 0;
            if (operation == "update")
            {
                handler.Enqueue(request =>
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return JsonResponse(GraphEvent);
                });
            }
            handler.Enqueue(_ =>
            {
                removed = db.Set<FileItemEntity>().Where(row => row.Id == file.Id).ExecuteDelete();
                return JsonResponse(GraphEvent);
            });
            var service = new OutlookEventWriteService(writer, Graph(handler), new CalendarAuditWriter(new AuditLogService(writer)),
                TimeProvider.System, NullLogger<OutlookEventWriteService>.Instance);
            var draft = new CreateEventRequest(binding.PimCalendarId, "提交", null, null, Start, Start.AddHours(1),
                null, AttachmentReferences: [Reference(file)]);
            var request = new OutlookWriteRequest(operation, binding.Id, target?.Id, draft, "instance", Guid.NewGuid());
            var result = await service.ExecuteAsync(owner, request, default);
            Assert.Equal(1, removed);
            Assert.Equal("unknown", result.Status);
            Assert.Equal("OPERATION_OUTCOME_UNKNOWN", result.ErrorCode);
            var ledger = await db.Set<OutlookWritebackOperationEntity>().AsNoTracking().SingleAsync(row => row.UserId == owner);
            Assert.Equal("unknown", ledger.State);
            Assert.Null(ledger.ResultEventId);
            var events = await db.Set<EventEntity>().AsNoTracking().Where(e => e.CalendarId == binding.PimCalendarId).ToListAsync();
            if (target is null) Assert.Empty(events);
            else Assert.Equal("[]", Assert.Single(events).AttachmentReferencesJson);
            if (operation == "update")
                handler.Enqueue(HttpStatusCode.ServiceUnavailable);
            Assert.Equal("unknown", (await service.ExecuteAsync(owner, request, default)).Status);
            Assert.Equal(operation == "update" ? 3 : 1, handler.Requests.Count);
            Assert.Equal(operation == "update"
                ? new[] { HttpMethod.Get, HttpMethod.Patch, HttpMethod.Get }
                : new[] { HttpMethod.Post },
                handler.Requests.Select(item => item.Method));
        }
    }

    [SkippableFact]
    public async Task OutlookSeriesWrite_UsesMasterAttachmentBaselineWhenRequestStartsFromException()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_outlook_series_files");
        await temp.MigrateAsync();
        var db = temp.Db;
        var (owner, binding, master, file) = await SeedOutlookAsync(db, existing: true);
        var seriesMaster = master!;
        seriesMaster.IsSeriesMaster = true;
        seriesMaster.RRule = Rule;
        seriesMaster.OutlookEventType = "seriesMaster";
        seriesMaster.AttachmentReferencesJson = EventFieldCodec.SerializeAttachments([Reference(file)]);
        var exception = new EventEntity
        {
            CalendarId = binding.PimCalendarId,
            Uid = seriesMaster.Uid,
            Title = "系列例外",
            DtStart = Start.AddDays(1),
            DtEnd = Start.AddDays(1).AddHours(1),
            Source = "outlook",
            IsException = true,
            SeriesMasterId = seriesMaster.Id,
            RecurrenceId = Start.AddDays(1).ToString("O"),
            OutlookConnectionId = seriesMaster.OutlookConnectionId,
            OutlookCalendarBindingId = binding.Id,
            OutlookEventId = "occurrence",
            OutlookEventType = "exception",
            OutlookSeriesMasterId = seriesMaster.OutlookEventId
        };
        db.Add(exception);
        await db.SaveChangesAsync();
        await db.Set<FileItemEntity>().Where(item => item.Id == file.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsDeleted, true));

        await using var writer = new PimDbContext(WriterOptions(temp).Options);
        using var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, GraphSeriesMaster);
        var service = new OutlookEventWriteService(writer, Graph(handler),
            new CalendarAuditWriter(new AuditLogService(writer)), TimeProvider.System,
            NullLogger<OutlookEventWriteService>.Instance);
        var draft = new CreateEventRequest(binding.PimCalendarId, "系列修改", null, null,
            Start, Start.AddHours(1), Rule, AttachmentReferences: [Reference(file)]);
        var request = new OutlookWriteRequest("update", binding.Id, exception.Id, draft,
            "series", Guid.NewGuid(), ExpectedEtag: "before");

        var result = await service.ExecuteAsync(owner, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(seriesMaster.Id, result.Event!.Id);
        Assert.Equal(Reference(file), Assert.Single(result.Event.AttachmentReferences!));
        var storedMaster = await db.Set<EventEntity>().AsNoTracking().SingleAsync(item => item.Id == seriesMaster.Id);
        var storedException = await db.Set<EventEntity>().AsNoTracking().SingleAsync(item => item.Id == exception.Id);
        Assert.Equal(Reference(file), Assert.Single(EventFieldCodec.DeserializeAttachments(storedMaster.AttachmentReferencesJson)));
        Assert.Equal("[]", storedException.AttachmentReferencesJson);
    }

    [SkippableFact]
    public async Task OutlookSync_StaleHydrationCannotReintroduceAConcurrentlyRemovedFile()
    {
        RegisterModules();
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_outlook_sync");
        await temp.MigrateAsync();
        var db = temp.Db;
        var (owner, _, target, file) = await SeedOutlookAsync(db, existing: true);
        target!.AttachmentReferencesJson = EventFieldCodec.SerializeAttachments([Reference(file)]);
        await db.SaveChangesAsync();
        await using var writer = new PimDbContext(WriterOptions(temp).Options);
        using var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, $$"""{"value":[{{GraphEvent}}]}""");
        handler.Enqueue(_ =>
        {
            db.Set<EventEntity>().Where(e => e.Id == target.Id)
                .ExecuteUpdate(setters => setters.SetProperty(e => e.AttachmentReferencesJson, "[]"));
            db.Set<FileItemEntity>().Where(row => row.Id == file.Id).ExecuteDelete();
            return JsonResponse("""{"value":[{"@odata.type":"#microsoft.graph.fileAttachment","id":"att","name":"来源附件"}]}""");
        });
        var sync = new OutlookCalendarSyncService(writer, Graph(handler), TimeProvider.System,
            NullLogger<OutlookCalendarSyncService>.Instance);
        var batch = await sync.SyncAsync(owner, new OutlookSyncRequest("full-resources"), default);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(0, batch.UpdatedCount);
        Assert.False(await db.Set<FileItemEntity>().AnyAsync());
        var stored = await db.Set<EventEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("[]", stored.AttachmentReferencesJson);
        Assert.Equal("原始日程", stored.Title);
    }

    private static async Task<(Guid Owner, OutlookCalendarBindingEntity Binding, EventEntity? Target, FileItemEntity File)>
        SeedOutlookAsync(PimDbContext db, bool existing)
    {
        var owner = Guid.NewGuid();
        var account = Provider(owner);
        var file = File(account);
        var book = new CalendarEntity { UserId = owner, Name = "来源日历", Source = "outlook" };
        var connection = new OutlookConnectionEntity { UserId = owner, Status = "connected", TokenHealth = "healthy" };
        var binding = new OutlookCalendarBindingEntity
        {
            ConnectionId = connection.Id, PimCalendarId = book.Id, GraphCalendarId = "source",
            Name = "来源日历", CanEdit = true, IsSelected = true
        };
        db.AddRange(account, file, book, connection, binding);
        EventEntity? target = null;
        if (existing)
        {
            target = new EventEntity
            {
                CalendarId = book.Id, Uid = "remote@outlook", Title = "原始日程", Source = "outlook",
                DtStart = Start, DtEnd = Start.AddHours(1), OutlookConnectionId = connection.Id,
                OutlookCalendarBindingId = binding.Id, OutlookEventId = "remote", OutlookEventType = "singleInstance",
                OutlookChangeKey = "before", OutlookEtag = "before"
            };
            db.Add(target);
        }
        await db.SaveChangesAsync();
        return (owner, binding, target, file);
    }

    private static GraphCalendarClient Graph(ScriptedHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), new FakeOutlookAccessTokenProvider(), TimeProvider.System);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class AfterFirstFileRead(Func<Task<int>> change) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("file_items", StringComparison.Ordinal))
            {
                Fired = true;
                Assert.Equal(1, await change());
            }
            return result;
        }
    }

    private sealed class CommitAcknowledgementLoss(int count) : DbTransactionInterceptor
    {
        private int _remaining = count;

        public int LostCount { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_remaining == 0) return Task.CompletedTask;
            _remaining--;
            LostCount++;
            throw new PostgresException("simulated lost commit acknowledgement", "ERROR", "ERROR", "40001");
        }
    }

    private static void RegisterModules()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
    }

    private static DbContextOptionsBuilder<PimDbContext> WriterOptions(TempMigrationDatabase temp) =>
        new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(temp.ConnectionString, o => o.EnableRetryOnFailure(3));

    private static CalendarService Service(PimDbContext db, Guid userId) =>
        new(db, new CurrentUser(userId), new RecurrenceService(NullLogger<RecurrenceService>.Instance));

    private static FileProviderEntity Provider(Guid userId) => new()
    {
        UserId = userId, Provider = "onedrive", AccountId = Guid.NewGuid().ToString("N"), Status = "connected"
    };

    private static FileItemEntity File(FileProviderEntity provider) => new()
    {
        ProviderId = provider.Id, ExternalFileId = Guid.NewGuid().ToString("N"), Name = "会议资料.pdf", Path = "/会议资料.pdf"
    };

    private static EventAttachmentReferenceDto Reference(FileItemEntity item) => new("pimFile", item.Id.ToString(), item.Name);

    private sealed class CurrentUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId => id;
        public string? Role => "user";
    }
}
