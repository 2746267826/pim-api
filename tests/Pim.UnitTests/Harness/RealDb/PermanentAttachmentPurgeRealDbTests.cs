using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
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
public sealed class PermanentAttachmentPurgeRealDbTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-ai-purge-db", Guid.NewGuid().ToString("N"));

    [SkippableFact]
    public async Task Purge_RollbackPreservesCheckpointAndOriginalIndex_ThenRetryDeletesOnlyThatIndex()
    {
        RealDbTestConnection.SkipIfUnavailable();
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(QuickNoteAttachmentEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("q03_ai_purge");
        await temp.MigrateAsync();
        var db = temp.Db;
        var owner = Guid.NewGuid();
        db.Users.Add(new UserEntity { Id = owner, Username = "owner", Email = "owner@example.com", PasswordHash = "hash" });
        await db.SaveChangesAsync();

        var account = LocalFileProvider.IdFor(owner);
        var files = new LocalFileStore(new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions { Root = _root })));
        var grants = new LocalFileGrants(new EphemeralDataProtectionProvider(), files, new HttpContextAccessor());
        using var harness = new FilesProviderHarness(db, extraProvider: new LocalFileProvider(files, grants));
        var attachments = new FileAttachmentStore(db, harness.Sessions, syncGate: harness.Get<FileProviderSyncGate>());
        var log = new AiRequestLogEntity { UserId = owner };
        var key = $"ai-calls/{log.Id:D}/source.wav";
        var reference = await attachments.StoreAsync(owner, key, new MemoryStream([4, 5]), "audio/wav", 2);
        var entry = await files.GetAsync(owner, account, reference.ObjectKey);
        var path = files.Binaries.ObjectPath(owner, ManagedBinaryStore.Files, account, entry.BlobKey!);
        var item = new FileItemEntity
        {
            ProviderId = account, ExternalFileId = entry.Id, ParentExternalFileId = entry.ParentId,
            Name = entry.Name, Path = FileAttachmentStore.AttachmentPath(key), Etag = entry.Etag
        };
        var audio = new AiCallAudioEntity
        {
            LogId = log.Id, ObjectKey = entry.Id, ProviderId = account, ProviderKey = "local", Sha256 = entry.BlobKey!
        };
        db.AddRange(item, log, audio);
        await db.SaveChangesAsync();
        var version = new FileVersionEntity { FileItemId = item.Id, ExternalVersionId = "v2", IsCurrent = true };
        db.AddRange(version, new FileVersionEntity { FileItemId = item.Id, ExternalVersionId = "v1" });
        await db.SaveChangesAsync();
        item.CurrentVersionId = version.Id;
        db.AddRange(new FileIndexJobEntity { FileItemId = item.Id, VersionId = version.Id },
            new FileChunkEntity { FileItemId = item.Id, VersionId = version.Id, Text = "历史索引" },
            new FileTextSnapshotEntity
            {
                UserId = owner, ProviderId = account, ItemId = item.Id, ExternalFileId = entry.Id,
                Name = item.Name, Path = item.Path, Content = "快照"
            });
        var evt = new EventEntity
        {
            Calendar = new CalendarEntity { UserId = owner, Name = "归档", DeletedAt = DateTimeOffset.UtcNow },
            Uid = "recycled-event", Title = "会议", DtStart = DateTimeOffset.UtcNow, DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            DeletedAt = DateTimeOffset.UtcNow,
            AttachmentReferencesJson = EventFieldCodec.SerializeAttachments(
                [new EventAttachmentReferenceDto("pimFile", item.Id.ToString("D"), item.Name)])
        };
        db.Add(evt);
        await db.SaveChangesAsync();

        Task PurgeAsync() => ((IPermanentFileAttachmentStore)attachments).PurgeAsync(owner, reference, [log.Id]);
        await PurgeAsync();
        Assert.True(File.Exists(path));
        Assert.Empty(await files.GetPendingPurgeIdsAsync(owner, account));
        db.Remove(evt);
        await db.SaveChangesAsync();

        await temp.ExecuteAsync("""
            CREATE FUNCTION fail_attachment_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'synthetic private database detail';
            END;
            $$;
            CREATE CONSTRAINT TRIGGER fail_attachment_commit AFTER DELETE ON file_items
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION fail_attachment_commit();
            """);
        var failure = await Assert.ThrowsAsync<DomainException>(() => PurgeAsync());
        Assert.Equal(50301, failure.ErrorCode);
        Assert.DoesNotContain("synthetic", failure.Message);
        Assert.False(File.Exists(path));
        Assert.Contains(entry.Id, await files.GetPendingPurgeIdsAsync(owner, account));
        await Assert.ThrowsAsync<DomainException>(() => files.SetTrashedAsync(owner, account, entry.Id, false));
        Assert.Equal(version.Id, (await db.Set<FileItemEntity>().AsNoTracking().SingleAsync(row => row.Id == item.Id)).CurrentVersionId);
        Assert.Equal(2, await db.Set<FileVersionEntity>().CountAsync(row => row.FileItemId == item.Id));
        Assert.Equal(entry.Id, (await db.AiCallAudio.AsNoTracking().SingleAsync()).ObjectKey);

        await temp.ExecuteAsync("DROP TRIGGER fail_attachment_commit ON file_items");
        var replacement = await attachments.StoreAsync(owner, key, new MemoryStream([8]), "audio/wav", 1);
        var replacementIndex = new FileItemEntity
        {
            ProviderId = account, ExternalFileId = replacement.ObjectKey, Name = item.Name, Path = item.Path
        };
        db.Add(replacementIndex);
        await db.SaveChangesAsync();
        await PurgeAsync();
        await PurgeAsync();

        Assert.Empty(await files.GetPendingPurgeIdsAsync(owner, account));
        Assert.False(await db.Set<FileItemEntity>().AnyAsync(row => row.Id == item.Id));
        Assert.False(await db.Set<FileVersionEntity>().AnyAsync(row => row.FileItemId == item.Id));
        Assert.False(await db.Set<FileIndexJobEntity>().AnyAsync(row => row.FileItemId == item.Id));
        Assert.False(await db.Set<FileChunkEntity>().AnyAsync(row => row.FileItemId == item.Id));
        Assert.False(await db.Set<FileTextSnapshotEntity>().AnyAsync(row => row.ItemId == item.Id));
        Assert.True(await db.Set<FileItemEntity>().AnyAsync(row => row.Id == replacementIndex.Id));
        await using var content = await attachments.OpenReadAsync(owner, replacement);
        Assert.Equal(8, content.ReadByte());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
