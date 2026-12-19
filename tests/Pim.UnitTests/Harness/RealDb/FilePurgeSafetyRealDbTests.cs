using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Api.DTOs;
using Pim.Api.Services;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Operations;
using Pim.Infrastructure.Storage;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;
using Pim.Module.QuickNotes.Entities;
using Pim.UnitTests.Files;
using Xunit;

namespace Pim.UnitTests.Harness.RealDb;

[Trait("DataSource", "RealDb")]
public sealed class FilePurgeSafetyRealDbTests : IAsyncLifetime
{
    // Deliberately give unrelated deletions the same timestamp.
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-25T02:00:00Z");
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-file-purge", Guid.NewGuid().ToString("N"));
    private readonly HarnessClock _clock = new(Now);
    private readonly EphemeralDataProtectionProvider _protection = new();
    private TempMigrationDatabase? _temp;
    private FilesProviderHarness? _harness;
    private LocalFileStore _store = null!;
    private LocalFileGrants _grants = null!;
    private FileWriteService _files = null!;
    private RecycleBinPurgeService _recycle = null!;
    private PimDbContext Db => _temp!.Db;
    private Guid Provider => LocalFileProvider.IdFor(_owner);

    [SkippableFact]
    public async Task Purge_UsesOnlyTheSelectedGroup_AndDetachedEarlierGroupRestoresToRoot()
    {
        await SetUpAsync();
        var root = await FolderAsync("/工程");
        var nested = await FolderAsync("/工程/资料");
        var prior = await FolderAsync("/工程/资料/早先回收");
        var retained = await UploadAsync(prior.Path, "保留.txt", [1, 2]);
        var shared = await UploadAsync(nested.Path, "副本.txt", [1, 2]);
        var removed = await UploadAsync(root.Path, "说明.txt", [3]);
        var sharedBlob = await BlobPathAsync(shared);
        var removedBlob = await BlobPathAsync(removed);
        await _files.DeleteToTrashAsync(prior.Id);
        await _files.DeleteToTrashAsync(root.Id);
        var sourceGroup = await _store.GetTrashGroupEvidenceAsync(_owner, Provider, root.ExternalFileId);
        Assert.NotNull(sourceGroup);
        Assert.NotEqual(root.DeleteGroupId, sourceGroup.GroupId);
        Assert.NotEqual(prior.DeleteGroupId, root.DeleteGroupId);

        var next = await FolderAsync("/工程");
        var nextFile = await UploadAsync(next.Path, "说明.txt", [4]);
        var nextBlob = await BlobPathAsync(nextFile);
        await _files.DeleteToTrashAsync(next.Id);
        var live = await FolderAsync("/工程");
        var liveFile = await UploadAsync(live.Path, "说明.txt", [5]);
        var otherProvider = await BuiltinLocalAccount.EnsureAsync(Db, _other, default);
        var other = new FileItemEntity
        {
            ProviderId = otherProvider.Id, ExternalFileId = removed.ExternalFileId,
            Name = removed.Name, Path = removed.Path, DeleteGroupId = root.DeleteGroupId,
            IsDeleted = true, DeletedAt = Now
        };
        Db.Add(other);
        await Db.SaveChangesAsync();

        Assert.Equal(1, (await PurgeAsync(root)).Succeeded);
        await AssertReceiptsAsync(root, nested, shared, removed);
        Assert.False(File.Exists(removedBlob));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(sharedBlob));
        Assert.Equal(new byte[] { 4 }, await File.ReadAllBytesAsync(nextBlob));
        Assert.Equal(new byte[] { 5 }, await File.ReadAllBytesAsync(await BlobPathAsync(liveFile)));
        var catalog = await CatalogAsync();
        Assert.DoesNotContain(root.ExternalFileId, catalog.Keys);
        Assert.True(catalog[next.ExternalFileId].Trashed);
        Assert.Null(catalog[prior.ExternalFileId].ParentId);
        Assert.Equal(prior.Path, LocalFileStore.PathOf(catalog, catalog[prior.ExternalFileId]));
        var detached = await ReloadAsync(prior.Id);
        Assert.True(detached.IsDeleted);
        Assert.Null(detached.ParentExternalFileId);
        Assert.Equal(prior.Path, detached.Path);
        Assert.Equal(prior.DeleteGroupId, detached.DeleteGroupId);
        Assert.True((await ReloadAsync(other.Id)).IsDeleted);
        Assert.True((await ReloadAsync(nextFile.Id)).IsDeleted);
        Assert.False((await ReloadAsync(liveFile.Id)).IsDeleted);
        Assert.Equal(1, (await PurgeAsync(shared)).Succeeded);
        await AssertReceiptsAsync(root, nested, shared, removed);

