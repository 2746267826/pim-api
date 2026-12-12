using System.Security.Cryptography;
using Microsoft.Extensions.Options;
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
    public async Task CancellationStopsAnImmediateReadAndALockWait()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.GetUsageAsync(_user, canceled.Token));

        var account = _store.AccountDirectory(_user);
        Directory.CreateDirectory(account);
        var held = new FileStream(Path.Combine(account, "binary.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var waiting = new CancellationTokenSource();
            var read = _store.GetUsageAsync(_user, waiting.Token);
            await Task.Delay(100);
            Assert.False(read.IsCompleted);
            waiting.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        finally
        {
            held.Dispose();
        }
    }

    [Fact]
    public async Task ReadingUsageWaitsForTheSameAccountLockAsWrites()
    {
        await _store.PutAsync(_user, ManagedBinaryStore.Files, Guid.NewGuid(), new MemoryStream([1, 2]), 2);
        var account = _store.AccountDirectory(_user);
        var held = new FileStream(Path.Combine(account, "binary.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var read = _store.GetUsageAsync(_user, default);
            await Task.Delay(200);
            Assert.False(read.IsCompleted);
            held.Dispose();
            var usage = await read.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2L, usage.UsedBytes);
        }
        finally
        {
            held.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentAppendAndReadOnlyReturnWholeSnapshots()
    {
        var upload = Guid.NewGuid();
        await _store.AppendUploadAsync(_user, upload, 0, [0], default);

        for (var i = 0; i < 12; i++)
        {
            var before = await _store.GetUsageAsync(_user, default);
            var read = _store.GetUsageAsync(_user, default);
            var append = _store.AppendUploadAsync(_user, upload, before.UsedBytes, [1], default);
            await Task.WhenAll(read, append);
            var snapshot = await read;
            var after = await _store.GetUsageAsync(_user, default);

            Assert.Equal(before.ObjectCount, snapshot.ObjectCount);
            Assert.True(snapshot.UsedBytes == before.UsedBytes || snapshot.UsedBytes == after.UsedBytes,
                $"snapshot={snapshot.UsedBytes} before={before.UsedBytes} after={after.UsedBytes}");
            Assert.Equal(before.UsedBytes + 1, after.UsedBytes);
        }
    }

    [Fact]
    public async Task ConcurrentPutAndDeleteAreNeverObservedPartially()
    {
        var collection = Guid.NewGuid();
        var data = new byte[] { 1, 2, 3 };
        var key = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        for (var i = 0; i < 10; i++)
        {
            var before = await _store.GetUsageAsync(_user, default);
            var read = _store.GetUsageAsync(_user, default);
            Task mutation;
            if (before.UsedBytes == 0)
                mutation = _store.PutAsync(_user, ManagedBinaryStore.Files, collection, new MemoryStream(data), data.Length, key: key);
            else
                mutation = _store.DeleteAsync(_user, ManagedBinaryStore.Files, collection, key);
            await Task.WhenAll(read, mutation);
            var snapshot = await read;
            var after = await _store.GetUsageAsync(_user, default);

            Assert.True(snapshot.UsedBytes == before.UsedBytes || snapshot.UsedBytes == after.UsedBytes,
                $"snapshot={snapshot.UsedBytes} before={before.UsedBytes} after={after.UsedBytes}");
            Assert.Equal(before.UsedBytes == 0 ? 3L : 0L, after.UsedBytes);
            Assert.Equal(before.ObjectCount == 0 ? 1 : 0, after.ObjectCount);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
