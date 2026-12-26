using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Pim.Api.DTOs;
using Pim.Api.Services;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Operations;
using Pim.Infrastructure.Storage;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.DTOs;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Abstractions;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;
using Pim.Module.QuickNotes.Entities;
using Pim.UnitTests.Files;
using Xunit;

namespace Pim.UnitTests.Harness.RealDb;

[Trait("DataSource", "RealDb")]
public sealed class LocalFileSyncRecycleRaceRealDbTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-sync-recycle", Guid.NewGuid().ToString("N"));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly LocalFileStore _store;
    private readonly LocalFileProvider _local;

    public LocalFileSyncRecycleRaceRealDbTests()
    {
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(QuickNoteAttachmentEntity).Assembly);
        _store = new LocalFileStore(new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions { Root = _root })));
        var grants = new LocalFileGrants(new EphemeralDataProtectionProvider(), _store, new HttpContextAccessor());
        _local = new LocalFileProvider(_store, grants);
    }

    [SkippableFact]
    public async Task LocalSnapshot_SerializesFolderTrashAndPurge_AndRetiresOldDirectoryHandles()
    {
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_sync_recycle");
        var options = await SeedAsync(temp);
        var account = LocalFileProvider.IdFor(_owner);
        var user = new CurrentUser(_owner);
        var db = temp.Db;
        using var harness = new FilesProviderHarness(db, extraProvider: _local);
        var audit = new AuditLogService(db);
        var files = new FileWriteService(db, harness.Sessions, harness.Providers, user, audit);
        var folder = await files.CreateFolderAsync(account, "/资料");
        var child = await files.UploadAsync(account, folder.Path, "内容.txt", new MemoryStream([1]), "text/plain");
        var trackedFolder = await db.Set<FileItemEntity>().SingleAsync(row => row.Id == folder.ItemId);
        var trackedChild = await db.Set<FileItemEntity>().SingleAsync(row => row.Id == child.ItemId);
        var handles = new[] { trackedFolder.ExternalFileId, trackedChild.ExternalFileId };
        await SyncWithBlockedWritersAsync(temp, options,
            page => Assert.All(handles, handle => Assert.Contains(page.Changes, change => change.ExternalId == handle)),
            () => files.DeleteToTrashAsync(folder.ItemId));

        Assert.True(trackedFolder.IsDeleted && trackedChild.IsDeleted);
        Assert.NotNull(trackedFolder.DeleteGroupId);
        Assert.Equal(trackedFolder.DeleteGroupId, trackedChild.DeleteGroupId);
        var deleted = await db.Set<FileItemEntity>().AsNoTracking().SingleAsync(row => row.Id == folder.ItemId);
        Assert.Equal(trackedFolder.DeleteGroupId, deleted.DeleteGroupId);
        Assert.True(await db.Set<FileItemEntity>().AnyAsync(row => row.Id == child.ItemId && row.IsDeleted
            && row.DeleteGroupId == deleted.DeleteGroupId));

        var recycle = CreateRecycleBin(db, user, audit, files);
        var request = new RecycleBinPurgeRequest(
            [new RecycleBinItemRef(RecycleBinDomains.File, folder.ItemId, deleted.DeletedAt!.Value)], Guid.NewGuid());
        RecycleBinBatchReceiptDto? receipt = null;
        await SyncWithBlockedWritersAsync(temp, options,
            page => Assert.DoesNotContain(page.Changes, change => handles.Contains(change.ExternalId)),
            async () => { receipt = await recycle.PurgeAsync(request); });
        Assert.NotNull(receipt);
        Assert.Equal(1, receipt.Succeeded);
        Assert.Equal(receipt.ReceiptId, (await recycle.PurgeAsync(request)).ReceiptId);
        Assert.Equal(1, await db.AuditLogs.CountAsync(row => row.Action == "files.recycle_bin.purge"));
        Assert.False(await db.Set<FileItemEntity>().AnyAsync(row => handles.Contains(row.ExternalFileId)));
        Assert.False(await _store.TransactionAsync(_owner, account,
            entries => Task.FromResult(handles.Any(entries.ContainsKey)), false, default));
        var missing = await Assert.ThrowsAsync<DomainException>(() => files.RestoreAsync(folder.ItemId, deleted.DeletedAt));
        Assert.Equal(5104, missing.ErrorCode);

        // A resurrected index gets a new primary key. Check the original external handles
        // again after another full crawl, including any erroneously soft-deleted ghosts.
        var replacement = await files.CreateFolderAsync(account, folder.Path);
        await harness.Get<FileTreeSyncEngine>().SyncAsync(account);
        Assert.False(await db.Set<FileItemEntity>().AnyAsync(row => handles.Contains(row.ExternalFileId)));
        var listing = new FileOperationService(db, user, audit);
        var staleFolder = await Assert.ThrowsAsync<DomainException>(() => listing.ListItemsAsync(
            new FileListQuery(folder.Path, ExpectedFolderId: folder.ItemId), providerId: account));
        Assert.Equal(5304, staleFolder.ErrorCode);
        var pageAfterPurge = await listing.ListItemsAsync(new FileListQuery(folder.Path), providerId: account);
        Assert.Equal(replacement.ItemId, pageAfterPurge.FolderId);
        Assert.Empty(pageAfterPurge.Items);
    }

    [SkippableFact]
    public async Task LocalSnapshot_CannotUndoRestoreOrReindexAPurgedNoteAttachment()
    {
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_sync_attachment");
        var options = await SeedAsync(temp);
        var account = LocalFileProvider.IdFor(_owner);
        var db = temp.Db;
        using var harness = new FilesProviderHarness(db, extraProvider: _local);
        var user = new CurrentUser(_owner);
        var audit = new AuditLogService(db);
        var files = new FileWriteService(db, harness.Sessions, harness.Providers, user, audit);
        var recycled = await files.UploadAsync(account, "/", "保留.txt", new MemoryStream([2]), "text/plain");
        await files.DeleteToTrashAsync(recycled.ItemId);
        var original = await db.Set<FileItemEntity>().AsNoTracking().SingleAsync(row => row.Id == recycled.ItemId);
        var recycle = CreateRecycleBin(db, user, audit, files);
        var request = new RecycleBinBatchRequest(
            [new RecycleBinItemRef(RecycleBinDomains.File, original.Id, original.DeletedAt!.Value)], Guid.NewGuid());

        // The attachment is live but has never been indexed. FOR UPDATE cannot lock a missing row.
        await using var attachmentDb = new PimDbContext(options);
        using var attachmentHarness = new FilesProviderHarness(attachmentDb, extraProvider: _local);
        var attachments = new FileAttachmentStore(attachmentDb, attachmentHarness.Sessions,
            syncGate: attachmentHarness.Get<FileProviderSyncGate>());
        var log = new AiRequestLogEntity { UserId = _owner };
        var reference = await attachments.StoreAsync(_owner, $"ai-calls/{log.Id:D}/source.wav",
            new MemoryStream([4, 5]), "audio/wav", 2);
        var audio = await _store.GetAsync(_owner, account, reference.ObjectKey);
        var blob = _store.Binaries.ObjectPath(_owner, ManagedBinaryStore.Files, account, audio.BlobKey!);
        db.AddRange(log, new AiCallAudioEntity
        {
            LogId = log.Id, ObjectKey = audio.Id, ProviderId = account,
            ProviderKey = LocalFileProvider.Key, Sha256 = audio.BlobKey!
        });
        await db.SaveChangesAsync();
        Assert.True(File.Exists(blob));
        Assert.False(await db.Set<FileItemEntity>().AnyAsync(row => row.ExternalFileId == audio.Id));
        RecycleBinBatchReceiptDto? restored = null;
        await SyncWithBlockedWritersAsync(temp, options, page =>
        {
            Assert.Contains(page.Changes, change => change.ExternalId == audio.Id);
            Assert.DoesNotContain(page.Changes, change => change.ExternalId == original.ExternalFileId);
        }, () => attachments.PurgeAsync(_owner, reference, [log.Id]),
            async () => { restored = await recycle.RestoreAsync(request); });

        Assert.NotNull(restored);
        Assert.Equal(1, restored.Succeeded);
        Assert.Equal(restored.ReceiptId, (await recycle.RestoreAsync(request)).ReceiptId);
        Assert.False(File.Exists(blob));
        Assert.False(await _store.TransactionAsync(_owner, account,
            entries => Task.FromResult(entries.ContainsKey(audio.Id)), false, default));
        Assert.False(await db.Set<FileItemEntity>().AnyAsync(row => row.ExternalFileId == audio.Id));
        Assert.False((await db.Set<FileItemEntity>().AsNoTracking().SingleAsync(row => row.Id == recycled.ItemId)).IsDeleted);
        var duplicate = await Assert.ThrowsAsync<DomainException>(() => files.RestoreAsync(recycled.ItemId, original.DeletedAt));
        Assert.Equal(5339, duplicate.ErrorCode);
        await attachments.PurgeAsync(_owner, reference, [log.Id]);
        await harness.Get<FileTreeSyncEngine>().SyncAsync(account);
        Assert.False(await db.Set<FileItemEntity>().AnyAsync(row => row.ExternalFileId == audio.Id));
        Assert.True(await db.Set<FileItemEntity>().AnyAsync(row => row.Id == recycled.ItemId && !row.IsDeleted));
        Assert.Equal(1, await db.AuditLogs.CountAsync(row => row.Action == "files.restore"));
        Assert.Equal("idle", (await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync()).SyncStatus);
    }

    [SkippableFact]
    public async Task LocalTrash_TransactionRetryKeepsOneDeletionGroupAndOneAudit()
    {
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_trash_retry");
        var options = await SeedAsync(temp);
        var account = LocalFileProvider.IdFor(_owner);
        await using var db = new FaultingContext(options);
        using var harness = new FilesProviderHarness(db, extraProvider: _local);
        var files = new FileWriteService(db, harness.Sessions, harness.Providers,
            new CurrentUser(_owner), new AuditLogService(db));
        var folder = await files.CreateFolderAsync(account, "/重试");
        var child = await files.UploadAsync(account, folder.Path, "内容.txt", new MemoryStream([1]), "text/plain");
        Guid? firstGroup = null;
        db.AfterIndexSave = () =>
        {
            firstGroup = db.Set<FileItemEntity>().Local.Single(row => row.Id == folder.ItemId).DeleteGroupId;
            throw new PostgresException("synthetic deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
        };

        await files.DeleteToTrashAsync(folder.ItemId);
        Assert.NotNull(firstGroup);
        var group = await temp.Db.Set<FileItemEntity>().AsNoTracking()
            .Where(row => row.Id == folder.ItemId || row.Id == child.ItemId).ToListAsync();
        Assert.Equal(2, group.Count);
        Assert.All(group, row =>
        {
            Assert.True(row.IsDeleted, $"File item {row.Id} ({row.Name}) remained active after retry");
            Assert.Equal(firstGroup, row.DeleteGroupId);
        });
        Assert.Equal(1, await temp.Db.AuditLogs.CountAsync(row => row.Action == "files.delete_to_trash"));
    }

    [SkippableFact]
    public async Task LocalRetry_RereadsTheCatalog_AndErrorReportingNeverFlushesFailedUpserts()
    {
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_sync_retry");
        var options = await SeedAsync(temp);
        var account = LocalFileProvider.IdFor(_owner);
        var file = await _store.CreateAsync(_owner, account, LocalFileStore.RootId, "/", "原名.txt",
            false, new MemoryStream([1]), "text/plain", 1);
        await using var db = new FaultingContext(options);
        using var harness = new FilesProviderHarness(db, extraProvider: _local);
        var engine = harness.Get<FileTreeSyncEngine>();
        db.BeforeIndexSave = async () =>
        {
            await _store.MoveAsync(_owner, account, file.Id, "新名.txt", null);
            throw new PostgresException("synthetic deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
        };
        var result = await engine.SyncAsync(account);
        Assert.Equal(2, result.ItemsApplied);
        Assert.Equal("/新名.txt", (await temp.Db.Set<FileItemEntity>().AsNoTracking()
            .SingleAsync(row => row.ExternalFileId == file.Id)).Path);
        var synced = await temp.Db.Set<FileProviderEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("idle", synced.SyncStatus);
        Assert.Equal(2, synced.SyncedItemCount);
        Assert.NotNull(synced.LastSyncAt);

        var pending = await _store.CreateAsync(_owner, account, LocalFileStore.RootId, "/", "下次同步.txt",
            false, new MemoryStream([2]), "text/plain", 1);
        db.BeforeIndexSave = () => throw new InvalidOperationException("synthetic index failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SyncAsync(account));
        Assert.False(await temp.Db.Set<FileItemEntity>().AnyAsync(row => row.ExternalFileId == pending.Id));
        var failed = await temp.Db.Set<FileProviderEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("error", failed.SyncStatus);
        Assert.Equal("synthetic index failure", failed.LastError);
        Assert.Equal(synced.LastSyncAt, failed.LastSyncAt);

        // A later failure must roll back even the page already flushed by SaveChanges.
        db.AfterIndexSave = () => throw new InvalidOperationException("synthetic post-save failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SyncAsync(account));
        Assert.False(await temp.Db.Set<FileItemEntity>().AnyAsync(row => row.ExternalFileId == pending.Id));
        Assert.Equal("synthetic post-save failure", (await temp.Db.Set<FileProviderEntity>().AsNoTracking().SingleAsync()).LastError);
        await engine.SyncAsync(account);
        Assert.True(await temp.Db.Set<FileItemEntity>().AnyAsync(row => row.ExternalFileId == pending.Id));
        Assert.Null((await temp.Db.Set<FileProviderEntity>().AsNoTracking().SingleAsync()).LastError);
    }

    private RecycleBinPurgeService CreateRecycleBin(PimDbContext db, CurrentUser user, AuditLogService audit, FileWriteService files)
    {
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = Path.Combine(_root, "notes") });
        var materials = new NoteMaterialUploadStore(options);
        var notes = new NativeNoteRecycleService(db, materials, new NoteDerivedStore(options, materials: materials),
            new NoteAsrTaskStore(options, materials), audit);
        var calendar = new CalendarRecycleBinService(db, user, new CalendarAuditWriter(audit));
        return new RecycleBinPurgeService(db, user, calendar, notes, files, _store, audit);
    }

    private async Task<DbContextOptions<PimDbContext>> SeedAsync(TempMigrationDatabase temp)
    {
        await temp.MigrateAsync();
        temp.Db.Users.Add(new UserEntity { Id = _owner, Username = "owner", Email = "owner@example.com", PasswordHash = "hash" });
        await temp.Db.SaveChangesAsync();
        await BuiltinLocalAccount.EnsureAsync(temp.Db, _owner, default);
        return new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(temp.ConnectionString, postgres => postgres.EnableRetryOnFailure(3)).Options;
    }

    private async Task SyncWithBlockedWritersAsync(TempMigrationDatabase temp, DbContextOptions<PimDbContext> options,
        Action<FileChangePage> checkSnapshot, params Func<Task>[] writers)
    {
        // A second worker has its own in-process gate. Pause after the real local
        // provider has released files.lock and before the engine applies the page.
        var account = LocalFileProvider.IdFor(_owner);
        await using var syncDb = new PimDbContext(options);
        var paused = new PausedLocalProvider(_local);
        using var harness = new FilesProviderHarness(syncDb, extraProvider: paused);
        var sync = harness.Get<FileTreeSyncEngine>().SyncAsync(account);
        var pending = new List<Task> { sync };
        try
        {
            var page = await paused.Snapshot.Task.WaitAsync(TimeSpan.FromSeconds(15));
            checkSnapshot(page);
            Assert.Equal("syncing", (await temp.Db.Set<FileProviderEntity>().AsNoTracking().SingleAsync()).SyncStatus);
            foreach (var writer in writers) pending.Add(writer());
            await WaitForWaitersAsync(temp.ConnectionString, FileRecycleLock.KeyFor(_owner, account), writers.Length);
            // None of the blocked writers may hold files.lock while waiting on PostgreSQL.
            var catalog = await _store.ListAsync(_owner, account);
            Assert.Equal(page.Changes.Select(change => change.ExternalId).Order(), catalog.Select(item => item.Id).Order());
        }
        finally
        {
            paused.Resume.TrySetResult();
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30));
        }

        var result = await sync;
        Assert.True(result.FullRecrawl);
        Assert.Equal(1, result.PagesProcessed);
        Assert.Equal("idle", (await temp.Db.Set<FileProviderEntity>().AsNoTracking().SingleAsync()).SyncStatus);
    }

    private static async Task WaitForWaitersAsync(string connectionString, long key, int expected)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND classid::bigint = @high AND objid::bigint = @low
            """, connection);
        command.Parameters.AddWithValue("high", (long)((ulong)key >> 32));
        command.Parameters.AddWithValue("low", (long)((ulong)key & 0xFFFFFFFFUL));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) >= expected) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Expected {expected} operations waiting on the local recycle lock");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class CurrentUser(Guid owner) : ICurrentUserService
    {
        public Guid? UserId => owner;
        public string? Role => "user";
    }

    private sealed class FaultingContext(DbContextOptions<PimDbContext> options) : PimDbContext(options)
    {
        public Func<Task>? BeforeIndexSave { get; set; }
        public Action? AfterIndexSave { get; set; }

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!ChangeTracker.Entries<FileItemEntity>().Any(e => e.State is EntityState.Added or EntityState.Modified))
                return await base.SaveChangesAsync(cancellationToken);

            if (BeforeIndexSave is { } inject)
            {
                BeforeIndexSave = null;
                await inject();
            }
            var count = await base.SaveChangesAsync(cancellationToken);
            var after = AfterIndexSave;
            AfterIndexSave = null;
            after?.Invoke();
            return count;
        }
    }

    private sealed class PausedLocalProvider(LocalFileProvider local) : IFileProvider
    {
        public TaskCompletionSource<FileChangePage> Snapshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProviderKey => local.ProviderKey;
        public FileProviderAuthorizationMode AuthorizationMode => local.AuthorizationMode;
        public bool SupportsIncrementalSync => local.SupportsIncrementalSync;
        public bool SupportsSharing => local.SupportsSharing;
        public IStorageUsageProvider? CreateStorageReader(FileProviderContext context) =>
            local.CreateStorageReader(context);

        public async Task<IFileProviderSession> OpenSessionAsync(FileProviderContext context, CancellationToken ct = default)
            => new Session(await local.OpenSessionAsync(context, ct), this);

        private sealed class Session(IFileProviderSession inner, PausedLocalProvider gate)
            : IFileProviderSession, IIncrementalChangeSource
        {
            public FileProviderAccount Account => inner.Account;
            public IFileContentReader Content => inner.Content;
            public IFileItemWriter Writer => inner.Writer;
            public IFileShareManager? Shares => inner.Shares;
            public IIncrementalChangeSource Changes => this;

            public async Task<FileChangePage> GetChangesPageAsync(string? cursor, CancellationToken ct = default)
            {
                var page = await inner.Changes!.GetChangesPageAsync(cursor, ct);
                gate.Snapshot.TrySetResult(page);
                await gate.Resume.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                return page;
            }
        }
    }
}