        var restored = await _files.RestoreAsync(prior.Id, Now);
        Assert.Equal("/早先回收", restored.Path);
        Assert.Equal(LocalFileStore.RootId, (await ReloadAsync(prior.Id)).ParentExternalFileId);
        Assert.Equal("/早先回收/保留.txt", (await ReloadAsync(retained.Id)).Path);
        Assert.Equal(sharedBlob, await BlobPathAsync(retained));
        Assert.True((await ReloadAsync(next.Id)).IsDeleted);
    }

    [SkippableFact]
    public async Task Purge_SourceIndexMismatchFailsBeforeAnyBlobOrMarkerChange()
    {
        await SetUpAsync();
        var root = await FolderAsync("/待核实");
        var child = await UploadAsync(root.Path, "文件.txt", [6]);
        var blob = await BlobPathAsync(child);
        await _files.DeleteToTrashAsync(root.Id);
        child.DeleteGroupId = Guid.NewGuid();
        await Db.SaveChangesAsync();
        Assert.Equal(40901, Assert.Single((await PurgeAsync(root)).Items).ErrorCode);

        var indexed = await Db.Set<FileItemEntity>().SingleAsync(item => item.Id == child.Id);
        indexed.DeleteGroupId = root.DeleteGroupId;
        var unexpected = new FileItemEntity
        {
            ProviderId = Provider, Name = "组外文件", Path = "/其他目录/组外文件",
            ExternalFileId = Guid.NewGuid().ToString("N"), IsDeleted = true,
            DeleteGroupId = root.DeleteGroupId, DeletedAt = Now
        };
        Db.Add(unexpected);
        await Db.SaveChangesAsync();
        Assert.Equal(40901, Assert.Single((await PurgeAsync(root)).Items).ErrorCode);
        Assert.True(File.Exists(blob));
        Assert.Empty(await _store.GetPendingPurgeIdsAsync(_owner, Provider));
        Assert.Empty(await Db.RecycleBinPurgeIntents.ToListAsync());
        Assert.True((await ReloadAsync(unexpected.Id)).IsDeleted);

        await Db.Set<FileItemEntity>().Where(item => item.Id == unexpected.Id).ExecuteDeleteAsync();
        await _store.TransactionAsync(_owner, Provider, entries =>
        {
            entries.Remove(root.ExternalFileId);
            return Task.FromResult(true);
        }, true, default);
        Assert.Equal(40901, Assert.Single((await PurgeAsync(root)).Items).ErrorCode);
        Assert.True((await ReloadAsync(root.Id)).IsDeleted);
        Assert.True(File.Exists(blob));
        Assert.Empty(await Db.RecycleBinPurgeIntents.ToListAsync());
    }

    [SkippableFact]
    public async Task Purge_BlocksDirectReferencesIncludingUnindexedMembers_ButPreservesSharedContent()
    {
        await SetUpAsync();
        var root = await FolderAsync("/材料");
        var child = await UploadAsync(root.Path, "原图.png", [7, 8]);
        var twin = await UploadAsync("/", "另一句柄.png", [7, 8]);
        var blob = await BlobPathAsync(child);
        var audio = await _store.CreateAsync(_owner, Provider, root.ExternalFileId, root.Path,
            "录音.wav", false, new MemoryStream([9]), "audio/wav", 1);
        var audioBlob = _store.Binaries.ObjectPath(_owner, ManagedBinaryStore.Files, Provider, audio.BlobKey!);
        await _files.DeleteToTrashAsync(root.Id);

        var log = new AiRequestLogEntity { UserId = _owner };
        var foreignLog = new AiRequestLogEntity { UserId = _other };
        Db.AiRequestLogs.AddRange(log, foreignLog);
        var image = new AiCallImageEntity
        {
            LogId = log.Id, ProviderId = Provider, ProviderKey = "local", ObjectKey = child.ExternalFileId
        };
        Db.AiCallImages.AddRange(image,
            new AiCallImageEntity { LogId = log.Id, Index = 1, ProviderId = Provider, ObjectKey = twin.ExternalFileId },
            new AiCallImageEntity { LogId = log.Id, Index = 2, ProviderId = Guid.NewGuid(), ObjectKey = child.ExternalFileId },
            new AiCallImageEntity { LogId = foreignLog.Id, ProviderId = Provider, ObjectKey = child.ExternalFileId });
        Db.AiCallAudio.Add(new AiCallAudioEntity
        {
            LogId = log.Id, ProviderKey = "LOCAL", ObjectKey = audio.Id
        });
        var attachment = new QuickNoteAttachmentEntity
        {
            UserId = _owner, StorageAccountId = Provider, StorageProvider = "local",
            ObjectKey = child.ExternalFileId, FileName = child.Name
        };
        Db.Add(attachment);
        var calendar = new CalendarEntity { UserId = _owner, Name = "资料日历" };
        var evt = new EventEntity
        {
            Calendar = calendar, Uid = "file-purge-event", Title = "附件", DtStart = Now, DtEnd = Now.AddHours(1),
            AttachmentReferencesJson = EventFieldCodec.SerializeAttachments(
                [new EventAttachmentReferenceDto("pimFile", child.Id.ToString("D"), child.Name)])
        };
        Db.Add(evt);
        await Db.SaveChangesAsync();

        async Task AssertBlockedAsync(string reason)
        {
            var result = Assert.Single((await PurgeAsync(root)).Items);
            Assert.Equal(40901, result.ErrorCode);
            Assert.Contains(reason, result.Message);
            Assert.True(File.Exists(blob));
            Assert.True(File.Exists(audioBlob));
            Assert.Empty(await _store.GetPendingPurgeIdsAsync(_owner, Provider));
            Assert.Empty(await Db.RecycleBinPurgeIntents.ToListAsync());
        }

        await AssertBlockedAsync("图片");
        await Db.AiCallImages.Where(row => row.Id == image.Id).ExecuteDeleteAsync();
        await AssertBlockedAsync("音频");
        await Db.AiCallAudio.Where(row => row.LogId == log.Id).ExecuteDeleteAsync();
        await AssertBlockedAsync("速记");
        await Db.Set<QuickNoteAttachmentEntity>().Where(row => row.Id == attachment.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DeletedAt, (DateTimeOffset?)Now));
        await AssertBlockedAsync("日程");
        await Db.Set<EventEntity>().Where(row => row.Id == evt.Id).ExecuteDeleteAsync();

        Assert.Equal(1, (await PurgeAsync(root)).Succeeded);
        await AssertReceiptsAsync(root, child);
        Assert.False(File.Exists(audioBlob));
        Assert.Equal(new byte[] { 7, 8 }, await File.ReadAllBytesAsync(await BlobPathAsync(twin)));
        Assert.Equal(3, await Db.AiCallImages.CountAsync());
    }

    [SkippableFact]
    public async Task Purge_ProtectsUnpublishedSealedUploadUntilRetry_ButReleasesExpiredAndCompletedHashes()
    {
        await SetUpAsync();
        var root = await FolderAsync("/旧文件");
        var expiring = await UploadAsync(root.Path, "旧版.bin", [21]);
        var retained = await UploadAsync(root.Path, "新版.bin", [22]);
        var expiredBlob = await BlobPathAsync(expiring);
        var retainedBlob = await BlobPathAsync(retained);
        await _files.DeleteToTrashAsync(root.Id);

        // A second writer takes the name after the grant was issued. The server seals
        // and deduplicates the bytes, then hits the real publication conflict.
        async Task<(Guid UploadId, string Ticket)> SealWithNameConflictAsync(string name, byte content)
        {
            var session = await _files.CreateUploadSessionAsync(Provider, "/", name);
            var uploadId = Guid.Parse(session.UploadUrl.Split('?')[0].Split('/')[^1]);
            var ticket = Uri.UnescapeDataString(session.UploadUrl.Split("ticket=")[1]);
            var grant = _grants.UploadTicket(uploadId, ticket);
            var blocker = await UploadAsync("/", name, [23]);
            var conflict = await Assert.ThrowsAsync<DomainException>(() =>
                _grants.UploadAsync(grant, "bytes 0-0/1", new MemoryStream([content]), default));
            Assert.Equal(40901, conflict.ErrorCode);
            Assert.False(File.Exists(_store.Binaries.ObjectPath(
                _owner, ManagedBinaryStore.Uploads, uploadId, ManagedBinaryStore.UploadKey)));
            await _files.RenameAsync(blocker.Id, "占位-" + name);
            return (uploadId, ticket);
        }

        await SealWithNameConflictAsync("过期.bin", 21);
        _clock.Advance(TimeSpan.FromHours(1));
        var pending = await SealWithNameConflictAsync("待发布.bin", 22);
        _clock.Advance(TimeSpan.FromHours(23));
        ReopenServices();
        Assert.Equal(1, (await PurgeAsync(root)).Succeeded);
        await AssertReceiptsAsync(root, expiring, retained);
        Assert.False(File.Exists(expiredBlob));
        Assert.Equal(new byte[] { 22 }, await File.ReadAllBytesAsync(retainedBlob));

        var retryGrant = _grants.UploadTicket(pending.UploadId, pending.Ticket);
        var published = await _grants.UploadAsync(retryGrant, "bytes 0-0/1", new MemoryStream([22]), default);
        Assert.NotNull(published.Id);
        var result = await _files.RegisterUploadedFileAsync(Provider, "/", "待发布.bin", published.Id);
        var file = await ReloadAsync(result.ItemId);
        Assert.Equal(retainedBlob, await BlobPathAsync(file));
        await _files.DeleteToTrashAsync(file.Id);
        Assert.Equal(1, (await PurgeAsync(file, _clock.GetUtcNow())).Succeeded);
        Assert.False(File.Exists(retainedBlob));
    }

    [SkippableFact]
    public async Task Purge_PartialBlobFailureSurvivesReopen_BlocksRestoreAndRetriesWithFreshReferences()
    {
        await SetUpAsync();
        var root = await FolderAsync("/部分清理");
        var first = await UploadAsync(root.Path, "一.txt", [11]);
        var second = await UploadAsync(root.Path, "二.txt", [12]);
        var firstBlob = await BlobPathAsync(first);
        var secondBlob = await BlobPathAsync(second);
        Assert.True(string.CompareOrdinal(firstBlob, secondBlob) < 0);
        await _files.DeleteToTrashAsync(root.Id);

        // A directory at a regular blob's path makes the second unlink fail even as root.
        File.Move(secondBlob, secondBlob + ".saved");
        Directory.CreateDirectory(secondBlob);
        var failed = await PurgeAsync(root);
        Assert.Equal(1, failed.Failed);
        Assert.False(File.Exists(firstBlob));
        Assert.Empty(await Db.RecycleBinPurgeIntents.ToListAsync());
        ReopenServices();
        var pending = await _store.GetPendingPurgeIdsAsync(_owner, Provider);
        Assert.True(pending.SetEquals([root.ExternalFileId, first.ExternalFileId, second.ExternalFileId]));
        var list = await _recycle.ListAsync(RecycleBinDomains.File, null, null, null, 1, 100);
        Assert.Equal(3, list.Items.Count);
        Assert.All(list.Items, item => Assert.False(item.Restorable));
        var blocked = await Assert.ThrowsAsync<DomainException>(() => _files.RestoreAsync(root.Id, Now));
        Assert.Equal(40901, blocked.ErrorCode);
        await Assert.ThrowsAsync<DomainException>(() => _store.SetTrashedAsync(_owner, Provider, first.ExternalFileId, false));
        Assert.True((await ReloadAsync(first.Id)).IsDeleted);

        Directory.Delete(secondBlob);
        File.Move(secondBlob + ".saved", secondBlob);
        var indexedChild = Db.Set<FileItemEntity>().Where(row => row.Id == second.Id);
        await indexedChild.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DeletedAt, (DateTimeOffset?)Now.AddSeconds(1)));
        Assert.Equal(40901, Assert.Single((await PurgeAsync(root)).Items).ErrorCode);
        Assert.True(File.Exists(secondBlob));
        Assert.Empty(await Db.RecycleBinPurgeIntents.ToListAsync());
        await indexedChild.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DeletedAt, (DateTimeOffset?)Now));
        var newReference = await UploadAsync("/", "继续使用.txt", [12]);
        var retry = await PurgeAsync(root);
        Assert.Equal(1, retry.Succeeded);
        await AssertReceiptsAsync(root, first, second);
        Assert.Empty(await _store.GetPendingPurgeIdsAsync(_owner, Provider));
        Assert.Equal(new byte[] { 12 }, await File.ReadAllBytesAsync(await BlobPathAsync(newReference)));
        Assert.False(await Db.Set<FileItemEntity>().AnyAsync(row => row.IsDeleted));
        Assert.Equal(1, await Db.AuditLogs.CountAsync(row => row.Action == "files.recycle_bin.purge"));
    }

    [SkippableFact]
    public async Task Purge_CommitRollbackKeepsHandles_OnlyMatchingReceiptCanFinishInterruptedCatalogCleanup()
    {
        await SetUpAsync();
        var file = await UploadAsync("/", "提交回滚.txt", [13]);
        var blob = await BlobPathAsync(file);
        await _files.DeleteToTrashAsync(file.Id);
        await _temp!.ExecuteAsync("""
            CREATE FUNCTION reject_file_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'synthetic file purge commit failure';
            END;
            $$;
            CREATE CONSTRAINT TRIGGER reject_file_receipt AFTER INSERT ON recycle_bin_purge_intents
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.domain = 'file')
                EXECUTE FUNCTION reject_file_receipt();
            """);
        Assert.Equal(1, (await PurgeAsync(file)).Failed);
        Assert.False(File.Exists(blob));
        var recoveryEntry = (await CatalogAsync())[file.ExternalFileId];
        Assert.NotNull(recoveryEntry.PendingPurge);
        Assert.True((await ReloadAsync(file.Id)).IsDeleted);
        Assert.Empty(await Db.RecycleBinPurgeIntents.ToListAsync());
        Assert.False(await Db.AuditLogs.AnyAsync(row => row.Action == "files.recycle_bin.purge"));
        await _temp.ExecuteAsync("DROP TRIGGER reject_file_receipt ON recycle_bin_purge_intents");

        ReopenServices();
        await Assert.ThrowsAsync<DomainException>(() => _files.RestoreAsync(file.Id, Now));
        Assert.Equal(1, (await PurgeAsync(file)).Succeeded);
        await AssertReceiptsAsync(file);
        Assert.DoesNotContain(file.ExternalFileId, (await CatalogAsync()).Keys);

        // Reproduce the catalog at the instant after COMMIT but before handle retirement.
        await _store.TransactionAsync(_owner, Provider, entries =>
        {
            entries.Add(file.ExternalFileId, recoveryEntry);
            return Task.FromResult(true);
        }, true, default);
        Assert.Equal(1, (await PurgeAsync(file, Now.AddSeconds(-1))).Failed);
        Assert.Contains(file.ExternalFileId, (await CatalogAsync()).Keys);
        Assert.Equal(1, (await PurgeAsync(file)).Succeeded);
        Assert.DoesNotContain(file.ExternalFileId, (await CatalogAsync()).Keys);
        Assert.Equal(1, await Db.AuditLogs.CountAsync(row => row.Action == "files.recycle_bin.purge"));
    }

    private async Task SetUpAsync()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(QuickNoteAttachmentEntity).Assembly);
        _temp = await TempMigrationDatabase.CreateAsync("q03_file_purge");
        await _temp.MigrateAsync();
        Db.Users.AddRange(
            new UserEntity { Id = _owner, Username = "owner", Email = "owner@example.com", PasswordHash = "hash" },
            new UserEntity { Id = _other, Username = "peer", Email = "peer@example.com", PasswordHash = "hash" });
        await Db.SaveChangesAsync();
        await BuiltinLocalAccount.EnsureAsync(Db, _owner, default);
        ReopenServices();
    }

    private void ReopenServices()
    {
        _harness?.Dispose();
        Db.ChangeTracker.Clear();
        _store = new LocalFileStore(new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "managed")
        })), _clock);
        _grants = new LocalFileGrants(_protection, _store, new HttpContextAccessor(), _clock);
        _harness = new FilesProviderHarness(Db, clock: _clock, extraProvider: new LocalFileProvider(_store, _grants));
        var user = new CurrentUser(_owner);
        var audit = new AuditLogService(Db);
        _files = new FileWriteService(Db, _harness.Sessions, _harness.Providers, user, audit, clock: _clock);
        var noteOptions = Options.Create(new NoteMaterialUploadOptions { StorageRoot = Path.Combine(_root, "notes") });
        var notes = new NativeNoteRecycleService(Db, new NoteMaterialUploadStore(noteOptions, _clock),
            new NoteDerivedStore(noteOptions, _clock), new NoteAsrTaskStore(noteOptions), audit);
        var calendar = new CalendarRecycleBinService(Db, user, new CalendarAuditWriter(audit));
        _recycle = new RecycleBinPurgeService(Db, user, calendar, notes, _files, _store, audit);
    }

    private async Task<FileItemEntity> FolderAsync(string path)
    {
        var result = await _files.CreateFolderAsync(Provider, path);
        return await Db.Set<FileItemEntity>().SingleAsync(row => row.Id == result.ItemId);
    }

    private async Task<FileItemEntity> UploadAsync(string parent, string name, byte[] bytes)
    {
        using var content = new MemoryStream(bytes);
        var result = await _files.UploadAsync(Provider, parent, name, content, "application/octet-stream");
        return await Db.Set<FileItemEntity>().SingleAsync(row => row.Id == result.ItemId);
    }

    private async Task<string> BlobPathAsync(FileItemEntity file)
    {
        var entry = await _store.GetAsync(_owner, Provider, file.ExternalFileId);
        return _store.Binaries.ObjectPath(_owner, ManagedBinaryStore.Files, Provider, entry.BlobKey!);
    }

    private Task<FileItemEntity> ReloadAsync(Guid id) =>
        Db.Set<FileItemEntity>().AsNoTracking().SingleAsync(row => row.Id == id);

    private Task<Dictionary<string, LocalFileEntry>> CatalogAsync() =>
        _store.TransactionAsync(_owner, Provider, Task.FromResult, false, default);

    private Task<RecycleBinBatchReceiptDto> PurgeAsync(FileItemEntity item, DateTimeOffset? expected = null) =>
        _recycle.PurgeAsync(new RecycleBinPurgeRequest(
            [new RecycleBinItemRef(RecycleBinDomains.File, item.Id, expected ?? Now)], Guid.NewGuid()));

    private async Task AssertReceiptsAsync(params FileItemEntity[] items)
    {
        var receipts = await Db.RecycleBinPurgeIntents.AsNoTracking().ToListAsync();
        Assert.Equal(items.Select(row => row.Id).Order(), receipts.Select(row => row.ItemId).Order());
        Assert.All(receipts, receipt =>
        {
            Assert.Equal(_owner, receipt.UserId);
            Assert.Equal(RecycleBinPurgeDomains.File, receipt.Domain);
            Assert.Equal(RecycleBinPurgeGenerations.FromDeletedAt(Now), receipt.Generation);
            Assert.Equal(RecycleBinPurgePhases.Completed, receipt.Phase);
        });
        var audit = await Db.AuditLogs.SingleAsync(row => row.Action == "files.recycle_bin.purge");
        using var metadata = JsonDocument.Parse(audit.MetadataJson);
        Assert.Equal(items.Length.ToString(), metadata.RootElement.GetProperty("metadataRows").GetString());
    }

    private sealed class CurrentUser(Guid owner) : ICurrentUserService
    {
        public Guid? UserId => owner;
        public string? Role => "user";
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _harness?.Dispose();
        if (_temp is not null) await _temp.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
