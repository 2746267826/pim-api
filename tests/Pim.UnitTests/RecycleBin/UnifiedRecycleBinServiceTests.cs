using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Api.DTOs;
using Pim.Api.Services;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Operations;
using Pim.Infrastructure.Storage;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Abstractions;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.Services;
using Pim.UnitTests.Api;
using Pim.UnitTests.Files;
using Pim.UnitTests.Notes;
using Xunit;

namespace Pim.UnitTests.RecycleBin;

public sealed class RecycleBinPurgeServiceTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-25T02:00:00Z");

    private readonly Guid _user = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
    private readonly Guid _other = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-q03-tests", Guid.NewGuid().ToString("N"));
    private readonly DbContextOptions<PimDbContext> _dbOptions;
    private readonly PimDbContext _db;
    private readonly NoteMaterialUploadStore _materials;
    private readonly NoteDerivedStore _derived;
    private readonly NoteAsrTaskStore _asr;
    private readonly NativeNoteRecycleService _notes;
    private readonly CalendarRecycleBinService _calendar;
    private readonly AuditLogService _audit;
    private readonly FileWriteService _files;
    private readonly LocalFileStore _localStore;
    private readonly LocalFileProvider _localProvider;
    private readonly ManagedBinaryStore _binaries;
    private readonly FilesProviderHarness _providerHarness;
    private readonly RecycleBinPurgeService _service;
    private readonly ListLogger<RecycleBinPurgeService> _logger = new();

    public RecycleBinPurgeServiceTests()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(NoteTaskSuggestionExtractionEntity).Assembly);
        _dbOptions = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("q03-" + Guid.NewGuid())
            .Options;
        _db = new PimDbContext(_dbOptions);
        var noteOptions = Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = _root,
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024
        });
        var clock = new FixedClock(Now);
        _materials = new NoteMaterialUploadStore(noteOptions, clock);
        _derived = new NoteDerivedStore(noteOptions, clock);
        _asr = new NoteAsrTaskStore(noteOptions);
        var processing = new NoteProcessingStore(noteOptions, clock);
        _audit = new AuditLogService(_db);
        _notes = new NativeNoteRecycleService(_db, _materials, _derived, _asr, _audit,
            processing: processing,
            purgeContributors: [new NoteTaskSuggestionPurgeContributor(_db)]);
        var user = new FixedCurrentUser(_user);
        _calendar = new CalendarRecycleBinService(_db, user, new CalendarAuditWriter(_audit));

        _binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "managed")
        }));
        _localStore = new LocalFileStore(_binaries);
        var grants = new LocalFileGrants(
            new EphemeralDataProtectionProvider(), _localStore, new HttpContextAccessor(), clock);
        _localProvider = new LocalFileProvider(_localStore, grants);
        _providerHarness = new FilesProviderHarness(_db, clock: clock, extraProvider: _localProvider);
        _files = new FileWriteService(
            _db,
            _providerHarness.Sessions,
            _providerHarness.Providers,
            user,
            _audit,
            new SensitivePathPolicy(null),
            NullLogger<FileWriteService>.Instance,
            clock);
        _service = new RecycleBinPurgeService(
            _db, user, _calendar, _notes, _files, _localStore, _audit,
            _logger);
    }

    [Fact]
    public async Task BatchRestore_LogsSanitizedReasonForPerItemDomainFailure()
    {
        var receipt = await _service.RestoreAsync(Batch(
            (RecycleBinDomains.File, Guid.NewGuid())));

        Assert.Equal(RecycleBinItemStatuses.Failed, Assert.Single(receipt.Items).Status);
        var log = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.Contains("restore item failed for file with code 40401: 文件不存在", log.Message);
        Assert.Null(log.Exception);
    }

    [Fact]
    public async Task BatchActionsRequireOperationIdentityAndDeletedAtCasTokens()
    {
        var noteId = Guid.NewGuid();
        var missingOperationId = await Assert.ThrowsAsync<DomainException>(() =>
            _service.RestoreAsync(new RecycleBinBatchRequest(
                [new RecycleBinItemRef(RecycleBinDomains.Note, noteId, Now)],
                OperationId: Guid.Empty)));
        Assert.Equal(40001, missingOperationId.ErrorCode);

        var missingDeletedAt = await Assert.ThrowsAsync<DomainException>(() =>
            _service.RestoreAsync(new RecycleBinBatchRequest(
                [new RecycleBinItemRef(RecycleBinDomains.Note, noteId, default)],
                OperationId: Guid.NewGuid())));
        Assert.Equal(40001, missingDeletedAt.ErrorCode);

    }

    [Fact]
    public async Task ListAsync_GroupsSixDomains_AndKeepsSourcesAndUsersIsolated()
    {
        var note = await SeedNoteAsync(_user, "回收站里的笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var localFile = await SeedLocalFileAsync("内置报告.txt");
        await _files.DeleteToTrashAsync(localFile.Id);
        var oneDrive = SeedExternalFile(_user, "onedrive", "OneDrive 合同.docx", deleted: true);
        var google = SeedExternalFile(_user, "google", "Google 预算.xlsx", deleted: true);
        var calendar = SeedCalendar(_user, "工作", "calendar", deleted: true);
        var taskBook = SeedCalendar(_user, "任务本", "task", deleted: true);
        var evt = SeedEvent(calendar, "已删日程", deleted: true);
        var task = SeedTask(taskBook, "已删任务", deleted: true);
        SeedEvent(calendar, "活跃日程");
        SeedTask(taskBook, "活跃任务");
        var otherNote = await SeedNoteAsync(_other, "别人的笔记");
        await _notes.SoftDeleteAsync(_other, otherNote.NoteId);
        SeedExternalFile(_other, "onedrive", "别人的文件", deleted: true);
        await _db.SaveChangesAsync();

        var page = await _service.ListAsync(null, null, null, null, 1, 100);

        Assert.Equal(8, page.TotalCount);
        Assert.Equal(6, page.Groups.Count);
        Assert.Equal(1, page.Groups.Single(g => g.Domain == RecycleBinDomains.Note).TotalCount);
        Assert.Equal(0, page.Groups.Single(g => g.Domain == RecycleBinDomains.NoteTag).TotalCount);
        Assert.Equal(0, page.Groups.Single(g => g.Domain == RecycleBinDomains.NoteFolder).TotalCount);
        Assert.Equal(3, page.Groups.Single(g => g.Domain == RecycleBinDomains.File).TotalCount);
        Assert.Equal(2, page.Groups.Single(g => g.Domain == RecycleBinDomains.Task).TotalCount);
        Assert.Equal(2, page.Groups.Single(g => g.Domain == RecycleBinDomains.Calendar).TotalCount);
        Assert.DoesNotContain(page.Items, item => item.Title == "别人的笔记" || item.Title == "别人的文件");
        Assert.DoesNotContain(page.Items, item => item.Title is "活跃日程" or "活跃任务");
        Assert.Equal("builtin", page.Items.Single(item => item.Id == localFile.Id).Source);
        Assert.Equal("onedrive", page.Items.Single(item => item.Id == oneDrive.Id).Source);
        Assert.Equal("google", page.Items.Single(item => item.Id == google.Id).Source);
        Assert.True(page.Items.Single(item => item.Id == oneDrive.Id).SourcePending);
        Assert.True(page.Items.Single(item => item.Id == google.Id).SourcePending);
        Assert.False(page.Items.Single(item => item.Id == localFile.Id).SourcePending);
        Assert.Contains(page.Items, item => item.Id == evt.Id && item.Domain == RecycleBinDomains.Calendar);
        Assert.Contains(page.Items, item => item.Id == task.Id && item.Domain == RecycleBinDomains.Task);
        Assert.Contains(page.Items, item => item.Id == taskBook.Id && item.Domain == RecycleBinDomains.Task);
        Assert.Contains(page.Items, item => item.Id == calendar.Id && item.Domain == RecycleBinDomains.Calendar);
    }

    [Fact]
    public async Task BatchRestore_ReturnsPerItemPartialReceipt_AndDoesNotTouchAnotherUsersItem()
    {
        var note = await SeedNoteAsync(_user, "我的笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var external = SeedExternalFile(_user, "onedrive", "云端文件.txt", deleted: true);
        var otherEvent = SeedEvent(SeedCalendar(_other, "别人", "calendar", deleted: true), "别人的日程", deleted: true);
        await _db.SaveChangesAsync();
        var missing = Guid.NewGuid();

        var receipt = await _service.RestoreAsync(Batch(
            (RecycleBinDomains.Note, note.NoteId),
            (RecycleBinDomains.File, external.Id),
            (RecycleBinDomains.Calendar, otherEvent.Id),
            (RecycleBinDomains.File, missing)));

        Assert.Equal(1, receipt.Succeeded);
        Assert.Equal(1, receipt.SourcePending);
        Assert.Equal(2, receipt.Failed);
        Assert.Equal("success", receipt.Items.Single(i => i.Id == note.NoteId).Status);
        Assert.Equal("source_pending", receipt.Items.Single(i => i.Id == external.Id).Status);
        Assert.Equal("failed", receipt.Items.Single(i => i.Id == otherEvent.Id).Status);
        Assert.Equal("failed", receipt.Items.Single(i => i.Id == missing).Status);

        var current = await _materials.GetCurrentAsync(_user, note.NoteId);
        Assert.Equal(note.VersionId, current.Upload.VersionId);
        Assert.True((await _db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == otherEvent.Id)).DeletedAt is not null);
        Assert.True((await _db.Set<FileItemEntity>().SingleAsync(f => f.Id == external.Id)).IsDeleted);
    }

    [Fact]
    public async Task ListAsync_DomainFilterKeepsAllFourGroupCounters()
    {
        var note = await SeedNoteAsync(_user, "计数笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var file = SeedExternalFile(_user, "onedrive", "计数文件.txt", deleted: true);
        var book = SeedCalendar(_user, "计数日历", "calendar", deleted: true);
        SeedEvent(book, "计数日程", deleted: true);
        var taskBook = SeedCalendar(_user, "计数任务本", "task", deleted: true);
        SeedTask(taskBook, "计数任务", deleted: true);
        await _db.SaveChangesAsync();

        var page = await _service.ListAsync(RecycleBinDomains.File, null, null, null, 1, 50);

        Assert.Equal(1, page.TotalCount);
        Assert.All(page.Items, item => Assert.Equal(RecycleBinDomains.File, item.Domain));
        Assert.Equal(1, page.Groups.Single(group => group.Domain == RecycleBinDomains.Note).TotalCount);
        Assert.Equal(1, page.Groups.Single(group => group.Domain == RecycleBinDomains.File).TotalCount);
        Assert.Equal(2, page.Groups.Single(group => group.Domain == RecycleBinDomains.Task).TotalCount);
        Assert.Equal(2, page.Groups.Single(group => group.Domain == RecycleBinDomains.Calendar).TotalCount);
    }

    [Fact]
    public async Task Purge_ActiveExternalFileFailsClosed()
    {
        var active = SeedExternalFile(_user, "onedrive", "仍在使用的云端文件.txt", deleted: false);
        await _db.SaveChangesAsync();

        var receipt = await _service.PurgeAsync(Batch((RecycleBinDomains.File, active.Id)));

        var result = Assert.Single(receipt.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, result.Status);
        Assert.False((await _db.Set<FileItemEntity>().SingleAsync(row => row.Id == active.Id)).IsDeleted);
    }

    [Fact]
    public async Task EmptyBatchIsRejectedInsteadOfReturningAConfusingReceipt()
    {
        await Assert.ThrowsAsync<DomainException>(() =>
            _service.RestoreAsync(new RecycleBinBatchRequest([], Guid.NewGuid())));
    }

    [Fact]
    public async Task BatchRestore_RetryIsIdempotentAndDeduplicatesSuccesses()
    {
        var note = await SeedNoteAsync(_user, "幂等笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var missing = Guid.NewGuid();
        var request = Batch(
            (RecycleBinDomains.Note, note.NoteId),
            (RecycleBinDomains.Note, note.NoteId),
            (RecycleBinDomains.File, missing));

        var first = await _service.RestoreAsync(request);
        var second = await _service.RestoreAsync(request);

        Assert.Equal(2, first.Items.Count);
        Assert.Equal(2, second.Items.Count);
        Assert.Equal("success", first.Items.Single(i => i.Id == note.NoteId).Status);
        Assert.Equal("success", second.Items.Single(i => i.Id == note.NoteId).Status);
        Assert.Equal(first.ReceiptId, second.ReceiptId);
        Assert.Equal(first.Items, second.Items);
        var freshAttempt = await _service.RestoreAsync(request with { OperationId = Guid.NewGuid() });
        var alreadyRestored = freshAttempt.Items.Single(i => i.Id == note.NoteId);
        Assert.Equal(RecycleBinItemStatuses.Success, alreadyRestored.Status);
        Assert.Contains("无需重复", alreadyRestored.Message);
        Assert.Equal("failed", second.Items.Single(i => i.Id == missing).Status);
        var summaries = await _materials.ListMcpNotesAsync(_user, "active", 0, 50);
        Assert.Single(summaries.Items.Where(i => i.NoteId == note.NoteId));
    }

    [Fact]
    public async Task BatchRestore_SameOperationIdReplaysTheStoredReceipt()
    {
        var note = await SeedNoteAsync(_user, "持久幂等回执笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var operationId = Guid.NewGuid();
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);
        var request = new RecycleBinBatchRequest(
            [new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted!.DeletedAt)],
            operationId);

        var first = await _service.RestoreAsync(request);
        var second = await _service.RestoreAsync(request);

        Assert.Equal(first.ReceiptId, second.ReceiptId);
        Assert.Equal(operationId, first.OperationId);
        Assert.Equal(operationId, second.OperationId);
        Assert.Equal(first.Items, second.Items);
        Assert.Single(await _db.RecycleBinOperations.ToListAsync());
        Assert.Equal(1, await _db.AuditLogs.CountAsync(row =>
            row.Action == "recycle_bin.note.restore"
            && row.ResourceId == note.NoteId.ToString("D")));
    }

    [Fact]
    public async Task BatchRestore_SameOperationIdWithDifferentPayloadIsAConflict()
    {
        var note = await SeedNoteAsync(_user, "冲突载荷笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var operationId = Guid.NewGuid();
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);

        var first = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted!.DeletedAt)
        ], operationId));
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(first.Items).Status);

        var conflict = await Assert.ThrowsAsync<DomainException>(() =>
            _service.RestoreAsync(new RecycleBinBatchRequest(
            [
                new RecycleBinItemRef(
                    RecycleBinDomains.Note,
                    note.NoteId,
                    DateTimeOffset.UtcNow.AddMinutes(-1))
            ], operationId)));

        Assert.Equal(40902, conflict.ErrorCode);
        Assert.Single(await _db.RecycleBinOperations.ToListAsync());
    }

    [Fact]
    public async Task Operation_StaleProcessingTokenCannotRenewCompleteOrReleaseNewClaim()
    {
        var operationKey = Guid.NewGuid();
        var first = await _service.ClaimOperationAsync(
            operationKey, "restore", "payload", default);
        var staleToken = first.Operation.ProcessingToken;
        Assert.Null(first.Replay);

        first.Operation.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var second = await _service.ClaimOperationAsync(
            operationKey, "restore", "payload", default);
        var newToken = second.Operation.ProcessingToken;
        Assert.NotEqual(staleToken, newToken);

        await _service.ReleaseOperationAsync(first.Operation.Id, staleToken, default);
        var afterRelease = await _db.RecycleBinOperations.AsNoTracking()
            .SingleAsync(row => row.Id == first.Operation.Id);
        Assert.Equal(RecycleBinOperationStatuses.Running, afterRelease.Status);
        Assert.Equal(newToken, afterRelease.ProcessingToken);
        Assert.True(afterRelease.LeaseExpiresAt > DateTimeOffset.UtcNow);

        var staleRenew = await Assert.ThrowsAsync<DomainException>(() =>
            _service.RenewOperationLeaseAsync(first.Operation.Id, staleToken, default));
        Assert.Equal(40904, staleRenew.ErrorCode);

        var receipt = new RecycleBinBatchReceiptDto(
            Guid.NewGuid(), operationKey, "restore", 0, 0, 0, []);
        var staleComplete = await Assert.ThrowsAsync<DomainException>(() =>
            _service.CompleteOperationAsync(
                first.Operation.Id, staleToken, receipt, default));
        Assert.Equal(40904, staleComplete.ErrorCode);

        var afterStale = await _db.RecycleBinOperations.AsNoTracking()
            .SingleAsync(row => row.Id == first.Operation.Id);
        Assert.Equal(RecycleBinOperationStatuses.Running, afterStale.Status);
        Assert.Equal(newToken, afterStale.ProcessingToken);
        Assert.Null(afterStale.ReceiptJson);

        await _service.RenewOperationLeaseAsync(first.Operation.Id, newToken, default);
        var completed = await _service.CompleteOperationAsync(
            first.Operation.Id, newToken, receipt, default);
        Assert.Equal(receipt.ReceiptId, completed.ReceiptId);
        var final = await _db.RecycleBinOperations.AsNoTracking()
            .SingleAsync(row => row.Id == first.Operation.Id);
        Assert.Equal(RecycleBinOperationStatuses.Completed, final.Status);
        Assert.NotNull(final.ReceiptJson);
    }

    [Fact]
    public async Task BatchRestore_StaleExpectedDeletedAtFailsClosed()
    {
        var note = await SeedNoteAsync(_user, "需要刷新的笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var localFile = await SeedLocalFileAsync("需要刷新的文件.txt");
        await _files.DeleteToTrashAsync(localFile.Id);
        var deletedNote = await _materials.GetDeletedAsync(_user, note.NoteId);
        var fileRow = await _db.Set<FileItemEntity>().SingleAsync(row => row.Id == localFile.Id);

        var receipt = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deletedNote!.DeletedAt.AddSeconds(-1)),
            new RecycleBinItemRef(RecycleBinDomains.File, localFile.Id, fileRow.DeletedAt!.Value.AddSeconds(-1))
        ], Guid.NewGuid()));

        Assert.Equal(2, receipt.Failed);
        Assert.All(receipt.Items, item => Assert.Equal(40901, item.ErrorCode));
        Assert.NotNull(await _materials.GetDeletedAsync(_user, note.NoteId));
        Assert.True((await _db.Set<FileItemEntity>().SingleAsync(row => row.Id == localFile.Id)).IsDeleted);
    }

    [Fact]
    public async Task BatchRestore_LegacyFileWithoutDeletedAt_UsesModifiedAtCasToken()
    {
        var localFile = await SeedLocalFileAsync("历史软删文件.txt");
        await _files.DeleteToTrashAsync(localFile.Id);
        var row = await _db.Set<FileItemEntity>().SingleAsync(candidate => candidate.Id == localFile.Id);
        row.DeletedAt = null;
        await _db.SaveChangesAsync();

        var listed = (await _service.ListAsync(null, null, null, null, 1, 50))
            .Items.Single(item => item.Id == localFile.Id);
        Assert.Equal(row.ModifiedAt, listed.DeletedAt);

        var receipt = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.File, localFile.Id, listed.DeletedAt)
        ], Guid.NewGuid()));

        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(receipt.Items).Status);
        Assert.False((await _db.Set<FileItemEntity>().SingleAsync(candidate => candidate.Id == localFile.Id)).IsDeleted);
        Assert.NotNull(await _localStore.GetAsync(_user, localFile.ProviderId, localFile.ExternalFileId));
    }

    [Fact]
    public async Task BatchRestore_CalendarStaleExpectedDeletedAtFailsClosed()
    {
        var book = SeedCalendar(_user, "需要刷新的日历", "calendar", deleted: false);
        var evt = SeedEvent(book, "需要刷新的日程", deleted: true);
        await _db.SaveChangesAsync();

        var receipt = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(
                RecycleBinDomains.Calendar,
                evt.Id,
                evt.DeletedAt!.Value.AddSeconds(-1))
        ], Guid.NewGuid()));

        var result = Assert.Single(receipt.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, result.Status);
        Assert.Equal(40901, result.ErrorCode);
        Assert.NotNull((await _db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(row => row.Id == evt.Id)).DeletedAt);
    }

    [Fact]
    public async Task BatchRestore_CopyRequestNeverSilentlyRestoresNoteOrFile()
    {
        var note = await SeedNoteAsync(_user, "不能静默恢复原位的笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var localFile = await SeedLocalFileAsync("不能静默恢复原位的文件.txt");
        await _files.DeleteToTrashAsync(localFile.Id);

        var receipt = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, Now),
            new RecycleBinItemRef(RecycleBinDomains.File, localFile.Id, Now)
        ], Guid.NewGuid(), RestoreAsCopy: true));

        Assert.Equal(2, receipt.Failed);
        Assert.All(receipt.Items, item => Assert.Equal(40001, item.ErrorCode));
        Assert.NotNull(await _materials.GetDeletedAsync(_user, note.NoteId));
        Assert.True((await _db.Set<FileItemEntity>().SingleAsync(row => row.Id == localFile.Id)).IsDeleted);
    }

    [Fact]
    public async Task BatchPurge_SameOperationIdReplaysWholeReceiptAfterApplied()
    {
        var note = await SeedNoteAsync(_user, "幂等永久删除笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var localFile = await SeedLocalFileAsync("幂等永久删除文件.txt");
        await _files.DeleteToTrashAsync(localFile.Id);
        var book = SeedCalendar(_user, "幂等永久删除日历", "calendar", deleted: false);
        var evt = SeedEvent(book, "幂等永久删除日程", deleted: true);
        await _db.SaveChangesAsync();

        var deletedNote = await _materials.GetDeletedAsync(_user, note.NoteId);
        var fileRow = await _db.Set<FileItemEntity>().SingleAsync(row => row.Id == localFile.Id);
        var request = new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deletedNote!.DeletedAt),
            new RecycleBinItemRef(RecycleBinDomains.File, localFile.Id, fileRow.DeletedAt!.Value),
            new RecycleBinItemRef(RecycleBinDomains.Calendar, evt.Id, evt.DeletedAt!.Value)
        ], Guid.NewGuid());

        var first = await _service.PurgeAsync(request);
        var second = await _service.PurgeAsync(request);

        Assert.Equal(3, first.Succeeded);
        Assert.Equal(3, second.Succeeded);
        Assert.Equal(first.ReceiptId, second.ReceiptId);
        Assert.Equal(first.Items, second.Items);
    }

    [Fact]
    public async Task BatchPurge_WithoutProofDoesNotClaimMissingFileOrCalendarWasPurged()
    {
        var note = await SeedNoteAsync(_user, "有完成意图证明的笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var localFile = await SeedLocalFileAsync("没有持久回执的文件.txt");
        await _files.DeleteToTrashAsync(localFile.Id);
        var book = SeedCalendar(_user, "没有持久回执的日历", "calendar", deleted: false);
        var evt = SeedEvent(book, "没有持久回执的日程", deleted: true);
        await _db.SaveChangesAsync();

        // The note purge commits its own durable intent. The file/calendar rows disappear
        // without any purge receipt, so absence alone must not be reported as "purged".
        var noteOnly = await _service.PurgeAsync(Batch((RecycleBinDomains.Note, note.NoteId)));
        Assert.Equal(1, noteOnly.Succeeded);
        var gone = await Assert.ThrowsAsync<DomainException>(() =>
            _materials.GetCurrentAsync(_user, note.NoteId));
        Assert.Equal(40401, gone.ErrorCode);
        var stale = await _service.PurgeAsync(new RecycleBinBatchRequest(
            [new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, Now.AddSeconds(-1))],
            Guid.NewGuid()));
        Assert.Equal(40401, Assert.Single(stale.Items).ErrorCode);
        _db.Set<FileItemEntity>().Remove(
            await _db.Set<FileItemEntity>().SingleAsync(row => row.Id == localFile.Id));
        _db.Set<EventEntity>().Remove(
            await _db.Set<EventEntity>().IgnoreQueryFilters()
                .SingleAsync(row => row.Id == evt.Id));
        await _db.SaveChangesAsync();

        var second = await _service.PurgeAsync(Batch(
            (RecycleBinDomains.Note, note.NoteId),
            (RecycleBinDomains.File, localFile.Id),
            (RecycleBinDomains.Calendar, evt.Id)));

        var noteRetry = second.Items.Single(item => item.Id == note.NoteId);
        Assert.Equal(RecycleBinItemStatuses.Success, noteRetry.Status);
        Assert.Contains("无需重复", noteRetry.Message);
        var fileRetry = second.Items.Single(item => item.Id == localFile.Id);
        var calendarRetry = second.Items.Single(item => item.Id == evt.Id);
        Assert.Equal(RecycleBinItemStatuses.Failed, fileRetry.Status);
        Assert.Equal(40401, fileRetry.ErrorCode);
        Assert.Equal(RecycleBinItemStatuses.Failed, calendarRetry.Status);
        Assert.Equal(40401, calendarRetry.ErrorCode);
    }

    [Fact]
    public async Task BatchPurge_CrashBeforeReceiptWrite_ReplayReconcilesCommittedItemsWithoutFailure()
    {
        var note = await SeedNoteAsync(_user, "崩溃窗口笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var localFile = await SeedLocalFileAsync("崩溃窗口文件.txt");
        await _files.DeleteToTrashAsync(localFile.Id);
        var book = SeedCalendar(_user, "崩溃窗口日历", "calendar", deleted: false);
        var evt = SeedEvent(book, "崩溃窗口日程", deleted: true);
        await _db.SaveChangesAsync();
        var fileDeletedAt = (await _db.Set<FileItemEntity>()
            .SingleAsync(row => row.Id == localFile.Id)).DeletedAt;
        var eventDeletedAt = evt.DeletedAt;

        var operationId = Guid.NewGuid();
        var request = new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, Now),
            new RecycleBinItemRef(RecycleBinDomains.File, localFile.Id, Now),
            new RecycleBinItemRef(RecycleBinDomains.Calendar, evt.Id, Now)
        ], operationId);

        // Commit every item's destructive work, then rewind the operation row to exactly the
        // state a crash before CompleteOperationAsync would leave: still Running, no receipt,
        // expired lease. All business rows and per-item receipts stay committed.
        var first = await _service.PurgeAsync(request);
        Assert.Equal(3, first.Succeeded);
        var operationRow = await _db.RecycleBinOperations
            .SingleAsync(row => row.OperationId == operationId);
        operationRow.Status = RecycleBinOperationStatuses.Running;
        operationRow.ReceiptJson = null;
        operationRow.CompletedAt = null;
        operationRow.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var interrupted = await _db.RecycleBinOperations.AsNoTracking()
            .SingleAsync(row => row.OperationId == operationId);
        Assert.Equal(RecycleBinOperationStatuses.Running, interrupted.Status);
        Assert.Null(interrupted.ReceiptJson);
        Assert.True(interrupted.LeaseExpiresAt <= DateTimeOffset.UtcNow);
        Assert.Null(await _db.Set<FileItemEntity>().SingleOrDefaultAsync(row => row.Id == localFile.Id));
        Assert.Null(await _db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(row => row.Id == evt.Id));

        var replay = await _service.PurgeAsync(request);

        Assert.Equal(3, replay.Succeeded);
        Assert.Equal(0, replay.Failed);
        Assert.All(replay.Items, item => Assert.Equal(RecycleBinItemStatuses.Success, item.Status));
        Assert.Equal(interrupted.Id, replay.ReceiptId);
        Assert.Equal(operationId, replay.OperationId);

        var fileReceipt = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Domain == RecycleBinPurgeDomains.File
                && row.ItemId == localFile.Id);
        Assert.Equal(RecycleBinPurgePhases.Completed, fileReceipt.Phase);
        Assert.Equal(
            RecycleBinPurgeGenerations.FromDeletedAt(fileDeletedAt!.Value),
            fileReceipt.Generation);
        var calendarReceipt = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Domain == RecycleBinPurgeDomains.Calendar
                && row.ItemId == evt.Id);
        Assert.Equal(RecycleBinPurgePhases.Completed, calendarReceipt.Phase);
        Assert.Equal(
            RecycleBinPurgeGenerations.FromDeletedAt(eventDeletedAt!.Value),
            calendarReceipt.Generation);

        // Reconciliation must replay the durable outcome, not delete/audit a second time.
        Assert.Equal(1, await _db.AuditLogs.CountAsync(row =>
            row.Action == "files.recycle_bin.purge"
                && row.ResourceId == localFile.Id.ToString("D")));
        Assert.Equal(1, await _db.AuditLogs.CountAsync(row =>
            row.Action == "calendar.recycle_bin.purge"
                && row.ResourceId == evt.Id.ToString("D")));
        var completed = await _db.RecycleBinOperations.AsNoTracking()
            .SingleAsync(row => row.OperationId == operationId);
        Assert.Equal(RecycleBinOperationStatuses.Completed, completed.Status);
        Assert.NotNull(completed.ReceiptJson);
    }

    [Fact]
    public async Task BatchPurge_WithExpectedTokenRequiresProvenState()
    {
        var activeNote = await SeedNoteAsync(_user, "仍在笔记库的笔记");
        var foreignNote = await SeedNoteAsync(_other, "别人的已删笔记");
        await _notes.SoftDeleteAsync(_other, foreignNote.NoteId);
        var foreignDeleted = await _materials.GetDeletedAsync(_other, foreignNote.NoteId);
        var missingNote = Guid.NewGuid();
        var missingFile = Guid.NewGuid();
        var missingCalendar = Guid.NewGuid();
        var expected = Now.AddMinutes(-1);

        var receipt = await _service.PurgeAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, activeNote.NoteId, expected),
            new RecycleBinItemRef(RecycleBinDomains.Note, missingNote, expected),
            new RecycleBinItemRef(RecycleBinDomains.Note, foreignNote.NoteId, foreignDeleted!.DeletedAt),
            new RecycleBinItemRef(RecycleBinDomains.File, missingFile, expected),
            new RecycleBinItemRef(RecycleBinDomains.Calendar, missingCalendar, expected)
        ], Guid.NewGuid()));

        Assert.Equal(5, receipt.Failed);
        Assert.All(receipt.Items, item => Assert.Equal(RecycleBinItemStatuses.Failed, item.Status));
        Assert.Equal(40901, receipt.Items.Single(item => item.Id == activeNote.NoteId).ErrorCode);
        Assert.Equal(40401, receipt.Items.Single(item => item.Id == missingNote).ErrorCode);
        Assert.Equal(40401, receipt.Items.Single(item => item.Id == foreignNote.NoteId).ErrorCode);
        Assert.Equal(40401, receipt.Items.Single(item => item.Id == missingFile).ErrorCode);
        Assert.Equal(40401, receipt.Items.Single(item => item.Id == missingCalendar).ErrorCode);
        Assert.Equal(activeNote.VersionId,
            (await _materials.GetCurrentAsync(_user, activeNote.NoteId)).Upload.VersionId);
        Assert.NotNull(await _materials.GetDeletedAsync(_other, foreignNote.NoteId));
    }

    [Fact]
    public async Task ExternalFiles_StaySourcePending_ForBothRestoreAndPurge()
    {
        var oneDrive = SeedExternalFile(_user, "onedrive", "云盘恢复.txt", deleted: true);
        var google = SeedExternalFile(_user, "google", "云盘清理.txt", deleted: true);
        await _db.SaveChangesAsync();

        var restored = await _service.RestoreAsync(Batch(
            (RecycleBinDomains.File, oneDrive.Id),
            (RecycleBinDomains.File, google.Id)));
        var purged = await _service.PurgeAsync(Batch(
            (RecycleBinDomains.File, oneDrive.Id),
            (RecycleBinDomains.File, google.Id)));

        Assert.All(restored.Items, item => Assert.Equal("source_pending", item.Status));
        Assert.All(purged.Items, item => Assert.Equal("source_pending", item.Status));
        Assert.Contains("OneDrive", restored.Items.Single(i => i.Id == oneDrive.Id).Message);
        Assert.Contains("Google Drive", purged.Items.Single(i => i.Id == google.Id).Message);
        Assert.True((await _db.Set<FileItemEntity>().SingleAsync(f => f.Id == oneDrive.Id)).IsDeleted);
        Assert.True((await _db.Set<FileItemEntity>().SingleAsync(f => f.Id == google.Id)).IsDeleted);
    }

    [Fact]
    public async Task LocalFilePurge_RemovesMetadataAndBlob_WhileExternalPurgeLeavesSourcePending()
    {
        var local = await SeedLocalFileAsync("永久清理.bin");
        var providerId = local.ProviderId;
        var externalId = local.ExternalFileId;
        var blobPath = _localStore.Binaries.ObjectPath(
            _user, ManagedBinaryStore.Files, providerId,
            (await _localStore.GetAsync(_user, providerId, externalId)).BlobKey!);
        await _files.DeleteToTrashAsync(local.Id);
        var external = SeedExternalFile(_user, "onedrive", "保留云端.txt", deleted: true);
        await _db.SaveChangesAsync();

        var receipt = await _service.PurgeAsync(Batch(
            (RecycleBinDomains.File, local.Id),
            (RecycleBinDomains.File, external.Id)));

        Assert.Equal("success", receipt.Items.Single(i => i.Id == local.Id).Status);
        Assert.Equal("source_pending", receipt.Items.Single(i => i.Id == external.Id).Status);
        Assert.Null(await _db.Set<FileItemEntity>().SingleOrDefaultAsync(f => f.Id == local.Id));
        Assert.NotNull(await _db.Set<FileItemEntity>().SingleOrDefaultAsync(f => f.Id == external.Id));
        Assert.False(File.Exists(blobPath));
        await Assert.ThrowsAsync<ProviderItemNotFoundException>(() =>
            _localStore.GetAsync(_user, providerId, externalId));
    }

    [Fact]
    public async Task LocalFilePurge_StaleExpectedDeletedAtKeepsCatalogAndBlob()
    {
        var local = await SeedLocalFileAsync("需要刷新的清理.bin");
        var providerId = local.ProviderId;
        var externalId = local.ExternalFileId;
        var item = await _localStore.GetAsync(_user, providerId, externalId);
        var blobPath = _localStore.Binaries.ObjectPath(
            _user, ManagedBinaryStore.Files, providerId, item.BlobKey!);
        await _files.DeleteToTrashAsync(local.Id);
        var row = await _db.Set<FileItemEntity>().SingleAsync(candidate => candidate.Id == local.Id);

        var receipt = await _service.PurgeAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(
                RecycleBinDomains.File,
                local.Id,
                row.DeletedAt!.Value.AddSeconds(-1))
        ], Guid.NewGuid()));

        Assert.Equal("failed", Assert.Single(receipt.Items).Status);
        Assert.NotNull(await _db.Set<FileItemEntity>().SingleOrDefaultAsync(candidate => candidate.Id == local.Id));
        Assert.True(File.Exists(blobPath));
        var catalogEntry = await _localStore.TransactionAsync(
            _user,
            providerId,
            entries => Task.FromResult(entries[externalId]),
            write: false,
            CancellationToken.None);
        Assert.True(catalogEntry.Trashed);
    }

    [Fact]
    public async Task NoteSoftDelete_PreservesMaterialsAsrAndDerivedArtifacts_UntilPermanentPurge()
    {
        var note = await SeedNoteAsync(_user, "保留原稿的笔记");
        var asrTaskId = SeedAsrTask(note);
        var derivedTaskId = SeedDerivedTask(note);
        var asrLog = SeedAiLogWithContent("native-note-asr-task", asrTaskId);
        var derivedLog = SeedAiLogWithContent("native-note-derived-task", derivedTaskId);
        _db.AddRange(
            new AiCallImageEntity { LogId = asrLog.Id, Name = "frame.png", ContentType = "image/png", SizeBytes = 4, Sha256 = "a" },
            new AiCallAudioEntity { LogId = derivedLog.Id, Name = "clip.wav", Format = "wav", SizeBytes = 4, Sha256 = "b" });
        await _db.SaveChangesAsync();

        await _notes.SoftDeleteAsync(_user, note.NoteId);

        Assert.Equal(note.NoteId,
            (await _materials.GetForReadOnlyAsync(_user, note.VersionId)).Upload.NoteId);
        Assert.NotNull(await _materials.GetForMcpAsync(_user, note.VersionId));
        Assert.True(File.Exists(Path.Combine(_root, "asr-tasks", _user.ToString("D"), asrTaskId + ".json")));
        Assert.True(File.Exists(Path.Combine(_root, "derived", _user.ToString("D"), "tasks", derivedTaskId + ".json")));
        Assert.NotNull(await _materials.GetDeletedAsync(_user, note.NoteId));
        Assert.DoesNotContain((await _materials.ListMcpNotesAsync(_user, "active", 0, 50)).Items,
            item => item.NoteId == note.NoteId);
        await Assert.ThrowsAsync<DomainException>(() => _materials.GetCurrentAsync(_user, note.NoteId));

        var receipt = await _service.PurgeAsync(Batch((RecycleBinDomains.Note, note.NoteId)));

        Assert.Equal("success", Assert.Single(receipt.Items).Status);
        var missing = await Assert.ThrowsAsync<DomainException>(() =>
            _materials.GetForReadOnlyAsync(_user, note.VersionId));
        Assert.Equal(40401, missing.ErrorCode);
        Assert.False(File.Exists(Path.Combine(_root, "asr-tasks", _user.ToString("D"),
            asrTaskId.ToString("D") + ".json")));
        Assert.False(File.Exists(Path.Combine(_root, "derived", _user.ToString("D"), "tasks",
            derivedTaskId.ToString("D") + ".json")));
        AssertPurgedLog(await _db.AiRequestLogs.SingleAsync(x => x.Id == asrLog.Id));
        AssertPurgedLog(await _db.AiRequestLogs.SingleAsync(x => x.Id == derivedLog.Id));
        Assert.Empty(await _db.AiCallImages.ToListAsync());
        Assert.Empty(await _db.AiCallAudio.ToListAsync());
        var log = Assert.Single(await _db.AuditLogs
            .Where(x => x.Action == "recycle_bin.note.purge" && x.ResourceId == note.NoteId.ToString())
            .ToListAsync());
        Assert.Equal("System", log.ActorType);
        Assert.DoesNotContain("保留原稿的笔记", log.MetadataJson);
    }

    [Fact]
    public async Task NotePurge_RetriesStoredImageAndAudioWithAllOwningLogsBeforeRemovingTheirHandles()
    {
        var note = await SeedNoteAsync(_user, "含图音频的笔记");
        var asrLog = SeedAiLogWithContent("native-note-asr-task", SeedAsrTask(note));
        var derivedLog = SeedAiLogWithContent("native-note-derived-task", SeedDerivedTask(note));
        await _db.SaveChangesAsync();
        var account = LocalFileProvider.IdFor(_user);
        var gate = _providerHarness.Get<FileProviderSyncGate>();
        var attachments = new FileAttachmentStore(_db, _providerHarness.Sessions, syncGate: gate);
        var notes = new NativeNoteRecycleService(_db, _materials, _derived, _asr, _audit, attachments);
        var image = await attachments.StoreAsync(_user, $"ai-calls/{derivedLog.Id:D}/frame.png",
            new MemoryStream([1, 2]), "image/png", 2);
        var audio = await attachments.StoreAsync(_user, $"ai-calls/{asrLog.Id:D}/clip.wav",
            new MemoryStream([3, 4]), "audio/wav", 2);
        var imageHash = (await _localStore.GetAsync(_user, account, image.ObjectKey)).BlobKey!;
        var audioHash = (await _localStore.GetAsync(_user, account, audio.ObjectKey)).BlobKey!;
        var imagePath = _binaries.ObjectPath(_user, ManagedBinaryStore.Files, account, imageHash);
        var audioPath = _binaries.ObjectPath(_user, ManagedBinaryStore.Files, account, audioHash);
        foreach (var logId in new[] { asrLog.Id, derivedLog.Id })
            _db.AiCallImages.Add(new AiCallImageEntity
            {
                LogId = logId, ObjectKey = image.ObjectKey, ProviderId = image.ProviderId,
                ProviderKey = image.ProviderKey, Sha256 = imageHash
            });
        _db.AiCallAudio.Add(new AiCallAudioEntity
        {
            LogId = asrLog.Id, ObjectKey = audio.ObjectKey, ProviderId = audio.ProviderId,
            ProviderKey = audio.ProviderKey, Sha256 = audioHash
        });
        await _db.SaveChangesAsync();
        var deleted = await notes.SoftDeleteAsync(_user, note.NoteId);

        Assert.True(gate.TryEnter(account));
        try
        {
            var busy = await Assert.ThrowsAsync<DomainException>(() =>
                notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt));
            Assert.Equal(5335, busy.ErrorCode);
        }
        finally { gate.Exit(account); }

        Assert.True(File.Exists(imagePath));
        Assert.True(File.Exists(audioPath));
        Assert.Equal(2, await _db.AiCallImages.CountAsync(row => row.ObjectKey == image.ObjectKey));
        Assert.Equal(audio.ObjectKey, (await _db.AiCallAudio.SingleAsync()).ObjectKey);
        Assert.Equal(2, await _db.AiRequestLogs.CountAsync());
        Assert.False(await _db.AuditLogs.AnyAsync(row => row.Action == "recycle_bin.note.purge"));
        var pending = await _db.RecycleBinPurgeIntents.AsNoTracking().SingleAsync();
        Assert.Equal(RecycleBinPurgePhases.Pending, pending.Phase);
        Assert.Null(pending.LeaseToken);
        Assert.False(await _materials.IsPurgeStartedAsync(_user, note.NoteId));

        var result = await notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt);
        Assert.Equal(2, result.AiImages);
        Assert.Equal(1, result.AiAudio);
        Assert.False(File.Exists(imagePath));
        Assert.False(File.Exists(audioPath));
        Assert.False(await _localStore.TransactionAsync(_user, account, entries =>
            Task.FromResult(entries.ContainsKey(image.ObjectKey) || entries.ContainsKey(audio.ObjectKey)), false, default));
        Assert.Empty(await _db.AiCallImages.ToListAsync());
        Assert.Empty(await _db.AiCallAudio.ToListAsync());
        var purgedLogs = await _db.AiRequestLogs.AsNoTracking().ToListAsync();
        Assert.Equal(2, purgedLogs.Count);
        Assert.All(purgedLogs, AssertPurgedLog);
        var complete = await _db.RecycleBinPurgeIntents.AsNoTracking().SingleAsync();
        Assert.Equal(pending.Id, complete.Id);
        Assert.Equal(RecycleBinPurgePhases.Completed, complete.Phase);
        Assert.Equal(1, await _db.AuditLogs.CountAsync(row => row.Action == "recycle_bin.note.purge"));
    }

    [Fact]
    public async Task NotePurge_RequiresPermanentStorageForRecordedHandles()
    {
        var note = await SeedNoteAsync(_user, "未能核实附件来源的笔记");
        var log = SeedAiLog("native-note-asr-task", SeedAsrTask(note));
        var row = new AiCallAudioEntity
        {
            LogId = log.Id, ObjectKey = "clip", ProviderKey = "google", ProviderId = Guid.NewGuid()
        };
        _db.AiCallAudio.Add(row);
        await _db.SaveChangesAsync();
        var deleted = await _notes.SoftDeleteAsync(_user, note.NoteId);

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt));

        Assert.Equal(50301, error.ErrorCode);
        Assert.Equal(row.Id, (await _db.AiCallAudio.SingleAsync()).Id);
        Assert.Equal(log.Id, (await _db.AiRequestLogs.SingleAsync()).Id);
        Assert.NotNull(await _materials.GetDeletedAsync(_user, note.NoteId));
        Assert.False(await _materials.IsPurgeStartedAsync(_user, note.NoteId));
        Assert.True((await _notes.RestoreAsync(_user, note.NoteId, deleted.DeletedAt)).Changed);
    }

    [Theory]
    [InlineData("onedrive")]
    [InlineData("google")]
    public async Task NotePurge_VerifiesAllSourcesBeforeDeletingSuggestionsOrLocalBytes(string source)
    {
        var note = await SeedNoteAsync(_user, "含多来源附件的笔记");
        var log = SeedAiLog("native-note-asr-task", SeedAsrTask(note));
        var attachments = new FileAttachmentStore(_db, _providerHarness.Sessions);
        var image = await attachments.StoreAsync(_user, $"ai-calls/{log.Id:D}/image.png",
            new MemoryStream([1, 2]), "image/png", 2);
        var account = LocalFileProvider.IdFor(_user);
        var hash = (await _localStore.GetAsync(_user, account, image.ObjectKey)).BlobKey!;
        var cloud = new FileProviderEntity { UserId = _user, Provider = source, Status = "connected" };
        var extraction = new NoteTaskSuggestionExtractionEntity
        {
            UserId = _user, RequestId = Guid.NewGuid(), NoteId = note.NoteId,
            ArtifactId = Guid.NewGuid(), ArtifactVersionId = Guid.NewGuid(),
            Status = NoteTaskSuggestionExtractionStatuses.Succeeded, SourceContentMarkdown = "待保留的正文"
        };
        var suggestion = new NoteTaskSuggestionEntity
        {
            UserId = _user, ExtractionId = extraction.Id, NoteId = note.NoteId,
            ArtifactId = extraction.ArtifactId, ArtifactVersionId = extraction.ArtifactVersionId,
            Title = "待保留的建议"
        };
        var audio = new AiCallAudioEntity
        {
            LogId = log.Id, ObjectKey = "cloud-clip", ProviderKey = source, ProviderId = cloud.Id
        };
        _db.AddRange(cloud, extraction, suggestion, audio, new AiCallImageEntity
        {
            LogId = log.Id, ObjectKey = image.ObjectKey, ProviderKey = image.ProviderKey,
            ProviderId = account, Sha256 = hash
        });
        await _db.SaveChangesAsync();
        var notes = new NativeNoteRecycleService(_db, _materials, _derived, _asr, _audit, attachments,
            purgeContributors: [new NoteTaskSuggestionPurgeContributor(_db)]);
        var deleted = await notes.SoftDeleteAsync(_user, note.NoteId);

        var failure = await Assert.ThrowsAsync<DomainException>(() =>
            notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt));

        Assert.Contains("永久清理回执", failure.Message);
        Assert.False(await _materials.IsPurgeStartedAsync(_user, note.NoteId));
        Assert.True(File.Exists(_binaries.ObjectPath(_user, ManagedBinaryStore.Files, account, hash)));
        Assert.False((await _localStore.GetAsync(_user, account, image.ObjectKey)).Trashed);
        Assert.Equal(suggestion.Id, (await _db.Set<NoteTaskSuggestionEntity>().SingleAsync()).Id);
        Assert.Equal(extraction.Id, (await _db.Set<NoteTaskSuggestionExtractionEntity>().SingleAsync()).Id);
        Assert.Equal(audio.Id, (await _db.AiCallAudio.SingleAsync()).Id);
        Assert.Equal(image.ObjectKey, (await _db.AiCallImages.SingleAsync()).ObjectKey);
        Assert.Equal(log.Id, (await _db.AiRequestLogs.SingleAsync()).Id);
        Assert.True((await notes.RestoreAsync(_user, note.NoteId, deleted.DeletedAt)).Changed);
        Assert.Equal(note.NoteId, (await _materials.GetAsync(_user, note.VersionId)).Upload.NoteId);
    }

    [Fact]
    public async Task NotePurge_ReleasesSharedHandleOnlyAfterTheOtherNotesReferenceCommit()
    {
        var first = await SeedNoteAsync(_user, "第一篇");
        var second = await SeedNoteAsync(_user, "第二篇");
        var firstLog = SeedAiLog("native-note-asr-task", SeedAsrTask(first));
        var secondLog = SeedAiLog("native-note-asr-task", SeedAsrTask(second));
        var attachments = new FileAttachmentStore(_db, _providerHarness.Sessions);
        var image = await attachments.StoreAsync(_user, $"ai-calls/{firstLog.Id:D}/shared.png",
            new MemoryStream([1, 2]), "image/png", 2);
        var account = LocalFileProvider.IdFor(_user);
        var digest = (await _localStore.GetAsync(_user, account, image.ObjectKey)).BlobKey!;
        var blob = _binaries.ObjectPath(_user, ManagedBinaryStore.Files, account, digest);
        foreach (var log in new[] { firstLog, secondLog })
            _db.Add(new AiCallImageEntity
            {
                LogId = log.Id, ObjectKey = image.ObjectKey, ProviderKey = image.ProviderKey,
                ProviderId = account, Sha256 = digest
            });
        await _db.SaveChangesAsync();
        var firstDeleted = await _notes.SoftDeleteAsync(_user, first.NoteId);
        var secondDeleted = await _notes.SoftDeleteAsync(_user, second.NoteId);
        _db.ChangeTracker.Clear();
        var secondInventory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _db.ChangeTracker.Tracked += (_, args) =>
        {
            if (args.Entry.Entity is AiCallImageEntity row && row.LogId == secondLog.Id)
                secondInventory.TrySetResult();
        };
        await using var firstDb = new PauseBeforeAttachmentCommit(_dbOptions);
        var firstNotes = new NativeNoteRecycleService(firstDb, _materials, _derived, _asr,
            new AuditLogService(firstDb), new FileAttachmentStore(firstDb, _providerHarness.Sessions));
        var secondNotes = new NativeNoteRecycleService(_db, _materials, _derived, _asr, _audit, attachments);
        var purging = firstNotes.PurgeAsync(_user, first.NoteId, firstDeleted.DeletedAt);
        await firstDb.BeforeCommit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<NativeNotePurgeResult> last;
        try
        {
            Assert.True(File.Exists(blob));
            Assert.Equal(2, await _db.AiCallImages.CountAsync());
            last = secondNotes.PurgeAsync(_user, second.NoteId, secondDeleted.DeletedAt);
            // The second request reaches attachment discovery while the first transaction
            // still owns its reference. It must re-check after the first commit.
            await secondInventory.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { firstDb.AllowCommit.TrySetResult(); }
        await Task.WhenAll(purging, last);
        Assert.False(File.Exists(blob));
        Assert.Empty(await _db.AiCallImages.AsNoTracking().ToListAsync());
        Assert.Equal(2, await _db.AuditLogs.CountAsync(row => row.Action == "recycle_bin.note.purge"));
    }

    [Fact]
    public async Task NotePurge_RefusesAnInFlightRunnerBeforeStartingDestructiveWork()
    {
        var note = await SeedNoteAsync(_user, "正在核对的笔记");
        var taskId = SeedAsrTask(note);
        var deleted = await _notes.SoftDeleteAsync(_user, note.NoteId);
        using (var runner = _asr.TryRunLease(_user, taskId))
        {
            Assert.NotNull(runner);
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                _notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt));
            Assert.Equal(40901, error.ErrorCode);
            Assert.False(await _materials.IsPurgeStartedAsync(_user, note.NoteId, default));
        }
        var purged = await _notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt);
        Assert.Equal(1, purged.AsrTasks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotePurge_MatchesLogTypeAndIdEvenWhenRetryingAnOldMixedInventory(bool retry)
    {
        var removed = await SeedNoteAsync(_user, "要彻底删除的笔记");
        var kept = await SeedNoteAsync(_user, "任务标识碰巧相同的另一篇笔记");
        var asrId = SeedAsrTask(removed);
        var derivedId = SeedDerivedTask(removed);
        SeedDerivedTask(kept, asrId);
        SeedAsrTask(kept, derivedId);
        var removedAsr = SeedAiLogWithContent("native-note-asr-task", asrId);
        var removedDerived = SeedAiLogWithContent("native-note-derived-task", derivedId);
        var keptAsr = SeedAiLog("native-note-asr-task", derivedId);
        var keptDerived = SeedAiLog("native-note-derived-task", asrId);
        _db.AddRange(
            new AiCallAudioEntity { LogId = keptAsr.Id, Name = "keep.wav", Format = "wav", SizeBytes = 4, Sha256 = "a" },
            new AiCallImageEntity { LogId = keptDerived.Id, Name = "keep.png", ContentType = "image/png", SizeBytes = 4, Sha256 = "b" });
        await _db.SaveChangesAsync();
        var deleted = await _notes.SoftDeleteAsync(_user, removed.NoteId);
        if (retry)
        {
            var intent = await _notes.ClaimIntentAsync(_user, removed.NoteId, deleted.DeletedAt, deleted.Title, default);
            intent.AsrTaskIdsJson = JsonSerializer.Serialize(new[] { asrId });
            intent.DerivedTaskIdsJson = JsonSerializer.Serialize(new[] { derivedId });
            intent.AiLogIdsJson = JsonSerializer.Serialize(new[] { removedAsr.Id, removedDerived.Id, keptAsr.Id, keptDerived.Id });
            intent.AiCalls = 4;
            intent.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await _db.SaveChangesAsync();
            await _materials.MarkPurgeStartedAsync(_user, removed.NoteId, deleted.DeletedAt);
            await _asr.DeleteForNoteAsync(_user, removed.NoteId, default);
            await _derived.DeleteNoteAsync(_user, removed.NoteId);
        }

        var result = await _notes.PurgeAsync(_user, removed.NoteId, deleted.DeletedAt);

        Assert.Equal(2, result.AiCalls);
        var remaining = await _db.AiRequestLogs.AsNoTracking().ToListAsync();
        Assert.Equal(4, remaining.Count);
        AssertPurgedLog(remaining.Single(log => log.Id == removedAsr.Id));
        AssertPurgedLog(remaining.Single(log => log.Id == removedDerived.Id));
        Assert.False(AiRequestContentPurger.IsPurged(remaining.Single(log => log.Id == keptAsr.Id).MetadataJson));
        Assert.False(AiRequestContentPurger.IsPurged(remaining.Single(log => log.Id == keptDerived.Id).MetadataJson));
        Assert.Equal(keptAsr.Id, (await _db.AiCallAudio.SingleAsync()).LogId);
        Assert.Equal(keptDerived.Id, (await _db.AiCallImages.SingleAsync()).LogId);
        Assert.Equal(kept.NoteId, (await _asr.ReadAsync(_user, derivedId, default)).NoteId);
        Assert.Equal(kept.NoteId, (await _derived.ReadTaskAsync(_user, asrId, default)).NoteId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateTaskCreationCannotRepublishPreparedInputsAfterRecycleOrPurge(bool purge)
    {
        var material = NoteDerivedFixture.CreateMaterial(withVisuals: false);
        await NoteDerivedFixture.UploadAsync(_materials, _user, material);
        var version = await _materials.GetAsync(_user, material.VersionId);
        var steps = NoteAsrPlan.Build(version);
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material));
        var deleted = await _notes.SoftDeleteAsync(_user, material.NoteId);
        if (purge) await _notes.PurgeAsync(_user, material.NoteId, deleted.DeletedAt);

        var asrError = await Assert.ThrowsAsync<DomainException>(() => _asr.CreateAsync(_user,
            new(Guid.NewGuid(), _user, material.VersionId, null, "zh"), version, steps, default));
        var derivedError = await Assert.ThrowsAsync<DomainException>(() => _derived.CreateTaskAsync(_user,
            new(Guid.NewGuid(), _user, material.VersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            plan, "late-derived-task", default));

        Assert.Equal(40901, asrError.ErrorCode);
        Assert.Equal(40901, derivedError.ErrorCode);
        Assert.Empty(await _asr.ListForNoteAsync(_user, material.NoteId, default));
        Assert.Empty(await _derived.ListTasksAsync(_user, material.NoteId, default));
    }

    [Fact]
    public async Task LifecycleWriteComparesTheOriginalRevisionEvenWhenTheClockHasNotAdvanced()
    {
        var note = await SeedNoteAsync(_user, "同一时钟下的两次回收");
        var original = await _materials.GetMcpSnapshotAsync(_user, note.NoteId, 1);
        var first = await _notes.SoftDeleteAsync(_user, note.NoteId, original.Revision, default);
        var firstSnapshot = await _materials.GetMcpSnapshotAsync(_user, note.NoteId, 1);
        await _notes.RestoreAsync(_user, note.NoteId, first.DeletedAt, firstSnapshot.Revision, default);
        var active = await _materials.GetMcpSnapshotAsync(_user, note.NoteId, 1);
        Assert.NotEqual(original.Revision, active.Revision);
        var lateDelete = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.SoftDeleteAsync(_user, note.NoteId, original.Revision, default));
        Assert.Equal(40901, lateDelete.ErrorCode);
        var second = await _notes.SoftDeleteAsync(_user, note.NoteId, active.Revision, default);
        var secondSnapshot = await _materials.GetMcpSnapshotAsync(_user, note.NoteId, 1);
        Assert.True(second.DeletedAt > first.DeletedAt);
        Assert.NotEqual(firstSnapshot.Revision, secondSnapshot.Revision);

        // The old request has read G2's timestamp following its earlier G1 revision check.
        var lateRestore = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.RestoreAsync(_user, note.NoteId, second.DeletedAt, firstSnapshot.Revision, default));
        Assert.Equal(40901, lateRestore.ErrorCode);
        var stalePurge = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.PurgeAsync(_user, note.NoteId, first.DeletedAt));
        Assert.Equal(40901, stalePurge.ErrorCode);
        var current = await _materials.GetMcpSnapshotAsync(_user, note.NoteId, 1);
        Assert.Equal(secondSnapshot.Revision, current.Revision);
        Assert.Equal("Recycled", current.Status);
        Assert.Equal(second.DeletedAt, (await _materials.GetDeletedAsync(_user, note.NoteId))!.DeletedAt);
        Assert.Empty(await _db.RecycleBinPurgeIntents.ToListAsync());
    }

    [Fact]
    public async Task Purge_DoesNotPermanentlyDeleteAnActiveNote()
    {
        var note = await SeedNoteAsync(_user, "仍在使用的笔记");

        var receipt = await _service.PurgeAsync(Batch((RecycleBinDomains.Note, note.NoteId)));

        Assert.Equal("failed", Assert.Single(receipt.Items).Status);
        Assert.NotNull(await _materials.GetCurrentAsync(_user, note.NoteId));
    }

    [Fact]
    public async Task FailedPrecheckThenRestore_StalePurgeRetriesNeverDeleteActiveNote()
    {
        var note = await SeedNoteAsync(_user, "预检失败后已恢复的笔记");
        var asrTaskId = SeedAsrTask(note);
        _db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
        {
            OwnerId = _user,
            TaskId = asrTaskId,
            NoteId = note.NoteId,
            VersionId = note.VersionId,
            State = "Leased"
        });
        await _db.SaveChangesAsync();
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);

        var precheck = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.PurgeAsync(_user, note.NoteId, deleted!.DeletedAt));
        Assert.Equal(40901, precheck.ErrorCode);

        var pending = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.UserId == _user
                && row.Domain == "note"
                && row.ItemId == note.NoteId);
        Assert.Equal(RecycleBinPurgePhases.Pending, pending.Phase);
        Assert.Null(pending.LeaseToken);
        Assert.NotNull(pending.LastError);

        var restored = await _service.RestoreAsync(Batch((RecycleBinDomains.Note, note.NoteId)));
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(restored.Items).Status);
        var abandoned = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == pending.Id);
        Assert.Equal(RecycleBinPurgePhases.Abandoned, abandoned.Phase);
        Assert.Null(abandoned.LeaseToken);

        var expectedRetry = await _service.PurgeAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(
                RecycleBinDomains.Note,
                note.NoteId,
                deleted!.DeletedAt)
        ], Guid.NewGuid()));
        var noTokenRetry = await _service.PurgeAsync(
            Batch((RecycleBinDomains.Note, note.NoteId)));

        var expectedResult = Assert.Single(expectedRetry.Items);
        var noTokenResult = Assert.Single(noTokenRetry.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, expectedResult.Status);
        Assert.Equal(40901, expectedResult.ErrorCode);
        Assert.Equal(RecycleBinItemStatuses.Failed, noTokenResult.Status);
        Assert.Equal(40901, noTokenResult.ErrorCode);

        var current = await _materials.GetCurrentAsync(_user, note.NoteId);
        Assert.Equal(note.VersionId, current.Upload.VersionId);
        Assert.NotNull(await _materials.GetAsync(_user, note.VersionId));
        Assert.NotNull(await _asr.ReadAsync(_user, asrTaskId, default));
        Assert.True(File.Exists(Path.Combine(
            _root, "asr-tasks", _user.ToString("D"), asrTaskId + ".json")));
        Assert.NotNull(await _db.NoteAsrAttempts.SingleOrDefaultAsync(
            row => row.TaskId == asrTaskId && row.NoteId == note.NoteId));
        Assert.Equal(0, await _db.AuditLogs.CountAsync(row =>
            row.Action == "recycle_bin.note.purge"
            && row.ResourceId == note.NoteId.ToString("D")));
        Assert.Equal(RecycleBinPurgePhases.Abandoned,
            (await _db.RecycleBinPurgeIntents.AsNoTracking()
                .SingleAsync(row => row.Id == pending.Id)).Phase);
    }

    [Fact]
    public async Task NotePurge_ContributorFailureThenRestore_OldTokenRetryFailsClosed()
    {
        var note = await SeedNoteAsync(_user, "贡献者预检失败后恢复的笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);
        var failingNotes = new NativeNoteRecycleService(
            _db,
            _materials,
            _derived,
            _asr,
            _audit,
            purgeContributors: [new ThrowingPurgeContributor()]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingNotes.PurgeAsync(_user, note.NoteId, deleted!.DeletedAt));

        var pending = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.UserId == _user
                && row.Domain == "note"
                && row.ItemId == note.NoteId);
        Assert.Equal(RecycleBinPurgePhases.Pending, pending.Phase);
        Assert.Null(pending.LeaseToken);
        Assert.NotNull(pending.LastError);

        var restored = await _service.RestoreAsync(
            Batch((RecycleBinDomains.Note, note.NoteId)));
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(restored.Items).Status);

        var withOldToken = await _service.PurgeAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted.DeletedAt)
        ], Guid.NewGuid()));
        var withoutToken = await _service.PurgeAsync(
            Batch((RecycleBinDomains.Note, note.NoteId)));
        var oldTokenResult = Assert.Single(withOldToken.Items);
        var tokenlessResult = Assert.Single(withoutToken.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, oldTokenResult.Status);
        Assert.Equal(40901, oldTokenResult.ErrorCode);
        Assert.Equal(RecycleBinItemStatuses.Failed, tokenlessResult.Status);
        Assert.Equal(40901, tokenlessResult.ErrorCode);

        var current = await _materials.GetCurrentAsync(_user, note.NoteId);
        Assert.Equal(note.VersionId, current.Upload.VersionId);
        Assert.NotNull(await _materials.GetAsync(_user, note.VersionId));
        Assert.Contains((await _materials.ListMcpNotesAsync(_user, "active", 0, 50)).Items,
            item => item.NoteId == note.NoteId);
        Assert.Empty(await _db.AuditLogs
            .Where(row => row.Action == "recycle_bin.note.purge"
                && row.ResourceId == note.NoteId.ToString("D"))
            .ToListAsync());
        Assert.Equal(RecycleBinPurgePhases.Abandoned,
            (await _db.RecycleBinPurgeIntents.AsNoTracking()
                .SingleAsync(row => row.Id == pending.Id)).Phase);
    }

    [Fact]
    public async Task PurgeIntent_StaleLeaseTokenCannotRenewCompleteOrReleaseNewClaim()
    {
        var note = await SeedNoteAsync(_user, "清理租约令牌回归");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);

        var first = await _notes.ClaimIntentAsync(
            _user, note.NoteId, deleted!.DeletedAt, deleted.Title, default);
        var staleToken = first.LeaseToken!.Value;
        first.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var second = await _notes.ClaimIntentAsync(
            _user, note.NoteId, deleted.DeletedAt, deleted.Title, default);
        var newToken = second.LeaseToken!.Value;
        Assert.NotEqual(staleToken, newToken);

        await _notes.ReleaseIntentAsync(first.Id, staleToken, "stale release", default);
        var afterRelease = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == first.Id);
        Assert.Equal(RecycleBinPurgePhases.Pending, afterRelease.Phase);
        Assert.Equal<Guid?>(newToken, afterRelease.LeaseToken);
        Assert.True(afterRelease.LeaseExpiresAt > DateTimeOffset.UtcNow);
        Assert.Null(afterRelease.LastError);

        var staleRenew = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.RenewIntentLeaseAsync(first.Id, staleToken, default));
        Assert.Equal(40901, staleRenew.ErrorCode);
        var staleComplete = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.MarkCompletedAsync(first.Id, staleToken, default));
        Assert.Equal(40901, staleComplete.ErrorCode);

        var afterStale = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == first.Id);
        Assert.Equal(RecycleBinPurgePhases.Pending, afterStale.Phase);
        Assert.Equal<Guid?>(newToken, afterStale.LeaseToken);

        await _notes.RenewIntentLeaseAsync(first.Id, newToken, default);
        await _notes.MarkCompletedAsync(first.Id, newToken, default);
        var completed = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == first.Id);
        Assert.Equal(RecycleBinPurgePhases.Completed, completed.Phase);
        Assert.Null(completed.LeaseToken);
    }

    [Fact]
    public async Task PurgeIntent_LeaseWithoutExpiryCannotBeStolen()
    {
        var note = await SeedNoteAsync(_user, "无过期时间的清理租约");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);
        var intent = await _notes.ClaimIntentAsync(
            _user, note.NoteId, deleted!.DeletedAt, deleted.Title, default);

        intent.LeaseExpiresAt = null;
        await _db.SaveChangesAsync();

        var stolen = await Assert.ThrowsAsync<DomainException>(() =>
            _notes.ClaimIntentAsync(
                _user, note.NoteId, deleted.DeletedAt, deleted.Title, default));
        Assert.Equal(40901, stolen.ErrorCode);
        var after = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == intent.Id);
        Assert.Equal(intent.LeaseToken, after.LeaseToken);
        Assert.Null(after.LeaseExpiresAt);
    }

    [Fact]
    public async Task NoteRestore_ActivePurgeLeaseFailsClosed()
    {
        var note = await SeedNoteAsync(_user, "永久清理进行中不能恢复");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);
        var intent = await _notes.ClaimIntentAsync(
            _user, note.NoteId, deleted!.DeletedAt, deleted.Title, default);
        Assert.NotNull(intent.LeaseToken);

        var blocked = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted.DeletedAt)
        ], Guid.NewGuid()));
        var blockedResult = Assert.Single(blocked.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, blockedResult.Status);
        Assert.Equal(40901, blockedResult.ErrorCode);
        Assert.NotNull(await _materials.GetDeletedAsync(_user, note.NoteId));
        Assert.Equal(note.NoteId,
            (await _materials.GetForReadOnlyAsync(_user, note.VersionId)).Upload.NoteId);

        await _notes.ReleaseIntentAsync(
            intent.Id, intent.LeaseToken!.Value, "synthetic failed purge", default);
        var restored = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted.DeletedAt)
        ], Guid.NewGuid()));
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(restored.Items).Status);
        Assert.Equal(note.VersionId,
            (await _materials.GetCurrentAsync(_user, note.NoteId)).Upload.VersionId);
    }

    [Fact]
    public async Task NoteRestore_ExpiredPurgeLeaseFencesOffStaleWorker()
    {
        var note = await SeedNoteAsync(_user, "过期清理租约不能阻塞恢复");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);
        var intent = await _notes.ClaimIntentAsync(
            _user, note.NoteId, deleted!.DeletedAt, deleted.Title, default);
        var staleToken = intent.LeaseToken!.Value;
        intent.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var restored = await _service.RestoreAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted.DeletedAt)
        ], Guid.NewGuid()));
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(restored.Items).Status);
        Assert.Equal(note.VersionId,
            (await _materials.GetCurrentAsync(_user, note.NoteId)).Upload.VersionId);

        var fenced = await _db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == intent.Id);
        Assert.Equal(RecycleBinPurgePhases.Abandoned, fenced.Phase);
        Assert.Null(fenced.LeaseToken);
        await Assert.ThrowsAsync<DomainException>(() =>
            _notes.RenewIntentLeaseAsync(intent.Id, staleToken, default));
    }

    [Fact]
    public async Task NotePurge_AfterPartialFailureBlocksRestore_AndRetryCompletes()
    {
        var note = await SeedNoteAsync(_user, "清理中断后不能恢复成残缺笔记");
        await _notes.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await _materials.GetDeletedAsync(_user, note.NoteId);

        await _materials.MarkPurgeStartedAsync(_user, note.NoteId, deleted!.DeletedAt);

        var restore = await _service.RestoreAsync(Batch((RecycleBinDomains.Note, note.NoteId)));
        var failed = Assert.Single(restore.Items);
        Assert.Equal(RecycleBinItemStatuses.Failed, failed.Status);
        Assert.Equal(40901, failed.ErrorCode);
        Assert.NotNull(await _materials.GetDeletedAsync(_user, note.NoteId));

        var purge = await _service.PurgeAsync(new RecycleBinBatchRequest(
        [
            new RecycleBinItemRef(RecycleBinDomains.Note, note.NoteId, deleted.DeletedAt)
        ], Guid.NewGuid()));
        Assert.Equal(RecycleBinItemStatuses.Success, Assert.Single(purge.Items).Status);
        Assert.Null(await _materials.GetDeletedAsync(_user, note.NoteId));
        await Assert.ThrowsAsync<DomainException>(() => _materials.GetAsync(_user, note.VersionId));
    }

    [Fact]
    public async Task NotePurge_RemovesAsrRoutingBatchAndTaskSuggestionEvidence()
    {
        var note = await SeedNoteAsync(_user, "深度清理的笔记");
        var asrTaskId = SeedAsrTask(note);
        var derivedTaskId = SeedDerivedTask(note);
        var asrLog = SeedAiLogWithContent("native-note-asr-task", asrTaskId);
        var derivedLog = SeedAiLogWithContent("native-note-derived-task", derivedTaskId);
        var artifactVersionId = Guid.NewGuid();
        var suggestionLog = SeedAiLogWithContent("note-derived-version", artifactVersionId);
        var attempt = new NoteAsrAttemptEntity
        {
            Id = Guid.NewGuid(),
            OwnerId = _user,
            TaskId = asrTaskId,
            NoteId = note.NoteId,
            VersionId = note.VersionId,
            State = "Succeeded"
        };
        var lease = new NoteAsrLeaseEntity
        {
            OwnerId = _user,
            AttemptId = attempt.Id,
            NodeId = Guid.NewGuid(),
            Status = "Expired",
            ExpiresAt = Now.AddMinutes(-1)
        };
        var receipt = new NoteAsrAckReceiptEntity
        {
            OwnerId = _user,
            AttemptId = attempt.Id,
            LeaseId = lease.Id,
            Kind = "segment",
            Result = "Succeeded",
            ResultText = "敏感转写内容"
        };
        var evidence = new NoteAsrSegmentEvidenceEntity
        {
            OwnerId = _user,
            AttemptId = attempt.Id,
            TaskId = asrTaskId,
            VersionId = note.VersionId,
            ResultText = "敏感分片证据"
        };
        var batch = new NoteAsrBatchJobEntity
        {
            OwnerId = _user,
            TaskId = asrTaskId,
            AttemptId = attempt.Id,
            Status = "Completed",
            CredentialSecret = "protected-credential",
            ResultJson = "{\"text\":\"敏感批量结果\"}"
        };
        var extraction = new NoteTaskSuggestionExtractionEntity
        {
            UserId = _user,
            RequestId = Guid.NewGuid(),
            NoteId = note.NoteId,
            ArtifactId = Guid.NewGuid(),
            ArtifactVersionId = artifactVersionId,
            SourceContentMarkdown = "敏感任务建议正文",
            Status = NoteTaskSuggestionExtractionStatuses.Succeeded,
            AiCallLogId = suggestionLog.Id
        };
        var suggestion = new NoteTaskSuggestionEntity
        {
            UserId = _user,
            ExtractionId = extraction.Id,
            NoteId = note.NoteId,
            ArtifactId = extraction.ArtifactId,
            ArtifactVersionId = artifactVersionId,
            Title = "敏感任务标题",
            Description = "敏感任务描述"
        };
        _db.AddRange(lease, receipt, evidence, batch, extraction, suggestion, attempt);
        _db.AiAsrJobs.Add(new AiAsrJobEntity
        {
            OwnerId = _user,
            LogId = asrLog.Id,
            ClientRequestId = Guid.NewGuid()
        });
        await _db.SaveChangesAsync();
        await _notes.SoftDeleteAsync(_user, note.NoteId);

        var result = await _service.PurgeAsync(Batch((RecycleBinDomains.Note, note.NoteId)));

        Assert.Equal("success", Assert.Single(result.Items).Status);
        Assert.Empty(await _db.NoteAsrAttempts.ToListAsync());
        Assert.Empty(await _db.NoteAsrLeases.ToListAsync());
        Assert.Empty(await _db.NoteAsrAckReceipts.ToListAsync());
        Assert.Empty(await _db.NoteAsrSegmentEvidence.ToListAsync());
        Assert.Empty(await _db.NoteAsrBatchJobs.ToListAsync());
        Assert.Empty(await _db.AiAsrJobs.ToListAsync());
        Assert.Empty(await _db.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
        Assert.Empty(await _db.Set<NoteTaskSuggestionEntity>().ToListAsync());
        var purgedLogs = await _db.AiRequestLogs.AsNoTracking().ToListAsync();
        Assert.Equal(3, purgedLogs.Count);
        Assert.All(purgedLogs, AssertPurgedLog);
        Assert.False(File.Exists(Path.Combine(_root, "asr-tasks", _user.ToString("D"), asrTaskId + ".json")));
        Assert.False(File.Exists(Path.Combine(_root, "derived", _user.ToString("D"), "tasks", derivedTaskId + ".json")));
        await Assert.ThrowsAsync<DomainException>(() => _materials.GetAsync(_user, note.VersionId));
        await Assert.ThrowsAsync<DomainException>(() => _asr.ReadAsync(_user, asrTaskId, default));
        await Assert.ThrowsAsync<DomainException>(() => _derived.ReadTaskAsync(_user, derivedTaskId, default));
        var audit = Assert.Single(await _db.AuditLogs
            .Where(row => row.Action == "recycle_bin.note.purge").ToListAsync());
        Assert.DoesNotContain("敏感", audit.MetadataJson);
        Assert.DoesNotContain("protected-credential", audit.MetadataJson);
    }

    [Fact]
    public async Task CalendarPurge_ReusesCalendarRules_AndRemovesBooksWithChildren()
    {
        var book = SeedCalendar(_user, "工作日历", "calendar", deleted: true);
        var evt = SeedEvent(book, "已删日程", deleted: true);
        var taskBook = SeedCalendar(_user, "任务本", "task", deleted: true);
        var task = SeedTask(taskBook, "已删任务", deleted: true);
        var otherBook = SeedCalendar(_other, "别人的日历", "calendar", deleted: true);
        var otherEvent = SeedEvent(otherBook, "别人的日程", deleted: true);
        await _db.SaveChangesAsync();

        var receipt = await _service.PurgeAsync(Batch(
            (RecycleBinDomains.Calendar, evt.Id),
            (RecycleBinDomains.Task, task.Id),
            (RecycleBinDomains.Calendar, book.Id),
            (RecycleBinDomains.Task, taskBook.Id),
            (RecycleBinDomains.Calendar, otherEvent.Id)));

        Assert.Equal(4, receipt.Succeeded);
        Assert.Equal(1, receipt.Failed);
        Assert.Equal("failed", receipt.Items.Single(i => i.Id == otherEvent.Id).Status);
        Assert.Null(await _db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(e => e.Id == evt.Id));
        Assert.Null(await _db.Set<TaskEntity>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(t => t.Id == task.Id));
        Assert.Null(await _db.Set<CalendarEntity>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(c => c.Id == book.Id));
        Assert.Null(await _db.Set<CalendarEntity>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(c => c.Id == taskBook.Id));
        Assert.NotNull(await _db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(e => e.Id == otherEvent.Id));
        Assert.Equal(4, await _db.AuditLogs.CountAsync(x => x.Action == "calendar.recycle_bin.purge"));
    }

    private RecycleBinBatchRequest Batch(params (string Domain, Guid Id)[] items)
        => new(items.Select(item => new RecycleBinItemRef(item.Domain, item.Id, Now)).ToArray(),
            Guid.NewGuid());

    private async Task<(Guid NoteId, Guid VersionId)> SeedNoteAsync(Guid owner, string title)
    {
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var blockId = Guid.NewGuid();
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title,
            revision = 1,
            createdAtMillis = 1,
            blocks = new[] { new { id = blockId.ToString("D"), kind = "markdown", text = "正文" } }
        }, Json);
        var inputJson =
            $"{{\"schemaVersion\":1,\"id\":\"{versionId:D}\",\"createdAtMillis\":1,\"note\":{noteJson},\"recordings\":[]}}";
        var document = Encoding.UTF8.GetBytes("正文");
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = 1,
            inputSha256 = Hash(inputJson),
            files = new object[]
            {
                new { path = "note.json", kind = "Document", sha256 = Hash(noteJson), sizeBytes = noteBytes.Length,
                    blockId = (string?)null, recordingId = (string?)null, segment = (int?)null,
                    chunkIndex = (int?)null, samples = (long?)null },
                new { path = "document.md", kind = "Markdown", sha256 = Hash(document), sizeBytes = document.Length,
                    blockId = (string?)null, recordingId = (string?)null, segment = (int?)null,
                    chunkIndex = (int?)null, samples = (long?)null }
            }
        }, Json);
        var request = new BeginNoteMaterialUploadRequest(
            versionId, noteId, null, inputJson, manifestJson, true);
        await _materials.BeginAsync(owner, request);
        await _materials.UploadPartAsync(owner, versionId, 0, 0, Hash(noteJson), new MemoryStream(noteBytes));
        await _materials.UploadPartAsync(owner, versionId, 1, 0, Hash(document), new MemoryStream(document));
        await _materials.CompleteAsync(owner, versionId);
        return (noteId, versionId);
    }

    private Guid SeedAsrTask((Guid NoteId, Guid VersionId) note, Guid? id = null)
    {
        var taskId = id ?? Guid.NewGuid();
        var folder = Path.Combine(_root, "asr-tasks", _user.ToString("D"));
        Directory.CreateDirectory(folder);
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            owner = _user,
            request = new
            {
                taskId,
                expectedUserId = _user,
                versionId = note.VersionId,
                consent = (object?)null,
                language = "auto"
            },
            fingerprint = "asr-fingerprint",
            noteId = note.NoteId,
            inputSha256 = "asr-input",
            manifestSha256 = "asr-manifest",
            steps = Array.Empty<object>()
        }, Json);
        File.WriteAllText(Path.Combine(folder, taskId.ToString("D") + ".json"), json);
        return taskId;
    }

    private Guid SeedDerivedTask((Guid NoteId, Guid VersionId) note, Guid? id = null)
    {
        var taskId = id ?? Guid.NewGuid();
        var folder = Path.Combine(_root, "derived", _user.ToString("D"), "tasks");
        Directory.CreateDirectory(folder);
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            owner = _user,
            request = new
            {
                taskId,
                expectedUserId = _user,
                versionId = note.VersionId,
                asrTaskId = (Guid?)null,
                consent = new { }
            },
            fingerprint = "derived-fingerprint",
            noteId = note.NoteId,
            inputSha256 = "derived-input",
            manifestSha256 = "derived-manifest",
            steps = Array.Empty<object>()
        }, Json);
        File.WriteAllText(Path.Combine(folder, taskId.ToString("D") + ".json"), json);
        return taskId;
    }

    private AiRequestLogEntity SeedAiLog(string sourceType, Guid sourceId)
    {
        var log = new AiRequestLogEntity
        {
            UserId = _user,
            Module = "notes",
            Purpose = sourceType,
            SourceObjectType = sourceType,
            SourceObjectId = sourceId.ToString("D"),
            Status = "succeeded",
            Model = "test-model",
            CorrelationId = Guid.NewGuid().ToString("N")
        };
        _db.AiRequestLogs.Add(log);
        return log;
    }

    private AiRequestLogEntity SeedAiLogWithContent(string sourceType, Guid sourceId)
    {
        var log = SeedAiLog(sourceType, sourceId);
        log.RequestMessagesJson = "[{\"role\":\"user\",\"content\":\"private prompt\"}]";
        log.RequestPayloadJson = "{\"messages\":[{\"role\":\"user\",\"content\":\"private prompt\"}]}";
        log.ResponseRawJson = "{\"choices\":[{\"message\":{\"content\":\"private reply\"}}]}";
        log.ResponseText = "private reply";
        log.ParsedOutputJson = "{\"text\":\"private reply\"}";
        log.PromptTokens = 17;
        log.CompletionTokens = 23;
        log.TotalTokens = 40;
        log.EstimatedCost = 0.0012m;
        log.Currency = "USD";
        log.InputChars = 13;
        log.OutputChars = 12;
        log.InputHash = "input-hash";
        log.OutputHash = "output-hash";
        log.ErrorMessage = "private error detail";
        log.MetadataJson = "{\"providerAttempted\":true,\"outcomeKnown\":true,\"requestBodyCaptured\":true,\"responseBodyComplete\":true,\"privatePrompt\":\"private prompt\"}";
        return log;
    }

    private static void AssertPurgedLog(AiRequestLogEntity log)
    {
        Assert.Equal("succeeded", log.Status);
        Assert.Equal(17, log.PromptTokens);
        Assert.Equal(23, log.CompletionTokens);
        Assert.Equal(40, log.TotalTokens);
        Assert.Equal(0.0012m, log.EstimatedCost);
        Assert.Equal("USD", log.Currency);
        Assert.Equal("[]", log.RequestMessagesJson);
        Assert.Equal("{}", log.RequestPayloadJson);
        Assert.Equal("{}", log.ResponseRawJson);
        Assert.Null(log.ResponseText);
        Assert.Null(log.ParsedOutputJson);
        Assert.Null(log.ErrorMessage);
        Assert.Equal(0, log.InputChars);
        Assert.Equal(0, log.OutputChars);
        Assert.Equal(string.Empty, log.OutputHash);
        Assert.True(AiRequestContentPurger.IsPurged(log.MetadataJson));
        Assert.DoesNotContain("private prompt", log.MetadataJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private reply", log.MetadataJson, StringComparison.Ordinal);
    }

    private async Task<FileItemEntity> SeedLocalFileAsync(string name)
    {
        var provider = await BuiltinLocalAccount.EnsureAsync(_db, _user, default);
        var session = await _localProvider.OpenSessionAsync(new FileProviderContext(
            provider.Id, _user, provider.Provider, provider.ClientId, provider.DriveId, provider.AccountId,
            _ => throw new InvalidOperationException("local files must not request OAuth")));
        var bytes = Encoding.UTF8.GetBytes("永久清理内容");
        var externalId = await session.Writer.CreateFileAsync(
            new("root", "/"), name, bytes, "text/plain");
        var row = new FileItemEntity
        {
            ProviderId = provider.Id,
            ExternalFileId = externalId,
            Path = "/" + name,
            Name = name,
            ItemType = "file",
            MimeType = "text/plain",
            Size = bytes.Length
        };
        _db.Set<FileItemEntity>().Add(row);
        await _db.SaveChangesAsync();
        return row;
    }

    private FileItemEntity SeedExternalFile(Guid owner, string providerKey, string name, bool deleted)
    {
        var provider = new FileProviderEntity
        {
            UserId = owner,
            Provider = providerKey,
            AccountId = providerKey + "-account",
            AccountName = providerKey,
            Status = "connected"
        };
        var item = new FileItemEntity
        {
            Provider = provider,
            ProviderId = provider.Id,
            ExternalFileId = Guid.NewGuid().ToString("N"),
            Path = "/" + name,
            Name = name,
            ItemType = "file",
            MimeType = "text/plain",
            IsDeleted = deleted,
            DeletedAt = deleted ? Now : null
        };
        _db.Set<FileProviderEntity>().Add(provider);
        _db.Set<FileItemEntity>().Add(item);
        return item;
    }

    private CalendarEntity SeedCalendar(Guid owner, string name, string kind, bool deleted)
    {
        var calendar = new CalendarEntity
        {
            UserId = owner,
            Name = name,
            Kind = kind,
            Color = "#2563EB",
            DeletedAt = deleted ? Now : null,
            DeletedByOperationId = deleted ? Guid.NewGuid() : null,
            DeletedByOperationKind = deleted ? "single" : null
        };
        _db.Set<CalendarEntity>().Add(calendar);
        return calendar;
    }

    private EventEntity SeedEvent(CalendarEntity calendar, string title, bool deleted = false)
    {
        var evt = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Title = title,
            Uid = Guid.NewGuid().ToString("N"),
            DtStart = Now.AddHours(1),
            DtEnd = Now.AddHours(2),
            DeletedAt = deleted ? Now : null,
            DeletedByOperationId = deleted ? Guid.NewGuid() : null,
            DeletedByOperationKind = deleted ? "single" : null
        };
        _db.Set<EventEntity>().Add(evt);
        return evt;
    }

    private TaskEntity SeedTask(CalendarEntity book, string title, bool deleted = false)
    {
        var task = new TaskEntity
        {
            UserId = book.UserId,
            Calendar = book,
            CalendarId = book.Id,
            Title = title,
            Uid = Guid.NewGuid().ToString("N"),
            DtStart = Now.AddHours(1),
            DeletedAt = deleted ? Now : null,
            DeletedByOperationId = deleted ? Guid.NewGuid() : null,
            DeletedByOperationKind = deleted ? "single" : null
        };
        _db.Set<TaskEntity>().Add(task);
        return task;
    }

    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));

    private static string Hash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public void Dispose()
    {
        _providerHarness.Dispose();
        _db.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Role { get; } = "user";
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class PauseBeforeAttachmentCommit(DbContextOptions<PimDbContext> options) : PimDbContext(options)
    {
        public TaskCompletionSource BeforeCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (ChangeTracker.Entries<AiCallImageEntity>().Any(entry => entry.State == EntityState.Deleted))
            {
                BeforeCommit.TrySetResult();
                await AllowCommit.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return await base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class ThrowingPurgeContributor : INotePurgeContributor
    {
        public Task<NotePurgeContribution> StagePurgeAsync(Guid owner, Guid noteId,
            CancellationToken ct) =>
            throw new InvalidOperationException(
                "Synthetic preflight failure before purge inventory is persisted.");
    }
}
