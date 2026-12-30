using System.Text.Json;
using System.Text.Json.Serialization;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.Services;

namespace Pim.Module.Files.Providers.Local;

public sealed record LocalFileEntry(string Id, string? ParentId, string Name, bool IsFolder,
    string? BlobKey, string? ContentType, long Size, string Etag, DateTimeOffset ModifiedAt, bool Trashed = false, string? UploadId = null, string? TrashGroup = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalFilePurgeStamp? PendingPurge { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TrashPath { get; init; }
}

public sealed record LocalTrashGroupEvidence(Guid GroupId, IReadOnlyList<string> ExternalItemIds);

public interface ILocalTrashGroupReader
{
    Task<LocalTrashGroupEvidence?> GetTrashGroupEvidenceAsync(string id, CancellationToken ct = default);
}

public sealed partial class LocalFileStore(ManagedBinaryStore binaries, TimeProvider? clock = null)
{
    public const string RootId = "root";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    public ManagedBinaryStore Binaries => binaries;

    public async Task<T> TransactionAsync<T>(Guid userId, Guid providerId,
        Func<Dictionary<string, LocalFileEntry>, Task<T>> action, bool write, CancellationToken ct)
    {
        if (providerId != LocalFileProvider.IdFor(userId)) throw new DomainException(40301, "内置存储身份不匹配");
        var root = binaries.AccountDirectory(userId);
        try { Directory.CreateDirectory(root); }
        catch (IOException error) when (ManagedBinaryStore.IsDiskFull(error)) { throw ManagedBinaryStore.DiskFull(); }
        binaries.CheckPath(Path.Combine(root, "files.lock"));
        await using var lease = await AcquireAsync(Path.Combine(root, "files.lock"), ct);
        var path = Path.Combine(root, "files-catalog.json");
        binaries.CheckPath(path);
        var entries = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, LocalFileEntry>>(await File.ReadAllTextAsync(path, ct), Json)
                ?? throw new InvalidDataException("Invalid local file catalog")
            : new Dictionary<string, LocalFileEntry>(StringComparer.Ordinal)
            { [RootId] = new(RootId, null, "内置存储", true, null, null, 0, "root", DateTimeOffset.UtcNow) };
        var result = await action(entries);
        if (write) await SaveJsonAsync(path, entries, ct);
        return result;
    }

    internal static async Task SaveJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, value, Json, ct);
                await stream.FlushAsync(ct);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException error) when (ManagedBinaryStore.IsDiskFull(error))
        {
            throw ManagedBinaryStore.DiskFull();
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public Task<LocalFileEntry> GetAsync(Guid userId, Guid providerId, string id, CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, entries => Task.FromResult(Live(entries, id)), false, ct);

    public Task<LocalTrashGroupEvidence?> GetTrashGroupEvidenceAsync(
        Guid userId, Guid providerId, string id, CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, entries =>
        {
            if (!entries.TryGetValue(id, out var item)
                || !Guid.TryParseExact(item.TrashGroup, "N", out var groupId))
            {
                return Task.FromResult<LocalTrashGroupEvidence?>(null);
            }

            var group = item.TrashGroup;
            var memberIds = entries.Values
                .Where(entry => string.Equals(entry.TrashGroup, group, StringComparison.Ordinal))
                .Select(entry => entry.Id)
                .ToArray();
            if (!memberIds.Contains(id, StringComparer.Ordinal))
            {
                return Task.FromResult<LocalTrashGroupEvidence?>(null);
            }

            return Task.FromResult<LocalTrashGroupEvidence?>(new(groupId, memberIds));
        }, false, ct);

    public Task<IReadOnlyList<LocalFileEntry>> ListAsync(Guid userId, Guid providerId, CancellationToken ct = default) =>
        TransactionAsync<IReadOnlyList<LocalFileEntry>>(userId, providerId,
            entries => Task.FromResult<IReadOnlyList<LocalFileEntry>>(entries.Values.Where(entry => !entry.Trashed).ToArray()), false, ct);

    public Task<IReadOnlyList<LocalFileEntry>> ListAllEntriesAsync(Guid userId, Guid providerId, CancellationToken ct = default) =>
        TransactionAsync<IReadOnlyList<LocalFileEntry>>(userId, providerId,
            entries => Task.FromResult<IReadOnlyList<LocalFileEntry>>(entries.Values.ToArray()), false, ct);

    public Task<LocalFileEntry> CreateAsync(Guid userId, Guid providerId, string? parentId, string parentPath,
        string name, bool folder, Stream? content, string? mime, long maxBytes, CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, async entries =>
        {
            FileNameValidator.EnsureValidName(name);
            if (name.Any(char.IsControl)) throw new DomainException(5308, "名称不能包含控制字符");
            var parent = ResolveParent(entries, parentId, parentPath, create: parentId is null);
            EnsureAvailable(entries, parent.Id, name, null);
            if (entries.Count >= 100_000) throw new DomainException(41301, "内置存储条目数量达到上限");
            var blob = folder ? null : await binaries.PutAsync(userId, ManagedBinaryStore.Files, providerId,
                content ?? throw new DomainException(40001, "缺少文件内容"), maxBytes, ct);
            var item = new LocalFileEntry(Guid.NewGuid().ToString("N"), parent.Id, name, folder,
                blob?.Key, mime, blob?.SizeBytes ?? 0, blob?.Sha256 ?? Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            entries.Add(item.Id, item); return item;
        }, true, ct);

    public Task<LocalFileEntry> ReplaceAsync(Guid userId, Guid providerId, string id, Stream content, string mime, long maxBytes,
        CancellationToken ct = default) => TransactionAsync(userId, providerId, async entries =>
        {
            var item = Live(entries, id); if (item.IsFolder) throw new DomainException(40001, "文件夹没有文件内容");
            var blob = await binaries.PutAsync(userId, ManagedBinaryStore.Files, providerId, content, maxBytes, ct);
            var updated = item with { BlobKey = blob.Key, Etag = blob.Sha256, Size = blob.SizeBytes, ContentType = mime, ModifiedAt = DateTimeOffset.UtcNow };
            entries[id] = updated; return updated;
        }, true, ct);

    public Task<LocalFileEntry> PublishUploadAsync(Guid userId, Guid providerId, Guid uploadId, string? parentId, string parentPath,
        string name, string mime, ManagedBinaryObject blob, CancellationToken ct) =>
        TransactionAsync(userId, providerId, entries =>
        {
            if (!File.Exists(binaries.ObjectPath(userId, ManagedBinaryStore.Files, providerId, blob.Key)))
                throw new DomainException(40901, "上传内容尚未封存，请重试上传");
            return Task.FromResult(PublishUpload(entries, uploadId, parentId, parentPath, name, mime, blob));
        }, true, ct);

    internal static LocalFileEntry PublishUpload(Dictionary<string, LocalFileEntry> entries,
        Guid uploadId, string? parentId, string parentPath, string name, string mime, ManagedBinaryObject blob)
    {
        var prior = entries.Values.SingleOrDefault(item => item.UploadId == uploadId.ToString("N"));
        if (prior is not null) return Live(entries, prior.Id);
        var parent = ResolveParent(entries, parentId, parentPath, false);
        EnsureAvailable(entries, parent.Id, name, null);
        if (entries.Count >= 100_000) throw new DomainException(41301, "内置存储条目数量达到上限");
        var item = new LocalFileEntry(Guid.NewGuid().ToString("N"), parent.Id, name, false, blob.Key, mime,
            blob.SizeBytes, blob.Sha256, DateTimeOffset.UtcNow, UploadId: uploadId.ToString("N"));
        entries.Add(item.Id, item);
        return item;
    }

    public Task<string> MoveAsync(Guid userId, Guid providerId, string id, string? name, string? parentId, CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, entries =>
        {
            var item = Live(entries, id); if (id == RootId) throw new DomainException(5337, "不能修改内置存储根目录");
            var target = Live(entries, parentId ?? item.ParentId!);
            if (!target.IsFolder) throw new DomainException(5304, "目标不是文件夹");
            for (var cursor = target; cursor.ParentId is not null; cursor = Live(entries, cursor.ParentId))
                if (cursor.Id == id) throw new DomainException(5337, "不能移动到自身或子目录");
            var newName = name ?? item.Name; FileNameValidator.EnsureValidName(newName);
            if (newName.Any(char.IsControl)) throw new DomainException(5308, "名称不能包含控制字符");
            EnsureAvailable(entries, target.Id, newName, id);
            entries[id] = item with { Name = newName, ParentId = target.Id, ModifiedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(id);
        }, true, ct);

    public Task SetTrashedAsync(Guid userId, Guid providerId, string id, bool trashed, CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, entries =>
        {
            if (id == RootId) throw new DomainException(5337, "不能删除内置存储根目录");
            if (!entries.TryGetValue(id, out var item)) return Task.FromResult(false);
            if (item.PendingPurge is not null)
                throw new DomainException(40901, "该文件已开始永久清理，无法恢复，请继续清理原回收项");
            if (!trashed && item.IsFolder && item.TrashGroup is null)
                throw new DomainException(5341, "内置文件夹缺少可核实的删除组标识，无法安全恢复子项");
            if (trashed == item.Trashed) return Task.FromResult(false);
            if (trashed)
            {
                entries[id] = item with { TrashPath = PathOf(entries, item) };
            }
            else
            {
                var parent = item.ParentId is null ? null : entries.GetValueOrDefault(item.ParentId);
                if (parent is { Trashed: true } && item.TrashGroup is not null && parent.TrashGroup == item.TrashGroup)
                    throw new DomainException(40901, "请从同次回收的上级文件夹恢复该条目");
                var target = parent is { Trashed: false, IsFolder: true } ? parent : Live(entries, RootId);
                EnsureAvailable(entries, target.Id, item.Name, id);
                entries[id] = item with { ParentId = target.Id, TrashPath = null };
            }
            var descendants = new HashSet<string>(StringComparer.Ordinal) { id };
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var candidate in entries.Values)
                    if (candidate.ParentId is not null && descendants.Contains(candidate.ParentId) && descendants.Add(candidate.Id)) changed = true;
            }
            var group = trashed ? Guid.NewGuid().ToString("N") : item.TrashGroup;
            foreach (var child in descendants)
            {
                var candidate = entries[child];
                if (trashed && candidate.Trashed || !trashed && candidate.TrashGroup != group) continue;
                if (candidate.PendingPurge is not null)
                    throw new DomainException(40901, "该回收组已开始永久清理，无法恢复，请继续清理原回收项");
                // A catalog left by an older, interrupted purge may predate PendingPurge.
                // Fail the whole catalog transaction if even one member has lost its bytes.
                if (!trashed && !candidate.IsFolder && (candidate.BlobKey is null ||
                    !File.Exists(binaries.ObjectPath(userId, ManagedBinaryStore.Files, providerId, candidate.BlobKey))))
                    throw new DomainException(40901, "回收项的文件内容不完整，无法恢复，请核实后继续清理");
                // 保留已恢复条目的组身份，直到调用方确认数据库提交完成。若本地目录事务
                // 已成功而数据库提交失败，重试仍可识别同一批成员，而不会猜测子树范围。
                entries[child] = candidate with { Trashed = trashed, TrashGroup = group, ModifiedAt = DateTimeOffset.UtcNow };
            }
            return Task.FromResult(true);
        }, true, ct);

    public static string PathOf(IReadOnlyDictionary<string, LocalFileEntry> entries, LocalFileEntry item)
    {
        var parts = new List<string>(); var seen = new HashSet<string>();
        while (item.ParentId is not null && item.TrashPath is null)
        {
            if (!seen.Add(item.Id)) throw new InvalidDataException("Invalid local file hierarchy");
            parts.Add(item.Name); item = entries[item.ParentId];
        }
        if (parts.Count == 0) return item.TrashPath ?? "/";
        parts.Reverse();
        return item.TrashPath + "/" + string.Join('/', parts);
    }

    public static LocalFileEntry Live(IReadOnlyDictionary<string, LocalFileEntry> entries, string id) =>
        entries.TryGetValue(id, out var item) && !item.Trashed ? item : throw new Providers.Abstractions.ProviderItemNotFoundException("内置存储条目不存在");

    public static LocalFileEntry ResolveParent(Dictionary<string, LocalFileEntry> entries, string? id, string path, bool create)
    {
        if (!path.StartsWith('/') || path.Contains('\\') || path.Split('/').Any(part => part is "." or ".."))
            throw new DomainException(5308, "文件路径无效");
        if (id is not null)
        {
            var parent = Live(entries, id);
            if (!parent.IsFolder || !string.Equals(PathOf(entries, parent), path.TrimEnd('/').Length == 0 ? "/" : path.TrimEnd('/'), StringComparison.Ordinal))
                throw new DomainException(5304, "目标目录与文件来源不一致");
            return parent;
        }
        var current = entries[RootId];
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            FileNameValidator.EnsureValidName(segment);
            if (segment.Any(char.IsControl)) throw new DomainException(5308, "目录名称不能包含控制字符");
            var next = entries.Values.SingleOrDefault(item => !item.Trashed && item.ParentId == current.Id && string.Equals(item.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (next is null && create)
            {
                if (entries.Count >= 100_000) throw new DomainException(41301, "内置存储条目数量达到上限");
                next = new(Guid.NewGuid().ToString("N"), current.Id, segment, true, null, null, 0, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                entries.Add(next.Id, next);
            }
            current = next is { IsFolder: true } ? next : throw new DomainException(5304, "目标目录不存在");
        }
        return current;
    }

    private static void EnsureAvailable(IEnumerable<KeyValuePair<string, LocalFileEntry>> entries, string parent, string name, string? ownId)
    {
        if (entries.Any(pair => !pair.Value.Trashed && pair.Value.ParentId == parent && pair.Value.Id != ownId &&
            string.Equals(pair.Value.Name, name, StringComparison.OrdinalIgnoreCase))) throw new DomainException(40901, "已存在同名条目，请修改名称");
    }

    private static async Task<FileStream> AcquireAsync(string path, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (i < 200) { await Task.Delay(50, ct); }
            catch (IOException) { throw new DomainException(50301, "内置存储正在处理目录，请稍后重试"); }
        }
    }
}
