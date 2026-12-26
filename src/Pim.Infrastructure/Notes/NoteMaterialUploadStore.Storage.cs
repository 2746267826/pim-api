using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Storage;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    public async Task<NoteMaterialUploadLimitsDto> GetLimitsAsync(Guid userId, CancellationToken ct = default)
        => Limits with { MaxUserReservedBytes = await _binaries.GetQuotaBytesAsync(userId, ct) ?? long.MaxValue };

    private async Task ReserveVersionAsync(Guid userId, Ledger ledger, Guid versionId,
        IReadOnlyList<NoteUploadedMaterial> files, CancellationToken ct)
    {
        long missing = 0;
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            for (var part = 0; part < PartCount(file); part++)
            {
                ct.ThrowIfCancellationRequested();
                var length = PartLength(file, part);
                var sharedPath = _binaries.ObjectPath(userId, ManagedBinaryStore.NoteParts, versionId, PartKey(index, part));
                var shared = new FileInfo(sharedPath);
                var legacy = new FileInfo(LegacyPartFile(userId, versionId, index, part));
                if ((!shared.Exists || shared.Length != length) && (!legacy.Exists || legacy.Length != length))
                    missing = checked(missing + length);
            }
        }
        await _binaries.CommitNoteLedgerAsync(userId,
            () => WriteAsync(Path.Combine(UserFolder(userId), "ledger.json"), ledger, ct), ct, versionId, missing);
    }

    // Called under binary.lock. Never acquire transaction.lock or perform a ledger migration here.
    // Ledger publication takes transaction.lock then binary.lock, so a reader always sees one durable revision.
    internal static async Task MeasureStorageAsync(NoteMaterialUploadOptions options, ManagedBinaryStore binaries,
        Guid userId, StorageInventory inventory, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var root = Path.GetFullPath(options.StorageRoot);
            var account = Path.Combine(root, Key(userId));
            if (!ExistsWithoutLinks(root) || !ExistsWithoutLinks(account)) return;
            var legacy = ScanLegacyParts(account, inventory, ct);
            var path = Path.Combine(account, "ledger.json");
            var ledger = ExistsWithoutLinks(path) ? await ReadAsync<Ledger>(path, ct) : new Ledger();
            if (ledger.SchemaVersion is not (1 or 2) || ledger.Versions is null || ledger.Notes is null ||
                ledger.DeletedNotes is null) throw new InvalidDataException("Invalid material ledger");
            foreach (var (versionKey, version) in ledger.Versions)
            {
                ct.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(versionKey, "D", out var versionId) || version is null || version.NoteId == Guid.Empty)
                    throw new InvalidDataException("Invalid material identity");
                var recycled = IsRecycled(ledger, version.NoteId) ||
                    (!ledger.Notes.ContainsKey(Key(version.NoteId)) && ledger.DeletedNotes.ContainsKey(Key(version.NoteId))) ||
                    IsInDeletedFolder(ledger, version.NoteId);
                var pending = (version.Phase is "Uploading" or "Failed") && (version.ExpiresAt > now || recycled);
                var kind = recycled ? StorageObjectKind.Recycled :
                    version.Phase is "Uploading" or "Failed" ? StorageObjectKind.Transfer : StorageObjectKind.Note;
                inventory.NoteParts.Remove(versionId, out var stored);
                if (stored is not null)
                    foreach (var length in stored.Values) inventory.Count(kind, length);
                legacy.Remove(versionId, out var old);
                if (old is null && !pending) continue;
                try
                {
                    var header = Path.Combine(account, Key(versionId), "request.json");
                    if (!ExistsWithoutLinks(header)) throw new InvalidDataException("Missing material header");
                    var request = await ReadAsync<BeginNoteMaterialUploadRequest>(header, ct);
                    if (request.VersionId != versionId || request.NoteId != version.NoteId ||
                        NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, Json)) != version.Fingerprint)
                        throw new InvalidDataException("Material header mismatch");
                    var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
                    old ??= new Dictionary<(int, int), string>();
                    long reserved = 0;
                    var expectedKeys = new HashSet<string>(StringComparer.Ordinal);
                    for (var index = 0; index < files.Count; index++)
                    {
                        var file = files[index];
                        var legacyPaths = new List<(int Part, string Path)>();
                        var complete = true;
                        for (var part = 0; part < PartCount(file); part++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var key = PartKey(index, part);
                            expectedKeys.Add(key);
                            var expected = PartLength(file, part);
                            var present = stored?.GetValueOrDefault(key) == expected;
                            if (stored is not null && stored.TryGetValue(key, out var storedLength) && storedLength != expected)
                                inventory.VerificationIssue ??= "旧材料待核对，已保存分块大小与清单不一致，请检查材料后重试";
                            if (old.Remove((index, part), out var oldPath))
                            {
                                if (new FileInfo(oldPath).Length != expected)
                                    throw new InvalidDataException("Unexpected legacy material length");
                                legacyPaths.Add((part, oldPath));
                                present = true;
                            }
                            if (present) continue;
                            complete = false;
                            if (pending)
                            {
                                inventory.ReservedParts.Add((versionId, key), expected);
                                reserved = checked(reserved + expected);
                            }
                        }
                        if (legacyPaths.Count == 0) continue;
                        if (complete)
                            await VerifyLegacyFileAsync(binaries, userId, versionId, index, file, legacyPaths, ct);
                        else if (version.Phase is not ("Uploading" or "Failed"))
                            throw new InvalidDataException("Missing legacy material");
                        var legacyKind = recycled ? StorageObjectKind.Recycled :
                            version.Phase is "Uploading" or "Failed"
                                ? StorageObjectKind.Transfer
                                : StorageObjectKind.LegacyNote;
                        foreach (var (_, legacyPath) in legacyPaths)
                            inventory.Move(StorageObjectKind.Other, legacyKind, new FileInfo(legacyPath).Length);
                    }
                    if (stored is not null)
                        foreach (var (key, length) in stored)
                            if (!expectedKeys.Contains(key)) inventory.Move(kind, StorageObjectKind.Other, length);
                    if (old.Count > 0)
                        inventory.VerificationIssue ??= "旧材料待核对，发现清单之外的历史分块，请核对服务器文件后重试";
                    if (pending) inventory.Reserve(inventory.NoteReservations, versionId, reserved);
                }
                catch (Exception error) when (StorageReadFailure(error))
                {
                    inventory.VerificationIssue = VerificationReason(error);
                }
            }
            if (legacy.Count > 0)
                inventory.VerificationIssue ??= "旧材料待核对，发现未关联到有效笔记版本的历史分块，请核对服务器文件后重试";
        }
        catch (Exception error) when (StorageReadFailure(error))
        {
            inventory.VerificationIssue = VerificationReason(error);
        }
    }

    private static bool StorageReadFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or DomainException or FormatException or OverflowException;

    private static string VerificationReason(Exception error) => error switch
    {
        UnauthorizedAccessException => "旧材料待核对，服务器无法访问材料目录，请检查读取权限后重试",
        IOException => "旧材料待核对，读取材料文件失败，请稍后重试",
        _ => "旧材料待核对，材料清单、分块或摘要不一致，请核对服务器文件后重试"
    };

    private static bool ExistsWithoutLinks(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked material storage is not supported");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Dictionary<Guid, Dictionary<(int File, int Part), string>> ScanLegacyParts(
        string account, StorageInventory inventory, CancellationToken ct)
    {
        var versions = new Dictionary<Guid, Dictionary<(int File, int Part), string>>();
        var directories = new Stack<string>();
        directories.Push(account);
        while (directories.Count > 0)
        {
            var directory = directories.Pop();
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.part", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ExistsWithoutLinks(path)) continue;
                    inventory.Count(StorageObjectKind.Other, new FileInfo(path).Length);
                    var relative = Path.GetRelativePath(account, path).Split(Path.DirectorySeparatorChar);
                    if (relative.Length != 4 || relative[1] != "parts" ||
                        !Guid.TryParseExact(relative[0], "D", out var versionId) ||
                        !int.TryParse(relative[2], NumberStyles.None, CultureInfo.InvariantCulture, out var fileIndex) ||
                        !int.TryParse(Path.GetFileNameWithoutExtension(relative[3]), NumberStyles.None,
                            CultureInfo.InvariantCulture, out var partIndex))
                    {
                        inventory.VerificationIssue ??= "旧材料待核对，发现无法关联到材料清单的历史分块，请核对服务器文件后重试";
                        continue;
                    }
                    if (!versions.TryGetValue(versionId, out var parts))
                        versions.Add(versionId, parts = new());
                    if (!parts.TryAdd((fileIndex, partIndex), path))
                        inventory.VerificationIssue ??= "旧材料待核对，历史分块标识重复，请核对服务器文件后重试";
                }
                foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        inventory.VerificationIssue ??= "旧材料待核对，发现无法安全扫描的链接目录，请核对服务器文件后重试";
                        continue;
                    }
                    directories.Push(child);
                }
            }
            catch (Exception error) when (StorageReadFailure(error))
            {
                inventory.VerificationIssue ??= VerificationReason(error);
            }
        }
        return versions;
    }

    private static async Task VerifyLegacyFileAsync(ManagedBinaryStore binaries, Guid userId, Guid versionId,
        int fileIndex, NoteUploadedMaterial file, List<(int Part, string Path)> old, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var paths = old.ToDictionary(item => item.Part, item => item.Path);
        for (var part = 0; part < PartCount(file); part++)
        {
            if (!paths.TryGetValue(part, out var path))
                path = binaries.ObjectPath(userId, ManagedBinaryStore.NoteParts, versionId, PartKey(fileIndex, part));
            await using var stream = File.OpenRead(path);
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0) hash.AppendData(buffer, 0, read);
        }
        if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Legacy material checksum mismatch");
    }
}
