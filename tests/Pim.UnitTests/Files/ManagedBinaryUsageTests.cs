using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Storage;
using Xunit;

namespace Pim.UnitTests.Files;

public sealed class ManagedBinaryUsageTests : IDisposable
{
    private const long DefaultQuotaBytes = 1024 * 1024;
    private const int DefaultQuotaObjects = 100;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-binary-usage", Guid.NewGuid().ToString("N"));
    private readonly Guid _user = Guid.NewGuid();
    private readonly ManagedBinaryOptions _options;
    private readonly ManagedBinaryStore _store;

    public ManagedBinaryUsageTests()
    {
        _options = new()
        {
            Root = _root,
            MaxUserBytes = DefaultQuotaBytes,
            MaxUserObjects = DefaultQuotaObjects
        };
        _store = new(Options.Create(_options));
    }

    [Fact]
    public async Task UsageAggregatesAllManagedScopesWithoutDoubleCountingOneBlob()
    {
        var files = Guid.NewGuid();
        var noteParts = Guid.NewGuid();
        var upload = Guid.NewGuid();
        var fileBytes = new byte[] { 1, 2, 3 };

        await _store.PutAsync(_user, ManagedBinaryStore.Files, files, new MemoryStream(fileBytes), fileBytes.Length);
        await _store.PutAsync(_user, ManagedBinaryStore.Files, files, new MemoryStream(fileBytes), fileBytes.Length);
        await _store.PutAsync(_user, ManagedBinaryStore.NoteParts, noteParts, new MemoryStream([4, 5]), 2);
        await _store.AppendUploadAsync(_user, upload, 0, [6, 7, 8, 9], default);

        var before = DateTimeOffset.UtcNow;
        var usage = await _store.GetUsageAsync(_user, default);
        var after = DateTimeOffset.UtcNow;

        Assert.Equal(9L, usage.UsedBytes);
        Assert.Equal(3, usage.ObjectCount);
        Assert.Equal(DefaultQuotaBytes, usage.QuotaBytes);
        Assert.Equal(DefaultQuotaBytes - 9, usage.QuotaRemainingBytes);
        Assert.Equal(DefaultQuotaObjects, usage.ObjectQuota);
        Assert.Equal(DefaultQuotaObjects - 3, usage.ObjectQuotaRemaining);
        Assert.Equal("managed-blob-objects", usage.MeasurementScope);
        Assert.Equal(ManagedBinaryUsage.ManagedBlobObjectsScope, usage.MeasurementScope);
        Assert.InRange(usage.RefreshedAt, before, after);
    }

