using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.Providers.Local;
using Xunit;

namespace Pim.UnitTests.Files;

public sealed class LocalFilePurgeCheckpointTests : IDisposable
{
    private readonly Guid _owner = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-purge-lock", Guid.NewGuid().ToString("N"));
    private readonly LocalFileStore _store;
    private Guid Provider => LocalFileProvider.IdFor(_owner);

    public LocalFilePurgeCheckpointTests()
    {
        _store = new LocalFileStore(new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions { Root = _root })));
    }

    [Fact]
    public async Task CatalogLockFailure_CannotConsumeStagedUploadBeforeSharedBlobIsPurged()
    {
        var old = await _store.CreateAsync(_owner, Provider, "root", "/", "旧文件.bin", false,
            new MemoryStream([1, 2]), "application/octet-stream", 2);
        await _store.SetTrashedAsync(_owner, Provider, old.Id, true);
        var grants = new LocalFileGrants(new EphemeralDataProtectionProvider(), _store, new HttpContextAccessor());
        var session = await grants.BeginUploadAsync(_owner, Provider, new("root", "/"), "新文件.bin", default);
        var uploadId = Guid.Parse(session.UploadUrl.Split('?')[0].Split('/')[^1]);
        var grant = grants.UploadTicket(uploadId, Uri.UnescapeDataString(session.UploadUrl.Split("ticket=")[1]));
        var staged = _store.Binaries.ObjectPath(_owner, ManagedBinaryStore.Uploads, uploadId, ManagedBinaryStore.UploadKey);
        var shared = _store.Binaries.ObjectPath(_owner, ManagedBinaryStore.Files, Provider, old.BlobKey!);

        // Fail entry into files.lock while binary.lock is still available. Sealing
        // outside files.lock would already have deduplicated away the staged copy.
        var catalogLock = Path.Combine(_store.Binaries.AccountDirectory(_owner), "files.lock");
        File.Delete(catalogLock);
        Directory.CreateDirectory(catalogLock);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            grants.UploadAsync(grant, "bytes 0-1/2", new MemoryStream([1, 2]), default));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(staged));
        Directory.Delete(catalogLock);

        await _store.PurgeTrashedAsync(_owner, Provider, old.Id, (keys, ct) =>
            _store.Binaries.DeleteAsync(_owner, ManagedBinaryStore.Files, Provider, Assert.Single(keys), ct));
        Assert.False(File.Exists(shared));
        var published = await grants.UploadAsync(grant, "bytes 0-1/2", new MemoryStream([1, 2]), default);
        Assert.NotNull(published.Id);
        Assert.Equal(old.BlobKey, (await _store.GetAsync(_owner, Provider, published.Id)).BlobKey);
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(shared));
    }

    [Fact]
    public async Task LegacyCatalogWithoutCheckpoint_CannotRestoreOnlyTheSurvivingMembers()
    {
        var folder = await _store.CreateAsync(_owner, Provider, "root", "/", "目录", true, null, null, 0);
        var first = await _store.CreateAsync(_owner, Provider, folder.Id, "/目录", "一.bin", false,
            new MemoryStream([1]), "application/octet-stream", 1);
        var second = await _store.CreateAsync(_owner, Provider, folder.Id, "/目录", "二.bin", false,
            new MemoryStream([2]), "application/octet-stream", 1);
        await _store.SetTrashedAsync(_owner, Provider, folder.Id, true);
        await _store.Binaries.DeleteAsync(_owner, ManagedBinaryStore.Files, Provider, second.BlobKey!);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            _store.SetTrashedAsync(_owner, Provider, folder.Id, false));
        Assert.Equal(40901, error.ErrorCode);
        var visible = await _store.ListAsync(_owner, Provider);
        Assert.Equal(LocalFileStore.RootId, Assert.Single(visible).Id);
        Assert.True(File.Exists(_store.Binaries.ObjectPath(_owner, ManagedBinaryStore.Files, Provider, first.BlobKey!)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
