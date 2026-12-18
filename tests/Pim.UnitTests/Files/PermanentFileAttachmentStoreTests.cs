using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Storage;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;
using Pim.Module.QuickNotes.Entities;
using Xunit;

namespace Pim.UnitTests.Files;

public sealed class PermanentFileAttachmentStoreTests : IDisposable
{
    private readonly Guid _owner = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-ai-purge", Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly PimDbContext _db;
    private readonly IFileAttachmentStore _attachments;
    private readonly IPermanentFileAttachmentStore _purger;
    private readonly LocalFileStore _local;
    private readonly FakeOneDriveGraphClient _graph = new();
    private Guid Account => LocalFileProvider.IdFor(_owner);

    public PermanentFileAttachmentStoreTests()
    {
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        PimDbContext.RegisterModuleAssembly(typeof(QuickNoteAttachmentEntity).Assembly);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ManagedStorage:Root"] = _root
        }).Build();
        var services = new ServiceCollection();
        new FilesModule().RegisterServices(services, config);
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddHttpContextAccessor();
        services.AddSingleton<ISecretProtector>(new HarnessSecretProtector());
        services.AddSingleton<IOneDriveGraphClient>(_graph);
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new StubHttpHandler
        {
            Responder = _ => throw new InvalidOperationException("Unexpected provider request")
        }));
        services.AddDbContext<PimDbContext>(options => options.UseInMemoryDatabase($"ai-purge-{_owner:N}"));
        _services = services.BuildServiceProvider();
        _db = _services.GetRequiredService<PimDbContext>();
        _local = _services.GetRequiredService<LocalFileStore>();
        _attachments = _services.GetRequiredService<IFileAttachmentStore>();
        _purger = Assert.IsAssignableFrom<IPermanentFileAttachmentStore>(_attachments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purge_RemovesOnlyOriginalHandleAndBytes_AcrossRetriesAndPathReuse(bool audio)
    {
        var target = await SaveAsync(audio);
        await _attachments.DeleteAsync(_owner, target.Reference);
        var replacement = await _attachments.StoreAsync(_owner, target.Key, new MemoryStream([7]), "image/png", 1);
        var otherAccount = await BuiltinLocalAccount.EnsureAsync(_db, Guid.NewGuid(), default);
        var other = new FileItemEntity { ProviderId = otherAccount.Id, ExternalFileId = target.Reference.ObjectKey };
        var otherLog = new AiRequestLogEntity { UserId = otherAccount.UserId };
        _db.AddRange(other, otherLog, new AiCallImageEntity
        {
            LogId = otherLog.Id, ObjectKey = target.Reference.ObjectKey, ProviderId = Account, ProviderKey = "local"
        });
        await _db.SaveChangesAsync();
        var unsaved = _db.AiRequestLogs.Add(new AiRequestLogEntity { UserId = _owner });

        await PurgeAsync(target);
        await PurgeAsync(target);

        Assert.False(File.Exists(target.BlobPath));
        Assert.DoesNotContain(target.Reference.ObjectKey, (await CatalogAsync()).Keys);
        await using var content = await _attachments.OpenReadAsync(_owner, replacement);
        Assert.Equal(7, content.ReadByte());
        Assert.True(await _db.Set<FileItemEntity>().AnyAsync(item => item.Id == other.Id));
        Assert.Equal(EntityState.Added, unsaved.State);
        Assert.False(await _db.AiRequestLogs.AnyAsync(log => log.Id == unsaved.Entity.Id));
    }

    [Fact]
    public async Task Purge_RequiresTheOwnersLogAndExcludesAnInFlightSync()
    {
        var target = await SaveAsync();
        await Assert.ThrowsAsync<DomainException>(() => _purger.PurgeAsync(Guid.NewGuid(), target.Reference, [target.LogId]));
        await Assert.ThrowsAsync<DomainException>(() => _purger.PurgeAsync(_owner, target.Reference, [Guid.NewGuid()]));
        var gate = _services.GetRequiredService<FileProviderSyncGate>();
        Assert.True(gate.TryEnter(Account));
        try
        {
            var busy = await Assert.ThrowsAsync<DomainException>(() => PurgeAsync(target));
            Assert.Equal(5335, busy.ErrorCode);
            Assert.False(gate.TryEnter(Account));
            Assert.True(File.Exists(target.BlobPath));
        }
        finally { gate.Exit(Account); }

        await PurgeAsync(target);
        Assert.False(File.Exists(target.BlobPath));
    }

    [Fact]
    public async Task Purge_PreservesOtherAiHandlesUntilOnlyLogsInThisPurgeRemain()
    {
        var target = await SaveAsync();
        var retained = new AiRequestLogEntity { UserId = _owner };
        var audio = new AiCallAudioEntity { LogId = retained.Id, ObjectKey = target.Reference.ObjectKey, ProviderKey = "LOCAL" };
        _db.AddRange(retained, audio);
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        Assert.True(File.Exists(target.BlobPath));
        Assert.False((await CatalogAsync())[target.Reference.ObjectKey].Trashed);

        audio.ProviderId = Account;
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        Assert.True(File.Exists(target.BlobPath));
        await _purger.PurgeAsync(_owner, target.Reference, [target.LogId, retained.Id]);
        Assert.False(File.Exists(target.BlobPath));
    }

    [Fact]
    public async Task Purge_ProtectsReadersOfDisconnectedBindings_ButKeepsConnectedAccountsDistinct()
    {
        var target = await SaveAsync();
        var retained = new AiRequestLogEntity { UserId = _owner };
        var old = new AiCallAudioEntity
        {
            LogId = retained.Id, ObjectKey = target.Reference.ObjectKey, ProviderKey = "LOCAL", ProviderId = Guid.NewGuid()
        };
        _db.AddRange(retained, old);
        await _db.SaveChangesAsync();

        await PurgeAsync(target);
        await using (var stream = await _attachments.OpenReadAsync(_owner, new(old.ObjectKey!, old.ProviderKey!, old.ProviderId)))
            Assert.Equal(1, stream.ReadByte());

        var other = new FileProviderEntity { UserId = _owner, Provider = "google", Status = "connected" };
        _db.Add(other);
        old.ProviderId = other.Id;
        old.ProviderKey = other.Provider;
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        Assert.False(File.Exists(target.BlobPath));
        Assert.Equal(other.Id, (await _db.AiCallAudio.AsNoTracking().SingleAsync()).ProviderId);
    }

    [Fact]
    public async Task Purge_ProtectsQuickNoteAndRecycledCalendarReferences_ByOwnerAndIndexId()
    {
        var target = await SaveAsync(audio: true);
        var index = new FileItemEntity { ProviderId = Account, ExternalFileId = target.Reference.ObjectKey };
        var quick = new QuickNoteAttachmentEntity
        {
            UserId = _owner, StorageProvider = "LOCAL", ObjectKey = target.Reference.ObjectKey
        };
        _db.AddRange(index, quick);
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        Assert.True(File.Exists(target.BlobPath));

        quick.DeletedAt = DateTimeOffset.UtcNow;
        var evt = new EventEntity
        {
            Calendar = new CalendarEntity { UserId = _owner, DeletedAt = DateTimeOffset.UtcNow },
            DeletedAt = DateTimeOffset.UtcNow,
            AttachmentReferencesJson = EventFieldCodec.SerializeAttachments(
                [new EventAttachmentReferenceDto("PIMFILE", index.Id.ToString("N"), "录音")])
        };
        _db.Add(evt);
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        Assert.True(await _db.Set<FileItemEntity>().AnyAsync(row => row.Id == index.Id));
        Assert.True(File.Exists(target.BlobPath));

        _db.Add(new EventEntity
        {
            Calendar = new CalendarEntity { UserId = Guid.NewGuid() },
            AttachmentReferencesJson = evt.AttachmentReferencesJson
        });
        evt.AttachmentReferencesJson = EventFieldCodec.SerializeAttachments(
            [new EventAttachmentReferenceDto("outlook", index.Id.ToString("D"), "同名附件")]);
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        Assert.False(File.Exists(target.BlobPath));
        Assert.False(await _db.Set<FileItemEntity>().AnyAsync(row => row.Id == index.Id));
    }

    [Fact]
    public async Task Purge_RemovesOnlyTheAttachmentEntry_WhenRecoverableFileUsesSameBlob()
    {
        var target = await SaveAsync();
        var retained = await _local.CreateAsync(_owner, Account, "root", "/", "保留.png", false,
            new MemoryStream([1, 2]), "image/png", 2);
        await _local.SetTrashedAsync(_owner, Account, retained.Id, true);
        await PurgeAsync(target);
        await PurgeAsync(target);

        Assert.DoesNotContain(target.Reference.ObjectKey, (await CatalogAsync()).Keys);
        await _local.SetTrashedAsync(_owner, Account, retained.Id, false);
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(target.BlobPath));
    }

    [Fact]
    public async Task Purge_OverlappingCatalogCheckpoints_ReclaimTheLastCopyOnlyOnFinalRetirement()
    {
        var image = await SaveAsync();
        var audio = await SaveAsync(audio: true);
        Assert.Equal(image.BlobPath, audio.BlobPath);
        var entry = await _local.GetAsync(_owner, Account, image.Reference.ObjectKey);
        var stamp = await _local.StageAttachmentPurgeAsync(_owner, Account, entry.Id,
            _ => Task.FromResult<LocalAttachmentEvidence?>(new(entry.BlobKey, false)), validateOnly: false, default);

        await PurgeAsync(audio);
        Assert.True(File.Exists(image.BlobPath));
        await _local.CompleteAttachmentPurgeAsync(_owner, Account, entry.Id, Assert.IsType<LocalFilePurgeStamp>(stamp), default);
        Assert.False(File.Exists(image.BlobPath));
        await PurgeAsync(image);
        Assert.Empty(await _local.GetPendingPurgeIdsAsync(_owner, Account));
    }

    [Fact]
    public async Task Purge_ProtectsSealedUploadBeforePublication()
    {
        var target = await SaveAsync();
        var grants = _services.GetRequiredService<LocalFileGrants>();
        var session = await grants.BeginUploadAsync(_owner, Account, new("root", "/"), "待上传.png", default);
        var id = Guid.Parse(session.UploadUrl.Split('?')[0].Split('/')[^1]);
        var grant = grants.UploadTicket(id, Uri.UnescapeDataString(session.UploadUrl.Split("ticket=")[1]));
        var blocker = await _local.CreateAsync(_owner, Account, "root", "/", "待上传.png", false,
            new MemoryStream([3]), "image/png", 1);
        await Assert.ThrowsAsync<DomainException>(() => grants.UploadAsync(grant,
            "bytes 0-1/2", new MemoryStream([1, 2]), default));
        Assert.False(File.Exists(_local.Binaries.ObjectPath(_owner, ManagedBinaryStore.Uploads, id, ManagedBinaryStore.UploadKey)));

        await PurgeAsync(target);
        Assert.DoesNotContain(target.Reference.ObjectKey, (await CatalogAsync()).Keys);
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(target.BlobPath));
        await _local.MoveAsync(_owner, Account, blocker.Id, "占位.png", null);
        var published = await grants.UploadAsync(grant, "bytes 0-1/2", new MemoryStream([1, 2]), default);
        Assert.NotNull(published.Id);
    }

    [Fact]
    public async Task Purge_BlocksContentReplacementAndMissingCatalogWithExclusiveBytes()
    {
        var target = await SaveAsync();
        var updated = await _local.ReplaceAsync(_owner, Account, target.Reference.ObjectKey,
            new MemoryStream([9]), "image/png", 1);
        var changed = await Assert.ThrowsAsync<DomainException>(() => PurgeAsync(target));
        Assert.Contains("内容已变化", changed.Message);
        Assert.Equal(updated, await _local.GetAsync(_owner, Account, target.Reference.ObjectKey));
        await _local.TransactionAsync(_owner, Account, entries => Task.FromResult(entries.Remove(updated.Id)), true, default);
        var missing = await Assert.ThrowsAsync<DomainException>(() => PurgeAsync(target));
        Assert.Contains("缺少", missing.Message);
        Assert.True(File.Exists(target.BlobPath));
    }

    [Fact]
    public async Task Purge_RequiresAContentDigestBeforeMakingAnIrreversibleChange()
    {
        var target = await SaveAsync();
        var image = await _db.AiCallImages.SingleAsync();
        var hash = image.Sha256;
        image.Sha256 = "";
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainException>(() => PurgeAsync(target));
        Assert.Contains("摘要", error.Message);
        Assert.True(File.Exists(target.BlobPath));
        Assert.False((await CatalogAsync())[target.Reference.ObjectKey].Trashed);

        image.Sha256 = hash;
        await _db.SaveChangesAsync();
        await PurgeAsync(target);
        await PurgeAsync(target);
        Assert.False(File.Exists(target.BlobPath));
    }

    [Fact]
    public async Task Purge_UnlinkFailureLeavesTheHandleFencedAndRetryableWithoutDisclosingThePath()
    {
        var target = await SaveAsync(audio: true);
        var backup = target.BlobPath + ".bak";
        File.Move(target.BlobPath, backup);
        Directory.CreateDirectory(target.BlobPath);

        var failure = await Assert.ThrowsAsync<DomainException>(() => PurgeAsync(target));
        Assert.Equal(50301, failure.ErrorCode);
        Assert.DoesNotContain(_root, failure.Message);
        Assert.DoesNotContain(target.Reference.ObjectKey, failure.Message);
        Assert.Contains(target.Reference.ObjectKey, await _local.GetPendingPurgeIdsAsync(_owner, Account));
        Assert.Equal(target.Reference.ObjectKey, (await _db.AiCallAudio.AsNoTracking().SingleAsync()).ObjectKey);

        Directory.Delete(target.BlobPath);
        File.Move(backup, target.BlobPath);
        await PurgeAsync(target);
        Assert.False(File.Exists(target.BlobPath));
        Assert.DoesNotContain(target.Reference.ObjectKey, (await CatalogAsync()).Keys);
    }

    [Theory]
    [InlineData("onedrive", "OneDrive")]
    [InlineData("google", "Google Drive")]
    public async Task Purge_RequiresExactConnectedSourceAndPermanentProof(string key, string label)
    {
        var original = new FileProviderEntity { UserId = _owner, Provider = key, Status = "expired" };
        var fallback = new FileProviderEntity { UserId = _owner, Provider = key, Status = "connected", IsDefault = true };
        var log = new AiRequestLogEntity { UserId = _owner };
        var attachment = new AiCallImageEntity
        {
            LogId = log.Id, ProviderId = original.Id, ProviderKey = key, ObjectKey = "sensitive-handle"
        };
        _db.AddRange(original, fallback, log, attachment);
        await _db.SaveChangesAsync();
        var reference = new FileAttachmentRef(attachment.ObjectKey!, key, original.Id);
        Task Purge(FileAttachmentRef handle) => _purger.PurgeAsync(_owner, handle, [log.Id]);

        var offline = await Assert.ThrowsAsync<DomainException>(() => Purge(reference));
        Assert.Contains("重新连接", offline.Message);
        await Assert.ThrowsAsync<DomainException>(() => Purge(reference with { ProviderId = null }));
        await Assert.ThrowsAsync<DomainException>(() => Purge(reference with { ProviderId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<DomainException>(() => Purge(reference with { ProviderId = fallback.Id }));
        original.Status = "connected";
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainException>(() => Purge(reference with { ProviderKey = "local" }));
        var pending = await Assert.ThrowsAsync<DomainException>(() => Purge(reference));
        Assert.Contains(label, pending.Message);
        Assert.Contains("永久清理回执", pending.Message);
        Assert.DoesNotContain(reference.ObjectKey, pending.Message);
        Assert.DoesNotContain(original.Id.ToString(), pending.Message);

        var otherLog = new AiRequestLogEntity { UserId = _owner };
        var trashedIndex = new FileItemEntity
        {
            ProviderId = original.Id, ExternalFileId = reference.ObjectKey, IsDeleted = true, DeletedAt = DateTimeOffset.UtcNow
        };
        _db.AddRange(trashedIndex, otherLog, new AiCallAudioEntity
        {
            LogId = otherLog.Id, ObjectKey = reference.ObjectKey, ProviderKey = key, ProviderId = fallback.Id
        });
        await _db.SaveChangesAsync();
        var trashed = await Assert.ThrowsAsync<DomainException>(() => Purge(reference));
        Assert.Equal(pending.Message, trashed.Message);
        Assert.True(await _db.Set<FileItemEntity>().AnyAsync(row => row.Id == trashedIndex.Id));
        Assert.Empty(_graph.DeleteCalls);
        Assert.Equal(reference.ObjectKey, (await _db.AiCallImages.AsNoTracking().SingleAsync()).ObjectKey);
    }

    private sealed record Attachment(Guid LogId, string Key, FileAttachmentRef Reference, string BlobPath);

    private async Task<Attachment> SaveAsync(bool audio = false)
    {
        var log = new AiRequestLogEntity { UserId = _owner };
        var key = $"ai-calls/{log.Id:D}/" + (audio ? "input.wav" : "input.png");
        var reference = await _attachments.StoreAsync(_owner, key, new MemoryStream([1, 2]),
            audio ? "audio/wav" : "image/png", 2);
        var file = await _local.GetAsync(_owner, Account, reference.ObjectKey);
        _db.Add(log);
        if (audio)
            _db.AiCallAudio.Add(new AiCallAudioEntity
            {
                LogId = log.Id, ProviderId = Account, ProviderKey = "local", ObjectKey = file.Id, Sha256 = file.BlobKey!
            });
        else
            _db.AiCallImages.Add(new AiCallImageEntity
            {
                LogId = log.Id, ProviderId = Account, ProviderKey = "local", ObjectKey = file.Id, Sha256 = file.BlobKey!
            });
        await _db.SaveChangesAsync();
        return new Attachment(log.Id, key, reference,
            _local.Binaries.ObjectPath(_owner, ManagedBinaryStore.Files, Account, file.BlobKey!));
    }

    private Task PurgeAsync(Attachment target) => _purger.PurgeAsync(_owner, target.Reference, [target.LogId]);

    private Task<Dictionary<string, LocalFileEntry>> CatalogAsync() =>
        _local.TransactionAsync(_owner, Account, entries => Task.FromResult(entries), false, default);

    public void Dispose()
    {
        _services.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