    [Fact]
    public async Task IdenticalBytesInDifferentPhysicalBlobsAreCountedSeparately()
    {
        var payload = new byte[] { 7, 7, 7 };

        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream(payload), payload.Length);
        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream(payload), payload.Length);
        await _store.PutAsync(_user, ManagedBinaryStore.NoteParts, Guid.NewGuid(), new MemoryStream(payload), payload.Length);

        var usage = await _store.GetUsageAsync(_user, default);

        Assert.Equal(9L, usage.UsedBytes);
        Assert.Equal(3, usage.ObjectCount);
    }

    [Fact]
    public async Task PutAtAccountQuotaCountsItsTemporaryFileOnlyOnceAndRemovesRejectedBytes()
    {
        _options.MaxUserBytes = 4;
        var collection = Guid.NewGuid();

        await _store.PutAsync(_user, ManagedBinaryStore.Files, collection, new MemoryStream([1, 2, 3, 4]), 4);
        var full = await _store.GetAccountUsageAsync(_user);
        Assert.Equal(4, full.UsedBytes);
        Assert.Equal(1, full.ObjectCount);

        var rejected = await Assert.ThrowsAsync<DomainException>(() =>
            _store.PutAsync(_user, ManagedBinaryStore.Files, collection, new MemoryStream([5]), 1));

        Assert.Equal(41301, rejected.ErrorCode);
        var after = await _store.GetAccountUsageAsync(_user);
        Assert.Equal(4, after.UsedBytes);
        Assert.Equal(1, after.ObjectCount);
    }

    [Fact]
    public async Task RecheckingAnExistingUploadReservationDoesNotReserveItTwice()
    {
        _options.MaxUserBytes = 10;
        var uploadId = Guid.NewGuid();
        var statePath = Path.Combine(_store.AccountDirectory(_user), ManagedBinaryStore.Uploads,
            uploadId.ToString("D"), "state.json");
        var state = new LocalUploadState("root", "/", "upload.bin", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), 8);

        await _store.ReserveUploadAsync(_user, uploadId, 8,
            () => WriteStateAsync(statePath, state), CancellationToken.None);
        await _store.ReserveUploadAsync(_user, uploadId, 8,
            () => WriteStateAsync(statePath, state), CancellationToken.None);

        var usage = await _store.GetAccountUsageAsync(_user);
        Assert.Equal(8, usage.ReservedBytes);
        Assert.Equal(2, usage.AllocatableBytes);
    }

    [Fact]
    public async Task QuotaChangeRejectsAChangedObjectCountEvenWhenByteUsageIsUnchanged()
    {
        var confirmed = await _store.GetAccountUsageAsync(_user);
        var change = new StorageQuotaChange(Guid.NewGuid(), confirmed.Revision, confirmed.QuotaBytes,
            confirmed.UsedBytes, confirmed.ReservedBytes, confirmed.ObjectCount, confirmed.ObjectQuota,
            512, false, false);

        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(),
            new MemoryStream(Array.Empty<byte>()), 0);

        var conflict = await Assert.ThrowsAsync<DomainException>(() => _store.ManageQuotaAsync(
            _user, Guid.NewGuid(), change.OperationId, change, _ => Task.CompletedTask));

        Assert.Equal(40901, conflict.ErrorCode);
        Assert.Equal(DefaultQuotaBytes, (await _store.GetAccountUsageAsync(_user)).QuotaBytes);
    }

    private static async Task WriteStateAsync(string path, LocalUploadState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(state,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task UsageIsIsolatedByAccount()
    {
        var other = Guid.NewGuid();

        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream([1, 2]), 2);
        await _store.PutAsync(other, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream([3, 4, 5]), 3);

        var mine = await _store.GetUsageAsync(_user, default);
        var theirs = await _store.GetUsageAsync(other, default);

        Assert.Equal(2L, mine.UsedBytes);
        Assert.Equal(1, mine.ObjectCount);
        Assert.Equal(3L, theirs.UsedBytes);
        Assert.Equal(1, theirs.ObjectCount);
    }

    [Fact]
    public async Task OnlyExistingBlobObjectsCountIncludingLeftoversFromRecycling()
    {
        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream([1, 2]), 2);
        var account = _store.AccountDirectory(_user);
        var orphan = _store.ObjectPath(_user, ManagedBinaryStore.NoteParts, Guid.NewGuid(), new string('a', 64));
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        await File.WriteAllBytesAsync(orphan, [1, 2, 3, 4, 5]);
        Directory.CreateDirectory(Path.Combine(account, "files", "metadata"));
        await File.WriteAllTextAsync(Path.Combine(account, "files", "metadata", "index.json"), "not a blob");
        await File.WriteAllTextAsync(Path.Combine(account, "staged.tmp"), "not published");

        var usage = await _store.GetUsageAsync(_user, default);

        Assert.Equal(7L, usage.UsedBytes);
        Assert.Equal(2, usage.ObjectCount);
    }

    [Fact]
    public async Task SealingAndReplacingUploadsCountsTheSurvivingBlobOnce()
    {
        var data = new byte[] { 9, 8, 7, 6 };
        var digest = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var provider = Guid.NewGuid();
        var firstUpload = Guid.NewGuid();
        await _store.AppendUploadAsync(_user, firstUpload, 0, data, default);
        Assert.Equal(4L, (await _store.GetUsageAsync(_user, default)).UsedBytes);

        await _store.SealUploadAsync(_user, firstUpload, provider, digest, data.Length, default);
        var sealedUsage = await _store.GetUsageAsync(_user, default);
        Assert.Equal(4L, sealedUsage.UsedBytes);
        Assert.Equal(1, sealedUsage.ObjectCount);

        var secondUpload = Guid.NewGuid();
        await _store.AppendUploadAsync(_user, secondUpload, 0, data, default);
        await _store.SealUploadAsync(_user, secondUpload, provider, digest, data.Length, default);
        var replacedUsage = await _store.GetUsageAsync(_user, default);

        Assert.Equal(4L, replacedUsage.UsedBytes);
        Assert.Equal(1, replacedUsage.ObjectCount);
        Assert.False(File.Exists(_store.ObjectPath(_user, ManagedBinaryStore.Uploads, secondUpload, ManagedBinaryStore.UploadKey)));
    }

    [Fact]
    public async Task OverQuotaKeepsMeasuredUsageAndFloorsBothRemainingValues()
    {
        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream([1, 2]), 2);
        await _store.PutAsync(_user, ManagedBinaryStore.NoteParts, Guid.NewGuid(), new MemoryStream([3, 4, 5]), 3);
        await _store.AppendUploadAsync(_user, Guid.NewGuid(), 0, [6, 7, 8, 9], default);
        _options.MaxUserBytes = 6;
        _options.MaxUserObjects = 2;

        var usage = await _store.GetUsageAsync(_user, default);

        Assert.Equal(9L, usage.UsedBytes);
        Assert.Equal(6L, usage.QuotaBytes);
        Assert.Equal(0L, usage.QuotaRemainingBytes);
        Assert.Equal(3, usage.ObjectCount);
        Assert.Equal(2, usage.ObjectQuota);
        Assert.Equal(0, usage.ObjectQuotaRemaining);
    }

    [Fact]
    public async Task PreCanceledEmptyAccountReadLeavesNoAccountDirectory()
    {
        var account = _store.AccountDirectory(_user);
        Assert.False(Directory.Exists(account));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.GetUsageAsync(_user, canceled.Token));

        Assert.False(Directory.Exists(account));
    }

    [Fact]
    public async Task CancellationStopsALockWait()
    {
        var account = _store.AccountDirectory(_user);
        Directory.CreateDirectory(account);
        var held = new FileStream(Path.Combine(account, "binary.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var waiting = new CancellationTokenSource();
            var read = _store.GetUsageAsync(_user, waiting.Token);
            try
            {
                Assert.False(read.IsCompleted);
                await Task.Yield();
                Assert.False(read.IsCompleted);
                waiting.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            }
            finally
            {
                waiting.Cancel();
                if (!read.IsCompleted)
                {
                    try { await read.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
            }
        }
        finally
        {
            held.Dispose();
        }
    }

    [Fact]
    public async Task PutHoldingAccountLockBlocksUsageUntilWholeObjectIsPublished()
    {
        var collection = Guid.NewGuid();
        await _store.PutAsync(_user, ManagedBinaryStore.Files, collection, new MemoryStream([1, 2]), 2);
        var before = await _store.GetUsageAsync(_user, default);
        Assert.Equal(2L, before.UsedBytes);
        Assert.Equal(1, before.ObjectCount);

        var stream = new BlockingReadStream([3, 4, 5]);
        var put = _store.PutAsync(_user, ManagedBinaryStore.Files, collection, stream, 3);
        try
        {
            await stream.EnteredRead.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(put.IsCompleted);

            var read = _store.GetUsageAsync(_user, default);
            Assert.False(read.IsCompleted);
            await Task.Yield();
            Assert.False(read.IsCompleted);

            stream.Release();
            await put.WaitAsync(TimeSpan.FromSeconds(5));
            var after = await read.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(before.UsedBytes + 3, after.UsedBytes);
            Assert.Equal(before.ObjectCount + 1, after.ObjectCount);
        }
        finally
        {
            stream.Release();
            try { await put.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    [Fact]
    public async Task PutHoldingAccountLockBlocksUsageUntilObjectCountIsPublished()
    {
        var before = await _store.GetUsageAsync(_user, default);
        Assert.Equal(0L, before.UsedBytes);
        Assert.Equal(0, before.ObjectCount);

        var stream = new BlockingReadStream([]);
        var put = _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), stream, 0);
        try
        {
            await stream.EnteredRead.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(put.IsCompleted);

            var read = _store.GetUsageAsync(_user, default);
            Assert.False(read.IsCompleted);
            await Task.Yield();
            Assert.False(read.IsCompleted);

            stream.Release();
            await put.WaitAsync(TimeSpan.FromSeconds(5));
            var after = await read.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0L, after.UsedBytes);
            Assert.Equal(before.ObjectCount + 1, after.ObjectCount);
            Assert.Equal(1, after.ObjectCount);
        }
        finally
        {
            stream.Release();
            try { await put.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    [SkippableFact]
    public async Task ReparsePointBlobsAreExcludedFromUsage()
    {
        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream([1, 2]), 2);
        var account = _store.AccountDirectory(_user);
        var outside = Path.Combine(_root, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "outside.blob");
        await File.WriteAllBytesAsync(target, new byte[5]);
        var linkDirectory = Path.Combine(account, "files", Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(linkDirectory);
        var link = Path.Combine(linkDirectory, new string('b', 64) + ".blob");
        CreateSymbolicLinkOrSkip(link, target, directory: false);

        var usage = await _store.GetUsageAsync(_user, default);

        Assert.Equal(2L, usage.UsedBytes);
        Assert.Equal(1, usage.ObjectCount);
    }

    [SkippableFact]
    public void CheckPathRejectsReparsePointDirectories()
    {
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(_root, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var link = Path.Combine(_root, "linked-" + Guid.NewGuid().ToString("N"));
        CreateSymbolicLinkOrSkip(link, outside, directory: true);

        var error = Assert.Throws<DomainException>(() => _store.CheckPath(Path.Combine(link, "child.blob")));

        Assert.Equal(40301, error.ErrorCode);
    }

    private static void CreateSymbolicLinkOrSkip(string path, string target, bool directory)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(path, target);
            else File.CreateSymbolicLink(path, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException or IOException)
        {
            Skip.If(true, $"Symbolic links are unavailable on this filesystem: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    private sealed class BlockingReadStream(byte[] payload) : Stream
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _offset;

        public Task EnteredRead => _entered.Task;

        public void Release() => _release.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            if (_offset >= payload.Length) return 0;
            var count = Math.Min(buffer.Length, payload.Length - _offset);
            payload.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
