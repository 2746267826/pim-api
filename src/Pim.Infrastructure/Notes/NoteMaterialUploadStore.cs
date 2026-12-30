using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.IO.Compression;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Storage;

namespace Pim.Infrastructure.Notes;

/// <summary>Sort keys accepted by the native-note list endpoint.</summary>
public enum NativeNoteSort
{
    RecentEdited = 0,
    RecentCreated = 1
}

/// <summary>Immutable, account-isolated material versions on the server's persistent data volume.</summary>
public sealed partial class NoteMaterialUploadStore(IOptions<NoteMaterialUploadOptions> options, TimeProvider? clock = null, ManagedBinaryStore? binaries = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly NoteMaterialUploadOptions ReadLimits = new()
    { MaxVersionBytes = 64L * 1024 * 1024 * 1024, MaxUserReservedBytes = 64L * 1024 * 1024 * 1024, MaxFiles = 100_000 };
    private readonly NoteMaterialUploadOptions _options = options.Value;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ManagedBinaryStore _binaries = (binaries ?? new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
    {
        Root = Path.Combine(options.Value.StorageRoot, "binary"),
        MaxUserBytes = options.Value.MaxUserReservedBytes
    }), options, clock)).UseNoteStorage(options.Value);
    private readonly NoteAudioDecoder _audioDecoder = new(options.Value);
    // Fixed stripes keep the process-local gate set bounded; a collision only serializes two
    // unrelated decodes, which is safe because the decoder already has a process-wide cap.
    private const int AudioDecodeGateSlots = 64;
    private readonly SemaphoreSlim[] _audioDecodeGates = Enumerable.Range(0, AudioDecodeGateSlots)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly BoundedLruCache<string, string> _verifiedFiles =
        new(Math.Max(1, options.Value.VerifiedFileCacheMaxEntries), StringComparer.Ordinal);
    private readonly object _audioPruneLock = new();
    private DateTimeOffset _nextAudioPruneAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan AudioPruneInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AudioWorkMaxAge = TimeSpan.FromHours(1);

    public NoteMaterialUploadLimitsDto Limits => new(NoteMaterialUploadOptions.PartSizeBytes, NoteMaterialUploadOptions.MaxMetadataCharacters,
        _options.MaxVersionBytes, _options.MaxUserReservedBytes, _options.MaxFiles,
        _options.MaxPendingVersions, _options.MaxVersionsPerUser, _options.UploadExpiryHours);
    public static IReadOnlyList<string> DownloadContentTypes { get; } =
    [
        "audio/wav", "audio/ogg", "image/png", "image/jpeg", "image/webp",
        "application/json", "text/markdown; charset=utf-8", "application/octet-stream"
    ];
    public static string ContentType(string path) => NoteAudioFormats.ContentType(path);

    internal int VerifiedFileCacheCount => _verifiedFiles.Count;
    internal int AudioDecodeGateSlotCount => _audioDecodeGates.Length;

    internal async Task<byte[]> DecodeConnectionTestOpusToWavAsync(byte[] source,
        long maximumSamples, CancellationToken ct)
    {
        if (source.Length == 0 || maximumSamples <= 0 ||
            source.Length > NoteAudioFormats.MaxOpusFileBytes)
            throw new DomainException(40001, "内置 Ogg 测试样例大小或样本上限无效");

        var path = Path.Combine(Path.GetTempPath(),
            "pim-j08-audio-" + Guid.NewGuid().ToString("N") + ".ogg");
        var settings = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows())
            settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try
        {
            await using (var file = new FileStream(path, settings))
            {
                await file.WriteAsync(source, ct);
                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true);
            }

            using var pcm = new MemoryStream();
            var pcmLength = await _audioDecoder.DecodeOpusFileToPcmAsync(path, pcm,
                maximumSamples, ct);
            var pcmBytes = checked((int)pcmLength);
            var wave = new byte[checked(44 + pcmBytes)];
            NoteAudioFormats.WriteWavHeader(wave, pcmBytes);
            pcm.GetBuffer().AsSpan(0, pcmBytes).CopyTo(wave.AsSpan(44));
            return wave;
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public async Task<NoteMaterialUploadDto> BeginAsync(Guid userId, BeginNoteMaterialUploadRequest request, CancellationToken ct = default)
    {
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        var requestJson = JsonSerializer.Serialize(request, Json);
        var fingerprint = NoteMaterialManifestValidator.Hash(requestJson);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RejectPurgedNote(ledger, request.NoteId);
        RequireActive(ledger, request.NoteId, "创建材料版本");
        var key = Key(request.VersionId);
        if (ledger.Versions.TryGetValue(key, out var existing))
        {
            if (existing.Fingerprint != fingerprint) throw Conflict("同一材料版本已经绑定到另一份固定输入，原版本保留");
            if (existing.Phase == "Failed")
            {
                if (ledger.Versions.Values.Count(item => item.Phase == "Uploading") >=
                    _options.MaxPendingVersions)
                    throw new DomainException(41301, "服务器待上传数量已达上限，请稍后重试；本机原稿保留");

                existing = existing with
                {
                    Phase = "Uploading",
                    ExpiresAt = _clock.GetUtcNow().AddHours(_options.UploadExpiryHours),
                    FailureReason = null,
                    FailedAt = null,
                };
                ledger.Versions[key] = existing;
                await ReserveVersionAsync(userId, ledger, request.VersionId, files, ct);
            }
            return await DescribeAsync(userId, request.VersionId, existing, ledger, files, ct);
        }
        if (request.FolderId is { } requestedFolder && requestedFolder != Guid.Empty &&
            !ledger.Folders.ContainsKey(Key(requestedFolder)))
            throw new DomainException(40401, "目标目录不存在");
        var total = files.Sum(file => file.SizeBytes);
        if (total > _options.MaxVersionBytes || files.Count > _options.MaxFiles)
            throw new DomainException(41301, "本次材料超过服务器单版本容量或数量上限");
        if (ledger.Versions.Count >= _options.MaxVersionsPerUser ||
            ledger.Versions.Values.Count(item => item.Phase == "Uploading") >= _options.MaxPendingVersions)
            throw new DomainException(41301, "服务器笔记存储配额或待上传数量已达上限，请清理后重试；本机原稿保留");
        var folder = VersionFolder(userId, request.VersionId);
        Directory.CreateDirectory(folder);
        var header = Path.Combine(folder, "request.json");
        if (File.Exists(header))
        {
            // Recover a request whose header was persisted just before its ledger entry.
            var orphan = await ReadAsync<BeginNoteMaterialUploadRequest>(header, ct);
            if (NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(orphan, Json)) != fingerprint)
                throw Conflict("服务器保留了同标识的另一份材料，不能覆盖");
        }
        else await WriteAsync(header, request, ct);
        var now = _clock.GetUtcNow();
        var entry = new StoredVersion(request.NoteId, request.BaseVersionId, fingerprint, total,
            now, now.AddHours(_options.UploadExpiryHours), "Uploading", RequestedFolderId: request.FolderId);
        ledger.Versions.Add(key, entry);
        await ReserveVersionAsync(userId, ledger, request.VersionId, files, ct);
        return await DescribeAsync(userId, request.VersionId, entry, ledger, files, ct);
    }

    public async Task<NoteMaterialUploadDto> FailAsync(Guid userId, Guid versionId, string? reason,
        CancellationToken ct = default)
    {
        if (reason is { Length: > 2048 }) throw Invalid("上传失败原因超过长度上限");

        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "标记材料上传失败");
        if (entry.Phase == "Failed")
            return await DescribeCurrentVersionAsync(userId, versionId, entry, ledger, ct);
        if (entry.Phase != "Uploading")
            throw Conflict("完整材料版本不能标记为上传失败");

        var failed = entry with
        {
            Phase = "Failed",
            FailureReason = NormalizeFailureReason(reason),
            FailedAt = _clock.GetUtcNow(),
        };
        ledger.Versions[Key(versionId)] = failed;
        await SaveLedgerAsync(userId, ledger, ct);
        return await DescribeCurrentVersionAsync(userId, versionId, failed, ledger, ct);
    }

    private async Task<NoteMaterialUploadDto> DescribeCurrentVersionAsync(Guid userId, Guid versionId,
        StoredVersion entry, Ledger ledger, CancellationToken ct)
    {
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        return await DescribeAsync(userId, versionId, entry, ledger, files, ct);
    }

    public Task<NoteMaterialVersionDto> GetAsync(Guid userId, Guid versionId,
        CancellationToken ct = default) =>
        GetCoreAsync(userId, versionId, allowRecycled: false, ct);

    /// <summary>Reads a known version for its owner. Processing and mutation paths use GetAsync.</summary>
    public Task<NoteMaterialVersionDto> GetForReadOnlyAsync(Guid userId, Guid versionId,
        CancellationToken ct = default) =>
        GetCoreAsync(userId, versionId, allowRecycled: true, ct);

    public async Task<string> GetVersionTitleAsync(Guid userId, Guid versionId, CancellationToken ct = default)
    {
        var version = await GetForReadOnlyAsync(userId, versionId, ct);
        return ReadTitle(version.InputJson);
    }

    public Task<NoteMaterialVersionDto> GetForMcpAsync(Guid userId, Guid versionId,
        CancellationToken ct = default) =>
        GetForReadOnlyAsync(userId, versionId, ct);

    private async Task<NoteMaterialVersionDto> GetCoreAsync(Guid userId, Guid versionId,
        bool allowRecycled, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var entry = Find(ledger, versionId);
        if (!allowRecycled) RequireActive(ledger, entry.NoteId, "读取材料版本");
        else RejectPurgedNote(ledger, entry.NoteId);
        if (!entry.ContentClockResolved)
        {
            entry = await ResolveContentClockAsync(userId, ledger, versionId, ct);
            await SaveLedgerAsync(userId, ledger, ct);
        }
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        return new(await DescribeAsync(userId, versionId, entry, ledger, files, ct), request.InputJson, request.ManifestJson);
    }

    public async Task<NativeNotePageDto> ListNativeNotesAsync(
        Guid userId,
        int offset,
        int limit,
        NativeNoteSort sort,
        Func<Guid, Guid, Guid, CancellationToken, Task<NativeNoteProcessingSummaryDto>> processing,
        CancellationToken ct = default)
        => await ListNativeNotesAsync(userId, offset, limit, sort, null, processing, ct);

    public async Task<NativeNotePageDto> ListNativeNotesAsync(
        Guid userId,
        int offset,
        int limit,
        NativeNoteSort sort,
        string? cursor,
        Func<Guid, Guid, Guid, CancellationToken, Task<NativeNoteProcessingSummaryDto>> processing,
        CancellationToken ct = default)
    {
        var notes = await ReadListPageAsync(userId, offset, limit, sort, cursor, ct);
        var items = new List<NativeNoteSummaryDto>(notes.Items.Count);
        foreach (var item in notes.Items)
        {
            var status = await processing(userId, item.NoteId, item.VersionId, ct);
            items.Add(new(item.NoteId, item.Title, item.VersionId, item.HasConflict,
                item.CreatedAt, item.LastModifiedAt, item.Audio, status, item.IsPinned, item.IsFavorite));
        }
        return new(notes.Total, notes.Offset, items, notes.NextCursor);
    }

    internal sealed record NativeNoteListEntry(
        Guid NoteId,
        string Title,
        Guid VersionId,
        bool HasConflict,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastModifiedAt,
        NativeNoteRecordingSummaryDto Audio,
        bool IsPinned = false,
        bool IsFavorite = false);

    internal sealed record NativeNoteListPage(
        int Total,
        int Offset,
        IReadOnlyList<NativeNoteListEntry> Items,
        string? NextCursor = null);

    internal async Task<NativeNoteListPage> ListForProcessingAsync(
        Guid userId, int offset, int limit, CancellationToken ct = default)
        => await ReadListPageAsync(userId, offset, limit, NativeNoteSort.RecentEdited, null, ct);

    internal async Task<NativeNoteListPage> ListForProcessingAsync(
        Guid userId, int offset, int limit, NativeNoteSort sort, CancellationToken ct = default)
        => await ReadListPageAsync(userId, offset, limit, sort, null, ct);

    private async Task<NativeNoteListPage> ReadListPageAsync(
        Guid userId, int offset, int limit, NativeNoteSort sort, string? cursor, CancellationToken ct)
    {
        // This path resolves and persists content clocks, so every entry point (public list,
        // processing dispatch, tests) must serialize on the account transaction lock.
        await using var lease = await LockAsync(userId, ct);
        if (offset < 0 || offset > _options.MaxVersionsPerUser || limit is < 1 or > 50)
            throw Invalid("笔记分页范围无效，单页最多50篇且起始位置不得超过账号版本上限");
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var conflicts = ledger.Versions.Values.Where(item => item.Phase == "Conflict" || item.HasConflict)
            .Select(item => item.NoteId).ToHashSet();
        var candidates = ledger.Heads.Select(head =>
            (Head: head, Parsed: Guid.TryParseExact(head.Key, "D", out var noteId) ? noteId : Guid.Empty))
            .Where(item => item.Parsed != Guid.Empty &&
                ledger.Versions.TryGetValue(Key(item.Head.Value), out var version) &&
                version.NoteId == item.Parsed && version.Phase == "Uploaded" &&
                !IsRecycled(ledger, item.Parsed) && !IsInDeletedFolder(ledger, item.Parsed))
            .Select(item => (NoteId: item.Parsed, VersionId: item.Head.Value, Entry: ledger.Versions[Key(item.Head.Value)],
                HasConflict: conflicts.Contains(item.Parsed))).ToArray();
        var ledgerChanged = false;
        foreach (var item in candidates)
        {
            if (item.Entry.ContentClockResolved) continue;
            await ResolveContentClockAsync(userId, ledger, item.VersionId, ct);
            ledgerChanged = true;
        }
        if (ledgerChanged) await SaveLedgerAsync(userId, ledger, ct);
        var order = sort == NativeNoteSort.RecentCreated
            ? NoteListPaging.RecentCreated
            : NoteListPaging.RecentEdited;
        var rows = candidates.Select(item =>
        {
            var entry = ledger.Versions[Key(item.VersionId)];
            var noteCreatedAtMillis = NoteCreationKey(entry);
            return (Value: (item.NoteId, item.VersionId, Entry: entry, item.HasConflict),
                Key: NoteListPaging.KeyFor(order, noteCreatedAtMillis, entry.ContentSavedAtMillis, item.NoteId));
        }).ToArray();
        // 续读游标绑定本次可见集合（笔记身份 + 当前版本）的确定性指纹：
        // 页间增删或当前版本变化时返回 409 明确重开，而不是静默跳过/重复。
        var fingerprint = NoteListPaging.Fingerprint(
            candidates.Select(item => (item.NoteId, item.VersionId)));
        var window = NoteListPaging.Read(order, userId, fingerprint, rows, offset, limit, cursor);
        var page = new List<NativeNoteListEntry>();
        foreach (var item in window.Items)
        {
            var request = await RequestAsync(userId, item.VersionId, ct);
            _ = NoteMaterialManifestValidator.Validate(request, ReadLimits);
            var value = ReadMetadata(request.InputJson);
            page.Add(new(item.NoteId, CurrentTitle(ledger, item.NoteId, value.Title), item.VersionId, item.HasConflict,
                value.CreatedAt,
                item.Entry.ContentSavedAtMillis is { } millis
                    ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                    : null,
                value.Audio, ledger.PinnedNotes.Contains(item.NoteId), ledger.FavoriteNotes.Contains(item.NoteId)));
        }
        return new(window.Total, offset, page, window.NextCursor);
    }

    // The ledger's CreatedAt is the server accept time, not the note creation time. Ordering and
    // the unknown-edit fallback both compare the note's own creation clock.
    private static long NoteCreationKey(StoredVersion entry) =>
        entry.NoteCreatedAtMillis ?? entry.CreatedAt.ToUnixTimeMilliseconds();

    internal async Task<IReadOnlyList<NativeNoteSearchSource>> ListSearchSourcesAsync(
        Guid userId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var result = new List<NativeNoteSearchSource>();
        var ledgerChanged = false;
        foreach (var head in ledger.Heads)
        {
            if (!Guid.TryParseExact(head.Key, "D", out var noteId)) continue;
            if (IsRecycled(ledger, noteId) || IsInDeletedFolder(ledger, noteId)) continue;
            if (!ledger.Versions.TryGetValue(Key(head.Value), out var version) ||
                version.NoteId != noteId || version.Phase != "Uploaded")
                continue;
            if (!version.ContentClockResolved)
            {
                version = await ResolveContentClockAsync(userId, ledger, head.Value, ct);
                ledgerChanged = true;
            }
            var request = await RequestAsync(userId, head.Value, ct);
            ledgerChanged |= ApplyGeneratedTags(ledger, noteId, request.InputJson);
            result.Add(new NativeNoteSearchSource(noteId, head.Value, request.InputJson,
                version.ContentSavedAtMillis, version.CreatedAt, true, false,
                TagSummaries(ledger, noteId).Select(tag => tag.Name).ToArray(),
                ledger.PinnedNotes.Contains(noteId), ledger.FavoriteNotes.Contains(noteId),
                FolderPath(ledger, NoteFolderId(ledger, noteId)),
                ledger.Titles.GetValueOrDefault(Key(noteId))?.Title));
            // A conflict version is a pending candidate that the user can still search. It is
            // never the note's current content and never replaces the head for display metadata.
            foreach (var (pendingKey, conflict) in ledger.Versions
                         .Where(item => item.Value.NoteId == noteId &&
                             item.Value.Phase == "Conflict")
                         .OrderByDescending(item => item.Value.CreatedAt))
            {
                if (!Guid.TryParseExact(pendingKey, "D", out var pendingVersionId)) continue;
                var pending = conflict;
                if (!pending.ContentClockResolved)
                {
                    pending = await ResolveContentClockAsync(userId, ledger,
                        pendingVersionId, ct);
                    ledgerChanged = true;
                }
                var pendingRequest = await RequestAsync(userId, pendingVersionId, ct);
                result.Add(new NativeNoteSearchSource(noteId, pendingVersionId,
                    pendingRequest.InputJson, pending.ContentSavedAtMillis,
                    pending.CreatedAt, false, true,
                    TagSummaries(ledger, noteId).Select(tag => tag.Name).ToArray(),
                    ledger.PinnedNotes.Contains(noteId), ledger.FavoriteNotes.Contains(noteId),
                    FolderPath(ledger, NoteFolderId(ledger, noteId))));
            }
        }
        if (ledgerChanged) await SaveLedgerAsync(userId, ledger, ct);
        return result;
    }

    /// <summary>
    /// Resolves (once) which content save clock a stored version can prove. Same-content
    /// repackages inherit the base version's value — including "unknown" — so neither the
    /// package root nor the accept time can ever become the edit time.
    /// </summary>
    private async Task<StoredVersion> ResolveContentClockAsync(
        Guid userId, Ledger ledger, Guid versionId, CancellationToken ct)
    {
        var entry = Find(ledger, versionId);
        if (entry.ContentClockResolved) return entry;
        var request = await RequestAsync(userId, versionId, ct);
        _ = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        var metadata = ReadMetadata(request.InputJson);
        using var document = JsonDocument.Parse(request.InputJson);
        var note = document.RootElement.GetProperty("note");
        var revision = note.GetProperty("revision").GetInt64();
        var candidate = CandidateContentSavedAtMillis(note,
            metadata.CreatedAt.ToUnixTimeMilliseconds(), entry.CreatedAt);
        // A revision-0 first upload with no candidate is a note this server created itself, so
        // its creation moment is the only content save that ever happened. Anything edited
        // before the first upload (revision >= 1) has no trustworthy clock and stays unknown.
        var resolved = candidate ?? (entry.BaseVersionId is null && revision == 0
            ? metadata.CreatedAt.ToUnixTimeMilliseconds()
            : (long?)null);
        if (entry.BaseVersionId is { } baseId && ledger.Versions.ContainsKey(Key(baseId)))
        {
            // Resolve the base first (a no-op when already resolved) so a same-content repackage
            // inherits the trusted value — or the trusted "unknown" — even across restarts.
            var baseEntry = await ResolveContentClockAsync(userId, ledger, baseId, ct);
            if (baseEntry.ContentFingerprint == metadata.ContentFingerprint)
                resolved = baseEntry.ContentSavedAtMillis;
            else if (baseEntry.ContentSavedAtMillis is { } previous && candidate <= previous)
            {
                // The content changed but the candidate is not newer than the previous trusted
                // save, so it cannot be attributed to this save: the old client copied a stale
                // value. Only a candidate strictly after the known save proves this edit.
                resolved = null;
                // WPF emits an unattached photo as a final photo block. Inserting the same
                // photo at that boundary adds a blank line even within the same save.
                if (candidate == previous && baseEntry.ContentFingerprint ==
                    ContentFingerprint(note, document.RootElement.GetProperty("recordings"), ignorePhotoCardSeparator: true))
                {
                    var baseRequest = await RequestAsync(userId, baseId, ct);
                    using var baseDocument = JsonDocument.Parse(baseRequest.InputJson);
                    if (baseDocument.RootElement.GetProperty("note").GetProperty("revision").GetInt64() == revision)
                        resolved = previous;
                }
            }
        }
        entry = entry with
        {
            ContentSavedAtMillis = resolved, ContentFingerprint = metadata.ContentFingerprint,
            ContentClockResolved = true, NoteCreatedAtMillis = metadata.CreatedAt.ToUnixTimeMilliseconds()
        };
        ledger.Versions[Key(versionId)] = entry;
        return entry;
    }

    /// <summary>
    /// Builds one immutable merged current version when a confirmed candidate contains edits
    /// that are compatible with the current version: a field or block is absorbed only when the
    /// candidate changed it relative to the common base and the current version did not. Blocks
    /// changed by both sides keep the current text. Original packages are never rewritten.
    /// </summary>
    private async Task<(Guid VersionId, StoredVersion Entry)?> TryCreateCompatibleMergeAsync(
        Guid userId, Ledger ledger, Guid candidateVersionId, StoredVersion currentEntry,
        StoredVersion candidateEntry, Guid expectedCurrentVersionId, CancellationToken ct)
    {
        if (candidateEntry.BaseVersionId is not { } baseVersionId ||
            !ledger.Versions.TryGetValue(Key(baseVersionId), out var baseEntry) ||
            baseEntry.NoteId != candidateEntry.NoteId ||
            currentEntry.NoteId != candidateEntry.NoteId)
            return null;
        var currentVersionId = Current(ledger, candidateEntry.NoteId);
        if (currentVersionId is null || currentVersionId != expectedCurrentVersionId)
            return null;
        // A migrated ledger may still carry an unresolved clock for either side. Resolve them
        // first so the merged version inherits the trusted save and note-creation instants.
        if (!candidateEntry.ContentClockResolved)
            candidateEntry = await ResolveContentClockAsync(userId, ledger, candidateVersionId, ct);
        if (!currentEntry.ContentClockResolved)
            currentEntry = await ResolveContentClockAsync(userId, ledger, currentVersionId.Value, ct);

        var baseRequest = await RequestAsync(userId, baseVersionId, ct);
        var currentRequest = await RequestAsync(userId, currentVersionId.Value, ct);
        var candidateRequest = await RequestAsync(userId, candidateVersionId, ct);

        var baseRoot = JsonNode.Parse(baseRequest.InputJson)?.AsObject()
            ?? throw new InvalidDataException("Invalid base material metadata");
        var currentRoot = JsonNode.Parse(currentRequest.InputJson)?.AsObject()
            ?? throw new InvalidDataException("Invalid current material metadata");
        var candidateRoot = JsonNode.Parse(candidateRequest.InputJson)?.AsObject()
            ?? throw new InvalidDataException("Invalid candidate material metadata");
        var baseNote = baseRoot["note"]?.AsObject()
            ?? throw new InvalidDataException("Invalid base note metadata");
        var currentNote = currentRoot["note"]?.AsObject()
            ?? throw new InvalidDataException("Invalid current note metadata");
        var candidateNote = candidateRoot["note"]?.AsObject()
            ?? throw new InvalidDataException("Invalid candidate note metadata");

        var now = _clock.GetUtcNow();
        var nowMillis = now.ToUnixTimeMilliseconds();
        // Confirming a candidate is not a new user save. The merged content becomes current at
        // the candidate's trusted save clock (or unknown), never at the confirmation instant.
        var merged = MergeCompatibleNote(baseNote, currentNote, candidateNote,
            candidateEntry.ContentSavedAtMillis);
        if (merged is null) return null;

        var newVersionId = Guid.NewGuid();
        currentRoot["schemaVersion"] = 1;
        currentRoot["id"] = newVersionId.ToString("D");
        currentRoot["createdAtMillis"] = nowMillis;
        var mergedRecordings = SelectMergedRecordings(merged.Value.Note, currentRoot, candidateRoot);
        currentRoot["note"] = merged.Value.Note;
        var recordings = new JsonArray();
        foreach (var recording in mergedRecordings)
            recordings.Add(recording.Value.DeepClone());
        currentRoot["recordings"] = recordings;
        var inputJson = currentRoot.ToJsonString();

        var currentFiles = NoteMaterialManifestValidator.Validate(currentRequest, ReadLimits);
        var candidateFiles = NoteMaterialManifestValidator.Validate(candidateRequest, ReadLimits);
        var currentByPath = currentFiles.Select((file, index) => (File: file, Index: index))
            .ToDictionary(item => item.File.Path, StringComparer.Ordinal);
        var candidateByPath = candidateFiles.Select((file, index) => (File: file, Index: index))
            .ToDictionary(item => item.File.Path, StringComparer.Ordinal);
        var noteNode = merged.Value.Note;
        var noteJson = noteNode.ToJsonString();
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdown = BuildMergedMarkdown(noteNode);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        var manifestFiles = new List<MergeMaterialFile>
        {
            new("note.json", "Document", NoteMaterialManifestValidator.Hash(noteJson),
                noteBytes.LongLength, null, null, null, null, null, noteBytes),
            new("document.md", "Markdown", NoteMaterialManifestValidator.Hash(markdown),
                markdownBytes.LongLength, null, null, null, null, null, markdownBytes),
        };
        var expectedPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "note.json", "document.md",
        };
        bool AddSourceMaterial(string path, string? sha, string blockId, string kind)
        {
            if (!expectedPaths.Add(path))
            {
                if (kind != "Photo" && kind != "PhotoOriginal") return false;
                var existingIndex = manifestFiles.FindIndex(file => file.Path == path);
                if (existingIndex < 0) return false;
                var existing = manifestFiles[existingIndex];
                if (existing.Kind != kind || (sha is not null && existing.Sha256 != sha)) return false;
                manifestFiles[existingIndex] = existing with { BlockId = null };
                return true;
            }

            Guid sourceVersionId;
            (NoteUploadedMaterial File, int Index) source;
            if (TryFindMaterialFile(path, sha, currentByPath, out source))
                sourceVersionId = currentVersionId.Value;
            else if (TryFindMaterialFile(path, sha, candidateByPath, out source))
                sourceVersionId = candidateVersionId;
            else
                throw new DomainException(40901, "候选兼容材料缺少原始文件，双方原包仍保留");

            manifestFiles.Add(new(path, source.File.Kind, source.File.Sha256, source.File.SizeBytes,
                blockId, source.File.RecordingId, source.File.Segment, source.File.ChunkIndex,
                source.File.Samples, null, source.File, source.Index, sourceVersionId));
            return true;
        }
        foreach (var block in noteNode["blocks"]!.AsArray())
        {
            var blockObject = block?.AsObject()
                ?? throw new InvalidDataException("Invalid merged note block");
            var kind = StringAt(blockObject, "kind");
            var blockId = StringAt(blockObject, "id");
            if (kind == "markdown") continue;
            if (kind == "audio")
            {
                // Audio blocks are represented by their recording marker in document.md.
                // Their RecordingManifest and AudioChunk files are copied below from the
                // recording selection, so they must not be treated as image materials here.
                _ = Guid.Parse(StringAt(blockObject, "recordingId"));
                continue;
            }
            string path;
            string? sha = null;
            if (kind == "photo")
            {
                var assetId = Guid.Parse(StringAt(blockObject, "assetId"));
                var extension = StringAt(blockObject, "mimeType") switch
                {
                    "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
                    _ => throw new InvalidDataException("Invalid merged photo type"),
                };
                path = $"assets/{assetId:D}.{extension}";
                sha = StringAt(blockObject, "sha256");
            }
            else if (kind == "ink")
            {
                if (IsPreviewUnavailable(blockObject)) continue;
                var ink = blockObject["ink"] ?? throw new InvalidDataException("Invalid merged ink block");
                path = $"assets/{blockId}-{NoteMaterialManifestValidator.Hash(ink.ToJsonString())}.png";
            }
            else
            {
                throw new InvalidDataException("Invalid merged block kind");
            }
            var kindToAdd = kind == "photo" ? "Photo" : "InkPreview";
            if (!AddSourceMaterial(path, sha, blockId, kindToAdd)) return null;
            if (kind == "photo" && blockObject.TryGetPropertyValue("originalAssetId", out var originalAssetNode) &&
                originalAssetNode is not null)
            {
                var originalAssetId = Guid.Parse(StringAt(blockObject, "originalAssetId"));
                var originalExtension = StringAt(blockObject, "originalMimeType") switch
                {
                    "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
                    _ => throw new InvalidDataException("Invalid merged photo original type"),
                };
                var originalPath = $"originals/{originalAssetId:D}.{originalExtension}";
                if (!AddSourceMaterial(originalPath, StringAt(blockObject, "originalSha256"),
                        blockId, "PhotoOriginal"))
                    return null;
            }
        }
        foreach (var recording in mergedRecordings)
        {
            var sourceFiles = recording.FromCandidate ? candidateByPath : currentByPath;
            var recordingId = recording.Id.ToString("D");
            foreach (var source in sourceFiles.Values.Where(item =>
                         item.File.RecordingId == recordingId &&
                         item.File.Kind is "RecordingManifest" or "AudioChunk"))
            {
                if (!expectedPaths.Add(source.File.Path)) continue;
                manifestFiles.Add(new(source.File.Path, source.File.Kind, source.File.Sha256,
                    source.File.SizeBytes, source.File.BlockId, source.File.RecordingId,
                    source.File.Segment, source.File.ChunkIndex, source.File.Samples, null,
                    source.File, source.Index, recording.FromCandidate ? candidateVersionId : currentVersionId.Value));
            }
        }

        var total = manifestFiles.Sum(file => file.SizeBytes);
        if (total > _options.MaxVersionBytes || manifestFiles.Count > _options.MaxFiles ||
            ledger.Versions.Count >= _options.MaxVersionsPerUser)
            throw new DomainException(41301, "服务器笔记存储配额不足，无法写入兼容版本；双方原包仍保留");

        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = newVersionId.ToString("D"),
            noteId = candidateEntry.NoteId.ToString("D"),
            revision = merged.Value.Revision,
            inputSha256 = NoteMaterialManifestValidator.Hash(inputJson),
            files = manifestFiles.Select(file => new
            {
                path = file.Path,
                kind = file.Kind,
                sha256 = file.Sha256,
                sizeBytes = file.SizeBytes,
                blockId = file.BlockId,
                recordingId = file.RecordingId,
                segment = file.Segment,
                chunkIndex = file.ChunkIndex,
                samples = file.Samples,
            }).ToArray(),
        }, Json);
        var request = new BeginNoteMaterialUploadRequest(newVersionId, candidateEntry.NoteId,
            currentVersionId.Value, inputJson, manifestJson, true);
        // The merged manifest and note must agree before any part is written. In
        // particular, a relabelled photo/ink block has to carry the merged block id,
        // not the id of the source version it was copied from.
        var mergedFiles = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, Json));
        try
        {
            Directory.CreateDirectory(VersionFolder(userId, newVersionId));
            for (var index = 0; index < manifestFiles.Count; index++)
            {
                var file = manifestFiles[index];
                for (var part = 0; part < PartCount(file.SizeBytes); part++)
                {
                    ct.ThrowIfCancellationRequested();
                    var length = PartLength(file.SizeBytes, part);
                    await using var content = file.Generated is { } generated
                        ? new MemoryStream(generated,
                            checked((int)((long)part * NoteMaterialUploadOptions.PartSizeBytes)),
                            checked((int)length), writable: false)
                        : await OpenMergeSourcePartAsync(userId, file, part, length, ct);
                    var hash = await HashAsync(content, ct);
                    content.Position = 0;
                    await _binaries.PutAsync(userId, ManagedBinaryStore.NoteParts, newVersionId, content,
                        length, ct, PartKey(index, part), hash);
                }
            }
            await WriteAsync(Path.Combine(VersionFolder(userId, newVersionId), "request.json"), request, ct);
            for (var index = 0; index < mergedFiles.Count; index++)
                await VerifyFileAsync(userId, newVersionId, index, mergedFiles[index], ct);
            var metadata = ReadMetadata(inputJson);
            var entry = new StoredVersion(candidateEntry.NoteId, currentVersionId.Value,
                fingerprint, total, now, now.AddHours(_options.UploadExpiryHours), "Uploaded",
                ContentSavedAtMillis: candidateEntry.ContentSavedAtMillis,
                ContentFingerprint: metadata.ContentFingerprint,
                ContentClockResolved: true,
                NoteCreatedAtMillis: currentEntry.NoteCreatedAtMillis ??
                    metadata.CreatedAt.ToUnixTimeMilliseconds());
            return (newVersionId, entry);
        }
        catch
        {
            await DeleteUnpublishedMergeAsync(userId, newVersionId);
            throw;
        }
    }

    private async Task DeleteUnpublishedMergeAsync(Guid userId, Guid versionId)
    {
        try { DeleteFolder(VersionFolder(userId, versionId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            await _binaries.DeleteCollectionAsync(userId, ManagedBinaryStore.NoteParts,
                versionId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool TryFindMaterialFile(string path, string? sha,
        IReadOnlyDictionary<string, (NoteUploadedMaterial File, int Index)> byPath,
        out (NoteUploadedMaterial File, int Index) source)
    {
        if (byPath.TryGetValue(path, out source) &&
            (sha is null || string.Equals(source.File.Sha256, sha, StringComparison.Ordinal)))
            return true;
        source = default;
        return false;
    }

    private static void ValidatePhotoOriginalContinuity(JsonObject sourceNote, JsonObject targetNote)
    {
        var sourceBlocks = BlocksById(sourceNote);
        var targetBlocks = BlocksById(targetNote);
        foreach (var (blockId, sourceBlock) in sourceBlocks)
        {
            if (sourceBlock is null || OptionalStringAt(sourceBlock, "kind") != "photo" ||
                !targetBlocks.TryGetValue(blockId, out var targetBlock) || targetBlock is null ||
                OptionalStringAt(targetBlock, "kind") != "photo")
                continue;

            var sourceAssetId = StringAt(sourceBlock, "assetId");
            var sourceMimeType = StringAt(sourceBlock, "mimeType");
            var sourceSha256 = StringAt(sourceBlock, "sha256");
            var targetAssetId = StringAt(targetBlock, "assetId");
            var targetMimeType = StringAt(targetBlock, "mimeType");
            var targetSha256 = StringAt(targetBlock, "sha256");
            var sourceOriginalAssetId = OptionalStringAt(sourceBlock, "originalAssetId");
            var sourceOriginalMimeType = OptionalStringAt(sourceBlock, "originalMimeType");
            var sourceOriginalSha256 = OptionalStringAt(sourceBlock, "originalSha256");
            var targetOriginalAssetId = OptionalStringAt(targetBlock, "originalAssetId");
            var targetOriginalMimeType = OptionalStringAt(targetBlock, "originalMimeType");
            var targetOriginalSha256 = OptionalStringAt(targetBlock, "originalSha256");
            var sourceHasOriginal = sourceOriginalAssetId is not null;
            var originalMatches = sourceOriginalAssetId == targetOriginalAssetId &&
                sourceOriginalMimeType == targetOriginalMimeType && sourceOriginalSha256 == targetOriginalSha256;
            var displayUnchanged = sourceAssetId == targetAssetId &&
                sourceMimeType == targetMimeType && sourceSha256 == targetSha256;
            var originalCapturesSourceDisplay = targetOriginalAssetId == sourceAssetId &&
                targetOriginalMimeType == sourceMimeType && targetOriginalSha256 == sourceSha256;

            if (sourceHasOriginal ? !originalMatches : !displayUnchanged && !originalCapturesSourceDisplay)
                throw Invalid("续写照片必须保留其原图；编辑照片时需将当前显示图保全为原图，已删除照片可留在历史版本");
        }
    }

    private async Task<Stream> OpenMergeSourcePartAsync(Guid userId, MergeMaterialFile file,
        int part, long length, CancellationToken ct)
    {
        if (file.SourceFile is null)
            throw new InvalidDataException("Merged material source is missing");
        await VerifyFileAsync(userId, file.SourceVersionId, file.SourceIndex, file.SourceFile, ct);
        var stream = new FileStream(PartFile(userId, file.SourceVersionId, file.SourceIndex, part),
            FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        if (stream.Length != length)
        {
            await stream.DisposeAsync();
            throw new DomainException(40901, "兼容版本来源分块缺失，双方原包仍保留");
        }
        return stream;
    }

    private static string BuildMergedMarkdown(JsonObject note)
    {
        var parts = new List<string>();
        foreach (var block in note["blocks"]!.AsArray())
        {
            var item = block?.AsObject() ?? throw new InvalidDataException("Invalid merged block");
            var kind = StringAt(item, "kind");
            if (kind == "markdown")
            {
                parts.Add(StringAt(item, "text"));
                continue;
            }
            var blockId = StringAt(item, "id");
            if (kind == "photo")
            {
                if (string.Equals(OptionalStringAt(item, "placement") ?? "inline", "inline",
                        StringComparison.Ordinal))
                {
                    var assetId = Guid.Parse(StringAt(item, "assetId"));
                    var extension = StringAt(item, "mimeType") switch
                    {
                        "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
                        _ => throw new InvalidDataException("Invalid merged photo type"),
                    };
                    parts.Add($"![照片](assets/{assetId:D}.{extension})");
                }
                continue;
            }
            if (kind == "ink")
            {
                var ink = item["ink"] ?? throw new InvalidDataException("Invalid merged ink block");
                if (IsPreviewUnavailable(item))
                    parts.Add("手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）");
                else
                    parts.Add($"![手写卡片](assets/{blockId}-{NoteMaterialManifestValidator.Hash(ink.ToJsonString())}.png)" +
                        "\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
                continue;
            }
            if (kind == "audio")
            {
                var recordingId = Guid.Parse(StringAt(item, "recordingId"));
                parts.Add($"<!-- audio-block:{blockId:D}:{recordingId:D} -->");
                continue;
            }
            throw new InvalidDataException("Invalid merged block kind");
        }
        return string.Join("\n\n", parts);
    }

    private static List<MergedRecording> SelectMergedRecordings(
        JsonObject mergedNote, JsonObject currentRoot, JsonObject candidateRoot)
    {
        var currentRecordings = RecordingsById(currentRoot["recordings"]);
        var candidateRecordings = RecordingsById(candidateRoot["recordings"]);
        var selected = currentRecordings
            .Select(item => new MergedRecording(item.Key, item.Value, FromCandidate: false))
            .ToList();
        var seen = currentRecordings.Keys.ToHashSet();
        foreach (var block in mergedNote["blocks"]!.AsArray())
        {
            var item = block?.AsObject() ?? throw new InvalidDataException("Invalid merged block");
            if (StringAt(item, "kind") != "audio") continue;
            var recordingId = Guid.Parse(StringAt(item, "recordingId"));
            if (!seen.Add(recordingId)) continue;
            if (!candidateRecordings.TryGetValue(recordingId, out var recording))
                throw new InvalidDataException("Merged audio block references a missing recording");
            selected.Add(new(recordingId, recording, FromCandidate: true));
        }
        return selected;
    }

    private static Dictionary<Guid, JsonObject> RecordingsById(JsonNode? node)
    {
        var recordings = new Dictionary<Guid, JsonObject>();
        if (node is not JsonArray array) return recordings;
        foreach (var item in array)
        {
            var recording = item?.AsObject() ?? throw new InvalidDataException("Invalid recording metadata");
            var id = Guid.Parse(StringAt(recording, "id"));
            recordings[id] = recording;
        }
        return recordings;
    }

    private static (JsonObject Note, long Revision)? MergeCompatibleNote(
        JsonObject baseNote, JsonObject currentNote, JsonObject candidateNote,
        long? contentSavedAtMillis)
    {
        var result = currentNote.DeepClone().AsObject();
        var changed = false;
        foreach (var field in new[] { "title", "summary", "overview", "tags" })
        {
            var baseValue = baseNote[field];
            var currentValue = currentNote[field];
            var candidateValue = candidateNote[field];
            var currentChanged = !JsonEquivalent(baseValue, currentValue);
            var candidateChanged = !JsonEquivalent(baseValue, candidateValue);
            if (candidateChanged && !currentChanged)
            {
                result[field] = candidateValue?.DeepClone();
                changed = true;
            }
        }

        var baseBlocks = BlocksById(baseNote);
        var currentBlocks = BlocksById(currentNote);
        var candidateBlocks = BlocksById(candidateNote);
        var currentOrder = BlockOrder(currentNote);
        var candidateOrder = BlockOrder(candidateNote);
        var selected = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var id in baseBlocks.Keys)
        {
            var baseBlock = baseBlocks[id];
            currentBlocks.TryGetValue(id, out var currentBlock);
            candidateBlocks.TryGetValue(id, out var candidateBlock);
            var currentChanged = !JsonEquivalent(baseBlock, currentBlock);
            var candidateChanged = !JsonEquivalent(baseBlock, candidateBlock);
            if (candidateChanged && !currentChanged)
            {
                selected[id] = candidateBlock is null ? null : candidateBlock.DeepClone().AsObject();
                changed = true;
            }
            else
            {
                selected[id] = currentBlock is null ? null : currentBlock.DeepClone().AsObject();
            }
        }
        foreach (var (id, block) in currentBlocks)
            if (!baseBlocks.ContainsKey(id))
                selected[id] = block.DeepClone().AsObject();

        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, block) in candidateBlocks)
        {
            if (baseBlocks.ContainsKey(id) || currentBlocks.ContainsKey(id)) continue;
            selected[id] = block.DeepClone().AsObject();
            added.Add(id);
            changed = true;
        }
        if (!changed) return null;

        var resultOrder = currentOrder
            .Where(id => selected.TryGetValue(id, out var block) && block is not null)
            .ToList();
        foreach (var id in candidateOrder.Where(added.Contains))
        {
            var candidateIndex = candidateOrder.IndexOf(id);
            var at = -1;
            for (var cursor = candidateIndex - 1; cursor >= 0; cursor--)
            {
                var prior = candidateOrder[cursor];
                var position = resultOrder.IndexOf(prior);
                if (position >= 0)
                {
                    at = position + 1;
                    break;
                }
            }
            if (at < 0)
            {
                for (var cursor = candidateIndex + 1; cursor < candidateOrder.Count; cursor++)
                {
                    var next = candidateOrder[cursor];
                    var position = resultOrder.IndexOf(next);
                    if (position >= 0)
                    {
                        at = position;
                        break;
                    }
                }
            }
            if (at < 0) at = resultOrder.Count;
            while (at < resultOrder.Count && added.Contains(resultOrder[at])) at++;
            resultOrder.Insert(at, id);
        }
        var blocks = new JsonArray();
        foreach (var id in resultOrder)
            if (selected.TryGetValue(id, out var block) && block is not null)
                blocks.Add(block.DeepClone());
        if (blocks.Count == 0) return null;
        result["blocks"] = blocks;
        result["revision"] = Math.Max(LongAt(currentNote, "revision"), LongAt(candidateNote, "revision")) + 1;
        if (contentSavedAtMillis is { } savedAt)
            result["updatedAtMillis"] = savedAt;
        else
            result.Remove("updatedAtMillis");
        return (result, LongAt(result, "revision"));
    }

    private static Dictionary<string, JsonObject?> BlocksById(JsonObject note)
    {
        var blocks = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        if (note["blocks"] is not JsonArray array) return blocks;
        foreach (var block in array)
        {
            var item = block?.AsObject();
            if (item is null) continue;
            var id = StringAt(item, "id");
            blocks[id] = item;
        }
        return blocks;
    }

    private static List<string> BlockOrder(JsonObject note)
    {
        var order = new List<string>();
        if (note["blocks"] is not JsonArray array) return order;
        foreach (var block in array)
        {
            if (block is JsonObject item) order.Add(StringAt(item, "id"));
        }
        return order;
    }

    private static bool JsonEquivalent(JsonNode? left, JsonNode? right) =>
        left is null ? right is null : right is not null && JsonNode.DeepEquals(left, right);

    private static string StringAt(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null
            ? text : throw new InvalidDataException("Invalid note metadata");

    private static string? OptionalStringAt(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsPreviewUnavailable(JsonObject item)
    {
        if (!item.TryGetPropertyValue("previewUnavailable", out var value) || value is null)
            return false;
        if (value is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out var unavailable))
            return unavailable;
        throw new InvalidDataException("Invalid ink preview state");
    }

    private static long LongAt(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;

    private static int PartCount(long sizeBytes) =>
        checked((int)((sizeBytes + NoteMaterialUploadOptions.PartSizeBytes - 1) /
            NoteMaterialUploadOptions.PartSizeBytes));

    private static long PartLength(long sizeBytes, int index) =>
        Math.Min(NoteMaterialUploadOptions.PartSizeBytes,
            sizeBytes - (long)index * NoteMaterialUploadOptions.PartSizeBytes);

    private sealed record MergeMaterialFile(string Path, string Kind, string Sha256, long SizeBytes,
        string? BlockId, string? RecordingId, int? Segment, int? ChunkIndex, long? Samples,
        byte[]? Generated, NoteUploadedMaterial? SourceFile = null, int SourceIndex = 0,
        Guid SourceVersionId = default);

    private sealed record MergedRecording(Guid Id, JsonObject Value, bool FromCandidate);

    public async Task<NoteMaterialVersionDto> GetCurrentAsync(Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "读取当前材料版本");
        var versionId = Current(ledger, noteId) ?? throw new DomainException(40401, "当前完整笔记不存在");
        var entry = Find(ledger, versionId);
        if (entry.NoteId != noteId || entry.Phase != "Uploaded")
            throw new DomainException(40401, "当前完整笔记不存在");
        if (!entry.ContentClockResolved)
        {
            entry = await ResolveContentClockAsync(userId, ledger, versionId, ct);
            await SaveLedgerAsync(userId, ledger, ct);
        }
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        _ = ReadTitle(request.InputJson);
        return new(await DescribeAsync(userId, versionId, entry, ledger, files, ct), request.InputJson, request.ManifestJson);
    }

    public async Task<NoteMaterialUploadDto> CloneAsync(Guid userId, Guid sourceVersionId,
        CloneNoteMaterialVersionRequest clone, CancellationToken ct = default)
    {
        var request = clone.Material;
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, request.NoteId, "复制材料版本");
        var sourceEntry = Find(ledger, sourceVersionId);
        if (sourceEntry.NoteId != request.NoteId) throw new DomainException(40401, "材料版本不存在或已过期");
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        if (request.FolderId is { } requestedFolder && requestedFolder != Guid.Empty &&
            !ledger.Folders.ContainsKey(Key(requestedFolder)))
            throw new DomainException(40401, "目标目录不存在");
        if (sourceVersionId == request.VersionId) throw Invalid("新材料版本必须使用新的版本标识");
        var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, Json));
        if (sourceEntry.NoteId != request.NoteId || sourceEntry.Phase != "Uploaded" ||
            Current(ledger, request.NoteId) != sourceVersionId || clone.ExpectedCurrentVersionId != sourceVersionId ||
            request.BaseVersionId != sourceVersionId)
            throw Conflict("当前材料版本已变化或来源不是当前完整版本，请重新读取后再编辑");
        var source = await RequestAsync(userId, sourceVersionId, ct);
        var sourceRoot = JsonNode.Parse(source.InputJson)?.AsObject()
            ?? throw new InvalidDataException("Invalid source material metadata");
        var targetRoot = JsonNode.Parse(request.InputJson)?.AsObject()
            ?? throw new InvalidDataException("Invalid target material metadata");
        var sourceNote = sourceRoot["note"]?.AsObject()
            ?? throw new InvalidDataException("Invalid source note metadata");
        var targetNote = targetRoot["note"]?.AsObject()
            ?? throw new InvalidDataException("Invalid target note metadata");
        ValidatePhotoOriginalContinuity(sourceNote, targetNote);
        var sourceFiles = NoteMaterialManifestValidator.Validate(source, ReadLimits);
        var sourceByPath = sourceFiles.Select((file, index) => (File: file, Index: index))
            .ToDictionary(item => item.File.Path, StringComparer.Ordinal);
        // Recordings are append-only source material across note edits. Photos and ink previews
        // are validated from the target note and may be edited or removed in a new version.
        foreach (var sourceFile in sourceFiles.Where(file => file.Kind is "AudioChunk" or "RecordingManifest"))
        {
            if (!files.Any(file => file.Path == sourceFile.Path && file.Kind == sourceFile.Kind &&
                    file.Sha256 == sourceFile.Sha256 && file.SizeBytes == sourceFile.SizeBytes &&
                    file.RecordingId == sourceFile.RecordingId && file.Segment == sourceFile.Segment &&
                    file.ChunkIndex == sourceFile.ChunkIndex && file.Samples == sourceFile.Samples &&
                    file.BlockId == sourceFile.BlockId && file.AudioFormat == sourceFile.AudioFormat))
                throw Invalid("续写材料必须完整保留原版本的录音；请从当前版本重新载入原稿");
        }
        var key = Key(request.VersionId);
        if (!ledger.Versions.TryGetValue(key, out var targetEntry))
        {
            var total = files.Sum(file => file.SizeBytes);
            if (total > _options.MaxVersionBytes || files.Count > _options.MaxFiles ||
                ledger.Versions.Count >= _options.MaxVersionsPerUser ||
                ledger.Versions.Values.Count(item => item.Phase == "Uploading") >= _options.MaxPendingVersions)
                throw new DomainException(41301, "服务器笔记存储配额或待上传数量已达上限；本机原稿保留");
            var now = _clock.GetUtcNow();
            targetEntry = new StoredVersion(request.NoteId, request.BaseVersionId, fingerprint, total, now,
                now.AddHours(_options.UploadExpiryHours), "Uploading", RequestedFolderId: request.FolderId);
            Directory.CreateDirectory(VersionFolder(userId, request.VersionId));
            await WriteAsync(Path.Combine(VersionFolder(userId, request.VersionId), "request.json"), request, ct);
            ledger.Versions.Add(key, targetEntry);
            await ReserveVersionAsync(userId, ledger, request.VersionId, files, ct);
        }
        else if (targetEntry.Fingerprint != fingerprint)
            throw Conflict("同一材料版本已经绑定到另一份固定输入，原版本保留");
        else if (targetEntry.Phase == "Failed")
        {
            if (ledger.Versions.Values.Count(item => item.Phase == "Uploading") >=
                _options.MaxPendingVersions)
                throw new DomainException(41301, "服务器待上传数量已达上限，请稍后重试；本机原稿保留");

            targetEntry = targetEntry with
            {
                Phase = "Uploading",
                ExpiresAt = _clock.GetUtcNow().AddHours(_options.UploadExpiryHours),
                FailureReason = null,
                FailedAt = null,
            };
            ledger.Versions[key] = targetEntry;
            await ReserveVersionAsync(userId, ledger, request.VersionId, files, ct);
        }

        for (var targetIndex = 0; targetIndex < files.Count; targetIndex++)
        {
            ct.ThrowIfCancellationRequested();
            var targetFile = files[targetIndex];
            var sharedPhotoReference = targetFile.Kind is "Photo" or "PhotoOriginal" &&
                targetFile.BlockId is null;
            if (!sourceByPath.TryGetValue(targetFile.Path, out var sourceFile) ||
                sourceFile.File.Kind != targetFile.Kind || sourceFile.File.Sha256 != targetFile.Sha256 ||
                sourceFile.File.SizeBytes != targetFile.SizeBytes || sourceFile.File.RecordingId != targetFile.RecordingId ||
                sourceFile.File.Segment != targetFile.Segment || sourceFile.File.ChunkIndex != targetFile.ChunkIndex ||
                sourceFile.File.Samples != targetFile.Samples ||
                (!sharedPhotoReference && sourceFile.File.BlockId != targetFile.BlockId) ||
                sourceFile.File.AudioFormat != targetFile.AudioFormat)
                continue;
            await VerifyFileAsync(userId, sourceVersionId, sourceFile.Index, sourceFile.File, ct);
            for (var partIndex = 0; partIndex < PartCount(targetFile); partIndex++)
            {
                await using var part = File.OpenRead(PartFile(userId, sourceVersionId, sourceFile.Index, partIndex));
                var expectedLength = PartLength(targetFile, partIndex);
                if (part.Length != expectedLength) throw Conflict("来源材料分块缺失或损坏，未能保全原稿");
                var partHash = await HashAsync(part, ct);
                var targetPath = PartFile(userId, request.VersionId, targetIndex, partIndex);
                if (File.Exists(targetPath))
                {
                    await using var existingPart = File.OpenRead(targetPath);
                    if (existingPart.Length != expectedLength || await HashAsync(existingPart, ct) != partHash)
                        throw Conflict("续写版本中已保存的材料分块与来源不一致，不能覆盖");
                    continue;
                }
                part.Position = 0;
                await _binaries.PutAsync(userId, ManagedBinaryStore.NoteParts, request.VersionId, part,
                    expectedLength, ct, PartKey(targetIndex, partIndex), partHash);
            }
        }
        return await DescribeAsync(userId, request.VersionId, targetEntry, ledger, files, ct);
    }

    public async Task WriteBundleAsync(Guid userId, Guid versionId, Stream output, CancellationToken ct = default)
        => await WriteBundleCoreAsync(userId, versionId, output, transcript: null, ct);

    public async Task WriteCompleteBundleAsync(Guid userId, Guid versionId,
        NoteAsrTranscriptExportResult? transcript, Stream output, CancellationToken ct = default)
        => await WriteBundleCoreAsync(userId, versionId, output, transcript, ct);

    private async Task WriteBundleCoreAsync(Guid userId, Guid versionId, Stream output,
        NoteAsrTranscriptExportResult? transcript, CancellationToken ct)
    {
        // Keep the lifecycle lock for the whole export. A per-file check would allow a purge to
        // begin after the manifest was written and leave a partial archive containing old data.
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var versionEntry = Find(ledger, versionId);
        RejectPurgedNote(ledger, versionEntry.NoteId);
        if (versionEntry.Phase is not ("Uploaded" or "Conflict"))
            throw Conflict("未完成的材料版本不能导出");
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);

        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        // The package digest is part of the MCP chunking contract. Derive every entry timestamp
        // from the immutable version instead of ZipArchive's current-time default, so exporting
        // the same version twice produces byte-identical archives.
        var timestamp = versionEntry.CreatedAt;
        await WriteMetadataAsync(archive, "material-version.json", request.InputJson,
            timestamp, ct);
        await WriteMetadataAsync(archive, "materials.json", request.ManifestJson, timestamp, ct);
        for (var index = 0; index < files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[index];
            var entry = archive.CreateEntry(file.Path, CompressionLevel.Optimal);
            entry.LastWriteTime = timestamp;
            await using var entryStream = entry.Open();
            await CopyVerifiedFileAsync(userId, versionId, index, file, entryStream, ct);
        }
        if (transcript is not null)
        {
            await WriteMetadataAsync(archive, "results/transcript.json",
                JsonSerializer.Serialize(transcript.Transcript, Json), timestamp, ct);
            await WriteMetadataAsync(archive, "results/transcript.md", transcript.Markdown,
                timestamp, ct);
        }
    }

    private static async Task WriteMetadataAsync(ZipArchive archive, string path, string value,
        DateTimeOffset timestamp, CancellationToken ct)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        entry.LastWriteTime = timestamp;
        await using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(value);
        await stream.WriteAsync(bytes, ct);
    }

    public async Task<IReadOnlyList<NoteMaterialUploadDto>> ListAsync(Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "列出材料版本");
        var result = new List<NoteMaterialUploadDto>();
        foreach (var (key, entry) in ledger.Versions.Where(item => item.Value.NoteId == noteId).OrderByDescending(item => item.Value.CreatedAt))
        {
            var versionId = Guid.ParseExact(key, "D");
            var request = await RequestAsync(userId, versionId, ct);
            result.Add(await DescribeAsync(userId, versionId, entry, ledger, NoteMaterialManifestValidator.Validate(request, ReadLimits), ct));
        }
        return result;
    }

    public Task<NoteAsrSourcesDto> ListAsrSourcesAsync(Guid owner, int offset, int limit, CancellationToken ct,
        bool includeUploading = false) =>
        ListAsrSourcesAsync(owner, offset, limit, ct, includeWithoutAudio: true, includeUploading);

    public async Task<NoteAsrSourcesSnapshotDto> ListAsrSourcesSnapshotAsync(Guid owner, int offset, int limit,
        bool includeUploading, CancellationToken ct)
    {
        using var snapshot = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        snapshot.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { owner, includeUploading }, Json));
        var page = await ListAsrSourcesAsync(owner, offset, limit, ct, includeWithoutAudio: true,
            includeUploading, snapshot);
        return new(page.Total, page.Offset, page.Items, Convert.ToHexString(snapshot.GetHashAndReset()).ToLowerInvariant());
    }

    internal async Task<NoteAsrSourcesDto> ListAsrSourcesAsync(Guid owner, int offset, int limit,
        CancellationToken ct, bool includeWithoutAudio, bool includeUploading = false, IncrementalHash? snapshot = null)
    {
        if (offset < 0 || limit is < 1 or > 50) throw Invalid("材料分页范围无效");
        await using var lease = await LockAsync(owner, ct);
        // Source listing is a pure read: never prune or replay deletions here. Expired Uploading
        // rows stay in the ledger until an existing write/maintenance path removes them.
        var ledger = await LoadLedgerAsync(owner, ct, readOnly: true);
        var now = _clock.GetUtcNow();
        var versions = ledger.Versions
            .Where(x => (x.Value.Phase != "Uploading" ||
                         (includeUploading && x.Value.ExpiresAt > now)) &&
                        !IsRecycled(ledger, x.Value.NoteId))
            .OrderByDescending(x => x.Value.CreatedAt)
            .ToArray();
        var page = new List<NoteAsrSourceDto>(limit);
        var total = 0;
        foreach (var (key, entry) in versions)
        {
            var versionId = Guid.Parse(key); var request = await RequestAsync(owner, versionId, ct);
            using var input = JsonDocument.Parse(request.InputJson);
            var recordings = input.RootElement.GetProperty("recordings");
            if (!includeWithoutAudio && recordings.GetArrayLength() == 0) continue;
            var samples = recordings.EnumerateArray().Sum(r => r.GetProperty("chunks").EnumerateArray().Sum(c => c.GetProperty("samples").GetInt64()));
            var source = new NoteAsrSourceDto(entry.NoteId, versionId,
                input.RootElement.GetProperty("note").GetProperty("title").GetString() ?? "未命名笔记",
                entry.CreatedAt, Current(ledger, entry.NoteId) == versionId, entry.Phase == "Conflict",
                recordings.GetArrayLength(), samples, NoteAsrPlan.SampleRate, entry.Phase,
                entry.FailureReason, entry.FailedAt);
            // Hash every visible row in response order, even when it falls outside the requested page.
            snapshot?.AppendData(JsonSerializer.SerializeToUtf8Bytes(source, Json));
            if (total >= offset && page.Count < limit) page.Add(source);
            total++;
        }
        return new(total, offset, page);
    }

    public async Task UploadPartAsync(Guid userId, Guid versionId, int fileIndex, int partIndex,
        string sha256, Stream body, CancellationToken ct = default)
    {
        if (!NoteMaterialManifestValidator.IsDigest(sha256)) throw Invalid("分块摘要无效");
        // Limit memory and body consumption before acquiring the account's disk transaction.
        using var content = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await body.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (content.Length + read > NoteMaterialUploadOptions.PartSizeBytes) throw new DomainException(41301, "上传分块超过上限");
            content.Write(buffer, 0, read);
        }
        var actualHash = Convert.ToHexString(SHA256.HashData(content.GetBuffer().AsSpan(0, checked((int)content.Length)))).ToLowerInvariant();
        if (actualHash != sha256) throw Invalid("上传分块摘要不匹配，请重试此分块");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "上传材料分块");
        var files = NoteMaterialManifestValidator.Validate(await RequestAsync(userId, versionId, ct), ReadLimits);
        var file = FileAt(files, fileIndex);
        if (partIndex < 0 || partIndex >= PartCount(file) || content.Length != PartLength(file, partIndex))
            throw Invalid("分块位置或长度与固定清单不一致");
        var target = PartFile(userId, versionId, fileIndex, partIndex);
        if (File.Exists(target))
        {
            await using var old = File.OpenRead(target);
            if (old.Length != content.Length || await HashAsync(old, ct) != sha256)
                throw Conflict("该位置已经保存另一份分块，不能覆盖；原材料保留");
            return;
        }
        if (entry.Phase != "Uploading") throw Conflict("完整材料版本已经固定，不能继续修改");
        content.Position = 0;
        await _binaries.PutAsync(userId, ManagedBinaryStore.NoteParts, versionId, content, content.Length, ct,
            PartKey(fileIndex, partIndex), sha256);
    }

    public Task<NoteMaterialUploadDto> CompleteAsync(Guid userId, Guid versionId,
        CancellationToken ct = default)
        => CompleteAsync(userId, versionId, makeCurrent: true, ct);

    /// <summary>
    /// Verifies and publishes a version. <paramref name="makeCurrent"/> lets the MCP package
    /// upload keep a verified version off the head (promote=false) without inventing a conflict.
    /// A real concurrent head change is still recorded as a conflict candidate.
    /// </summary>
    public async Task<NoteMaterialUploadDto> CompleteAsync(Guid userId, Guid versionId,
        bool makeCurrent, CancellationToken ct = default, Guid? operationId = null)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var entry = Find(ledger, versionId);
        var operationFingerprint = operationId is null
            ? null : MaterialPromotionFingerprint(versionId, entry.BaseVersionId);
        if (operationId is { } replayId)
        {
            if (replayId == Guid.Empty) throw Invalid("材料版本操作标识无效");
            if (ledger.EditOperationReceipts.TryGetValue(Key(replayId), out var receipt))
            {
                if (!string.Equals(receipt.Fingerprint, operationFingerprint, StringComparison.Ordinal))
                    throw Conflict("材料版本操作标识已绑定另一项修改");
                var replayEntry = Find(ledger, receipt.VersionId);
                var replayFiles = NoteMaterialManifestValidator.Validate(
                    await RequestAsync(userId, receipt.VersionId, ct), ReadLimits);
                return await DescribeAsync(userId, receipt.VersionId, replayEntry, ledger, replayFiles, ct);
            }
        }
        RequireActive(ledger, entry.NoteId, "完成材料上传");
        if (entry.Phase == "Failed")
            throw Conflict("失败版本必须重新开始上传后才能完成");
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        for (var fileIndex = 0; fileIndex < files.Count; fileIndex++)
            await VerifyFileAsync(userId, versionId, fileIndex, files[fileIndex], ct);
        if (entry.Phase == "Uploading")
        {
            await SynchronizeRecordingMarkersFromMaterialAsync(userId, entry.NoteId, request.InputJson, ct);
            var current = Current(ledger, entry.NoteId);
            var conflict = current != entry.BaseVersionId;
            var firstCurrent = current is null && !conflict;
            entry = entry with { Phase = conflict ? "Conflict" : "Uploaded", HasConflict = conflict };
            ledger.Versions[Key(versionId)] = entry;
            if (!conflict && makeCurrent)
            {
                ledger.Heads[Key(entry.NoteId)] = versionId;
                ApplyGeneratedTags(ledger, entry.NoteId, request.InputJson);
                if (firstCurrent)
                    AssignInitialNoteFolder(ledger, entry.NoteId, request.FolderId);
            }
            // Publication and head comparison share one atomic ledger write.
            await SaveLedgerAsync(userId, ledger, ct);
        }
        if (!entry.ContentClockResolved)
        {
            entry = await ResolveContentClockAsync(userId, ledger, versionId, ct);
            await SaveLedgerAsync(userId, ledger, ct);
        }
        if (operationId is { } operation && operationFingerprint is not null &&
            entry.BaseVersionId is not null && entry.Phase == "Uploaded" &&
            Current(ledger, entry.NoteId) == versionId)
        {
            ledger.EditOperationReceipts[Key(operation)] = new StoredMaterialEditOperationReceipt(
                operationFingerprint, versionId, _clock.GetUtcNow(), versionId);
            await SaveLedgerAsync(userId, ledger, ct);
        }
        return await DescribeAsync(userId, versionId, entry, ledger, files, ct);
    }

    public async Task<NoteMaterialUploadDto> PromoteAsync(Guid userId, Guid versionId,
        Guid? expectedCurrentVersionId, CancellationToken ct = default, Guid? operationId = null)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var operationFingerprint = MaterialPromotionFingerprint(versionId, expectedCurrentVersionId);
        if (operationId is { } replayId)
        {
            if (replayId == Guid.Empty) throw Invalid("材料版本操作标识无效");
            if (ledger.EditOperationReceipts.TryGetValue(Key(replayId), out var receipt))
            {
                if (!string.Equals(receipt.Fingerprint, operationFingerprint, StringComparison.Ordinal))
                    throw Conflict("材料版本操作标识已绑定另一项修改");
                var replayEntry = Find(ledger, receipt.VersionId);
                var replayFiles = NoteMaterialManifestValidator.Validate(
                    await RequestAsync(userId, receipt.VersionId, ct), ReadLimits);
                return await DescribeAsync(userId, receipt.VersionId, replayEntry, ledger, replayFiles, ct);
            }
        }
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "选择当前材料版本");
        if (entry.Phase == "Uploading") throw Conflict("材料尚未齐备，不能选为当前版本");
        var current = Current(ledger, entry.NoteId);
        if (current != versionId && current != expectedCurrentVersionId)
            throw Conflict("另一端已更新当前版本，请重新查看后再选择；双方材料仍保留");
        var firstCurrent = current is null;
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        for (var index = 0; index < files.Count; index++) await VerifyFileAsync(userId, versionId, index, files[index], ct);
        ledger.Heads[Key(entry.NoteId)] = versionId;
        entry = entry with { Phase = "Uploaded", HasConflict = false };
        ledger.Versions[Key(versionId)] = entry;
        ApplyGeneratedTags(ledger, entry.NoteId, request.InputJson);
        if (firstCurrent && !HasNoteFolder(ledger, entry.NoteId))
            AssignInitialNoteFolder(ledger, entry.NoteId, request.FolderId);
        if (!entry.ContentClockResolved)
            entry = await ResolveContentClockAsync(userId, ledger, versionId, ct);
        if (operationId is { } operation)
        {
            ledger.EditOperationReceipts[Key(operation)] = new StoredMaterialEditOperationReceipt(
                operationFingerprint, versionId, _clock.GetUtcNow(), versionId);
        }
        await SaveLedgerAsync(userId, ledger, ct);
        return await DescribeAsync(userId, versionId, entry, ledger, files, ct);
    }

    public async Task<Guid?> GetMaterialEditOperationResultVersionIdAsync(Guid userId, Guid operationId,
        string expectedFingerprint, CancellationToken ct = default)
    {
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(expectedFingerprint)) return null;
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct, readOnly: true);
        if (!ledger.EditOperationReceipts.TryGetValue(Key(operationId), out var receipt)) return null;
        if (!string.Equals(receipt.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            throw Conflict("材料版本操作标识已绑定另一项修改");
        return receipt.ResultVersionId ?? receipt.VersionId;
    }

    /// <summary>
    /// Confirms the current cloud version while preserving edits the candidate made relative
    /// to their common base and the current version did not touch. Same-block conflicting
    /// changes keep the current text. Other pending candidates stay untouched.
    /// </summary>
    public async Task<NoteMaterialUploadDto> ResolveConflictAsync(Guid userId, Guid versionId,
        Guid expectedCurrentVersionId, CancellationToken ct = default, Guid? operationId = null)
    {
        if (expectedCurrentVersionId == Guid.Empty)
            throw Invalid("必须指定当前云端版本");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var operationFingerprint = operationId is null
            ? null : MaterialResolutionFingerprint(versionId, expectedCurrentVersionId);
        if (operationId is { } replayId)
        {
            if (replayId == Guid.Empty) throw Invalid("材料版本操作标识无效");
            if (ledger.EditOperationReceipts.TryGetValue(Key(replayId), out var receipt))
            {
                if (!string.Equals(receipt.Fingerprint, operationFingerprint, StringComparison.Ordinal))
                    throw Conflict("材料版本操作标识已绑定另一项修改");
                var replayEntry = Find(ledger, receipt.VersionId);
                var replayFiles = NoteMaterialManifestValidator.Validate(
                    await RequestAsync(userId, receipt.VersionId, ct), ReadLimits);
                return await DescribeAsync(userId, receipt.VersionId, replayEntry, ledger, replayFiles, ct);
            }
        }
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "确认冲突候选");
        if (entry.Phase != "Conflict" || !entry.HasConflict)
            throw Conflict("该材料不是待确认候选，请刷新后重试；所有材料仍保留");
        var current = Current(ledger, entry.NoteId);
        if (current is null || current != expectedCurrentVersionId || current == versionId)
            throw Conflict("当前版本已变化，请重新读取后再确认；双方材料仍保留");
        var files = NoteMaterialManifestValidator.Validate(
            await RequestAsync(userId, versionId, ct), ReadLimits);
        for (var index = 0; index < files.Count; index++)
            await VerifyFileAsync(userId, versionId, index, files[index], ct);

        var currentEntry = Find(ledger, current.Value);
        (Guid VersionId, StoredVersion Entry)? merged = null;
        try
        {
            merged = await TryCreateCompatibleMergeAsync(userId, ledger, versionId,
                currentEntry, entry, expectedCurrentVersionId, ct);
            if (merged is { } created)
            {
                ledger.Versions[Key(created.VersionId)] = created.Entry;
                ledger.Heads[Key(entry.NoteId)] = created.VersionId;
                var mergedRequest = await RequestAsync(userId, created.VersionId, ct);
                ApplyGeneratedTags(ledger, entry.NoteId, mergedRequest.InputJson);
            }
            entry = entry with { Phase = "Uploaded", HasConflict = false };
            ledger.Versions[Key(versionId)] = entry;
            if (operationId is { } operation && operationFingerprint is not null)
                ledger.EditOperationReceipts[Key(operation)] = new StoredMaterialEditOperationReceipt(
                    operationFingerprint, versionId, _clock.GetUtcNow(),
                    Current(ledger, entry.NoteId) ?? expectedCurrentVersionId);
            await SaveLedgerAsync(userId, ledger, ct);
        }
        catch
        {
            // The ledger write is the single publication point. If it fails, the
            // merged package must not remain as an orphaned current-version candidate.
            if (merged is { } created)
                await DeleteUnpublishedMergeAsync(userId, created.VersionId);
            throw;
        }
        return await DescribeAsync(userId, versionId, entry, ledger, files, ct);
    }

    public Task ReadFileAsync(Guid userId, Guid versionId, int fileIndex, Stream output,
        CancellationToken ct = default) =>
        ReadFileCoreAsync(userId, versionId, fileIndex, output, allowRecycled: false, ct);

    public Task ReadFileForDownloadAsync(Guid userId, Guid versionId, int fileIndex, Stream output,
        CancellationToken ct = default) =>
        ReadFileCoreAsync(userId, versionId, fileIndex, output, allowRecycled: true, ct);

    private async Task ReadFileCoreAsync(Guid userId, Guid versionId, int fileIndex, Stream output,
        bool allowRecycled, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var entry = Find(ledger, versionId);
        if (!allowRecycled) RequireActive(ledger, entry.NoteId, "读取材料文件");
        else RejectPurgedNote(ledger, entry.NoteId);
        if (entry.Phase == "Uploading") throw Conflict("材料尚未提交完整");
        var request = await RequestAsync(userId, versionId, ct);
        var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
        await CopyVerifiedFileAsync(userId, versionId, fileIndex, FileAt(files, fileIndex), output, ct);
    }

    private async Task CopyVerifiedFileAsync(Guid userId, Guid versionId, int fileIndex,
        NoteUploadedMaterial file, Stream output, CancellationToken ct)
    {
        await VerifyFileAsync(userId, versionId, fileIndex, file, ct);
        for (var part = 0; part < PartCount(file); part++)
        {
            await using var stream = File.OpenRead(PartFile(userId, versionId, fileIndex, part));
            await stream.CopyToAsync(output, ct);
        }
    }

    internal async Task<byte[]> ReadAudioSliceAsync(Guid owner, Guid versionId, int fileIndex,
        long offsetSamples, long samples, CancellationToken ct, long? maxSamples = null,
        string? expectedPath = null, string? expectedSha256 = null, NoteAudioFormat? expectedFormat = null)
    {
        // Callers pass their persisted task budget (multimodal routes may use up to ten minutes).
        // Omitting it keeps the legacy one-minute bound instead of widening it implicitly.
        var budget = maxSamples ?? NoteAsrPlan.SamplesPerCall;
        byte[]? wav = null;
        NoteUploadedMaterial? opus = null;
        string? cachePath = null;
        if (budget is <= 0 or > NoteAsrPlan.MaxSamplesPerSlice)
            throw Invalid("录音分片预算超出单次读取上限");
        await using (var lease = await LockAsync(owner, ct))
        {
            var ledger = await LoadLedgerAsync(owner, ct);
            var entry = Find(ledger, versionId);
            RequireActive(ledger, entry.NoteId, "读取录音分片");
            if (entry.Phase == "Uploading") throw Conflict("材料尚未提交完整");
            var file = FileAt(NoteMaterialManifestValidator.Validate(
                await RequestAsync(owner, versionId, ct), ReadLimits), fileIndex);
            if (expectedPath is not null &&
                (file.Path != expectedPath || file.Sha256 != expectedSha256 ||
                    (file.AudioFormat ?? NoteAudioFormat.Wav) != expectedFormat))
                throw new DomainException(40901, "固定录音来源与材料版本不一致");
            if (file.Kind != "AudioChunk" || offsetSamples < 0 ||
                samples <= 0 || samples > budget ||
                file.Samples is not { } sourceSamples || offsetSamples > sourceSamples ||
                samples > sourceSamples - offsetSamples)
                throw Invalid("录音分片范围无效");
            await VerifyFileAsync(owner, versionId, fileIndex, file, ct);
            if ((file.AudioFormat ?? NoteAudioFormat.Wav) == NoteAudioFormat.Wav)
                wav = await ReadWavSliceAsync(owner, versionId, fileIndex, offsetSamples, samples, ct);
            else
            {
                opus = file;
                cachePath = AudioCachePath(file);
            }
        }
        if (wav is not null) return wav;
        // A concurrent decode may prune an older cache entry while this request is between the
        // decode-cache check and opening the read handle. Re-decode once instead of surfacing a
        // filesystem race; the cache budget keeps the second pass bounded.
        for (var attempt = 0; ; attempt++)
        {
            await EnsureOpusDecodedAsync(owner, versionId, fileIndex, opus!, cachePath!, ct);
            try
            {
                return await ReadPcmSliceAsync(cachePath!, offsetSamples, samples, ct);
            }
            catch (Exception error) when (attempt == 0 &&
                error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Retry the ensure/read pair once.
            }
        }
    }

    internal async Task<byte[]> ReadAudioFileAsync(Guid owner, Guid versionId, int fileIndex,
        string expectedPath, string expectedSha256, NoteAudioFormat expectedFormat,
        long expectedSamples, long maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0) throw Invalid("录音文件读取上限无效");
        await using var lease = await LockAsync(owner, ct);
        var ledger = await LoadLedgerAsync(owner, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "读取固定录音文件");
        if (entry.Phase == "Uploading") throw Conflict("材料尚未提交完整");
        var file = FileAt(NoteMaterialManifestValidator.Validate(
            await RequestAsync(owner, versionId, ct), ReadLimits), fileIndex);
        if (file.Kind != "AudioChunk" || file.Path != expectedPath || file.Sha256 != expectedSha256 ||
            (file.AudioFormat ?? NoteAudioFormat.Wav) != expectedFormat || file.Samples != expectedSamples)
            throw new DomainException(40901, "固定录音来源与材料版本不一致");
        if (file.SizeBytes <= 0 || file.SizeBytes > maxBytes)
            throw new DomainException(41301, "固定录音文件超过供应商单次音频上限");
        await VerifyFileAsync(owner, versionId, fileIndex, file, ct);
        using var output = new MemoryStream(checked((int)file.SizeBytes));
        for (var part = 0; part < PartCount(file); part++)
        {
            await using var stream = File.OpenRead(PartFile(owner, versionId, fileIndex, part));
            await stream.CopyToAsync(output, ct);
        }
        var bytes = output.ToArray();
        if (bytes.Length != file.SizeBytes ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(file.Sha256)))
            throw Conflict("固定录音材料在读取期间发生变化");
        return bytes;
    }

    internal async Task<byte[]> ReadAudioRangeAsync(Guid owner, Guid versionId,
        IReadOnlyList<NoteAsrSourceSlice> sources, long offsetSamples, long samples,
        CancellationToken ct, long? maxSamples = null)
    {
        var budget = maxSamples ?? NoteAsrPlan.SamplesPerCall;
        if (sources.Count == 0 || offsetSamples < 0 || samples <= 0 || samples > budget ||
            budget > NoteAsrPlan.MaxSamplesPerSlice)
            throw Invalid("录音逻辑分片范围无效");
        var endSamples = checked(offsetSamples + samples);
        var output = new byte[checked(44 + (int)samples * 2)];
        NoteAudioFormats.WriteWavHeader(output, checked((int)samples * 2));
        long coveredUntil = offsetSamples;
        var outputOffset = 44;
        foreach (var source in sources)
        {
            var sourceStart = source.StepOffset;
            var sourceEnd = checked(sourceStart + source.Samples);
            var start = Math.Max(offsetSamples, sourceStart);
            var end = Math.Min(endSamples, sourceEnd);
            if (end <= start) continue;
            if (start != coveredUntil) throw Invalid("录音逻辑分片的源样本范围不连续");
            var take = end - start;
            var wav = await ReadAudioSliceAsync(owner, versionId, source.FileIndex,
                checked(source.SourceOffset + start - sourceStart), take, ct, budget,
                source.Path, source.Sha256, source.Format);
            var pcmBytes = checked((int)take * 2);
            if (wav.Length != 44 + pcmBytes ||
                !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
                throw Invalid("录音逻辑分片解码长度无效");
            wav.AsSpan(44, pcmBytes).CopyTo(output.AsSpan(outputOffset, pcmBytes));
            outputOffset += pcmBytes;
            coveredUntil = end;
        }
        if (coveredUntil != endSamples || outputOffset != output.Length)
            throw Invalid("录音逻辑分片缺少源样本范围");
        return output;
    }

    internal Task<byte[]> ReadAudioRangeAsync(Guid owner, Guid versionId,
        IReadOnlyList<NoteAsrSourceSpanDto> sourceSpans, long offsetSamples, long samples,
        CancellationToken ct, long? maxSamples = null) =>
        ReadAudioRangeAsync(owner, versionId, NoteAsrPlan.SourceSlicesFor(sourceSpans),
            offsetSamples, samples, ct, maxSamples);

    internal async Task VerifyAudioFileAsync(Guid owner, Guid versionId, int fileIndex,
        CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        var ledger = await LoadLedgerAsync(owner, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "读取录音分片");
        if (entry.Phase == "Uploading") throw Conflict("材料尚未提交完整");
        var file = FileAt(NoteMaterialManifestValidator.Validate(
            await RequestAsync(owner, versionId, ct), ReadLimits), fileIndex);
        if (file.Kind != "AudioChunk") throw Invalid("录音材料索引无效");
        await VerifyFileAsync(owner, versionId, fileIndex, file, ct);
    }

    internal async Task<byte[]> ReadImageBytesAsync(Guid owner, Guid versionId, int fileIndex, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        var ledger = await LoadLedgerAsync(owner, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "读取图片材料");
        if (entry.Phase is not ("Uploaded" or "Conflict")) throw Conflict("材料尚未提交完整");
        var files = NoteMaterialManifestValidator.Validate(await RequestAsync(owner, versionId, ct), ReadLimits);
        var file = FileAt(files, fileIndex);
        if (file.Kind is not ("Photo" or "InkPreview")) throw Invalid("派生视觉任务只能读取照片或手写预览图");
        if (file.Path.EndsWith(".webp", StringComparison.Ordinal)) throw Invalid("当前视觉模型不支持WebP，请在派生计划中转换或排除");
        if (file.SizeBytes > AiVisionMaterialService.MaxImageBytes)
            throw new DomainException(41301, "图片超过单次视觉调用4MiB上限，请在派生计划中排除或压缩后重新上传");
        var expectedMime = file.Path.EndsWith(".png", StringComparison.Ordinal) ? "image/png" :
            file.Path.EndsWith(".jpg", StringComparison.Ordinal) ? "image/jpeg" : throw Invalid("图片路径类型无效");
        await VerifyFileAsync(owner, versionId, fileIndex, file, ct);
        using var output = new MemoryStream(checked((int)file.SizeBytes));
        for (var part = 0; part < PartCount(file); part++)
        {
            await using var stream = File.OpenRead(PartFile(owner, versionId, fileIndex, part));
            await stream.CopyToAsync(output, ct);
        }
        var bytes = output.ToArray();
        if (bytes.Length != file.SizeBytes ||
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != file.Sha256 ||
            ImageFileSignature.Detect(bytes) != expectedMime)
            throw Conflict("材料中的图片已改变，不能作为本次视觉输入");
        return bytes;
    }

    public async Task CancelAsync(Guid userId, Guid versionId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var key = Key(versionId);
        if (!ledger.Versions.TryGetValue(key, out var entry)) return;
        RequireActive(ledger, entry.NoteId, "取消未完成上传");
        if (entry.Phase != "Uploading") throw Conflict("已提交的材料不能作为未完成上传取消，请使用删除笔记");
        ledger.Versions.Remove(key);
        ledger.Deletions.Add(key);
        await SaveLedgerAsync(userId, ledger, ct);
        await PurgeAsync(userId, ledger, ct);
    }

    public async Task ResetPartAsync(Guid userId, Guid versionId, int fileIndex, int partIndex, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "清除材料分块");
        if (entry.Phase != "Uploading") throw Conflict("完整材料版本已经固定，不能删除分块");
        var files = NoteMaterialManifestValidator.Validate(await RequestAsync(userId, versionId, ct), ReadLimits);
        var file = FileAt(files, fileIndex);
        if (partIndex < 0 || partIndex >= PartCount(file)) throw Invalid("分块位置无效");
        await _binaries.DeleteAsync(userId, ManagedBinaryStore.NoteParts, versionId, PartKey(fileIndex, partIndex), ct);
        var legacy = LegacyPartFile(userId, versionId, fileIndex, partIndex);
        if (File.Exists(legacy)) File.Delete(legacy);
    }

    public async Task DeleteNoteAsync(Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var keys = ledger.Versions.Where(item => item.Value.NoteId == noteId)
            .Select(item => item.Key).ToArray();
        foreach (var key in keys)
        {
            ledger.Versions.Remove(key);
            ledger.Deletions.Add(key);
            await DeleteAudioCacheAsync(userId, key, ct);
        }
        ledger.Heads.Remove(Key(noteId));
        RemovePurgedNoteOrganizationState(ledger, noteId);
        ledger.Notes.Remove(Key(noteId));
        await SaveLedgerAsync(userId, ledger, ct);
        await PurgeAsync(userId, ledger, ct);
    }

    /// <summary>
    /// PCM cache entries are derived, content-addressed data, so dropping them cannot lose source
    /// audio; a later read simply decodes again. Only this note's own audio keys are removed.
    /// </summary>
    private async Task DeleteAudioCacheAsync(Guid userId, string versionKey, CancellationToken ct,
        bool requireCleanup = false)
    {
        try
        {
            var versionId = Guid.ParseExact(versionKey, "D");
            var request = await RequestAsync(userId, versionId, ct);
            var files = NoteMaterialManifestValidator.Validate(request, ReadLimits);
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                if (file.Kind != "AudioChunk" ||
                    (file.AudioFormat ?? NoteAudioFormat.Wav) != NoteAudioFormat.Opus) continue;
                if (requireCleanup)
                {
                    try { File.Delete(AudioCachePath(file)); }
                    catch (DirectoryNotFoundException) { }
                }
                else TryDelete(AudioCachePath(file));
                _verifiedFiles.RemoveWhere(key => key == VerifyKey(userId, versionId, index));
            }
        }
        catch (Exception error) when (!requireCleanup && error is (IOException or InvalidDataException or
            JsonException or DomainException))
        {
            // The version may already be partially gone; its cache stays bounded by TTL/byte quota.
        }
    }

    /// <summary>
    /// Owner-scoped note list for the MCP aggregate read. Existing REST callers keep using
    /// <see cref="ListNativeNotesAsync"/>; this overload adds recycle-bin status filtering and a
    /// deterministic per-note revision used for optimistic concurrency checks.
    /// </summary>
    public async Task<NativeNoteMcpPageDto> ListMcpNotesAsync(Guid userId, string? status, int offset,
        int limit, CancellationToken ct = default)
    {
        var normalizedStatus = NormalizeStatus(status);
        if (offset < 0 || offset > _options.MaxVersionsPerUser || limit is < 1 or > 50)
            throw Invalid("笔记分页范围无效，单页最多50篇且起始位置不得超过账号版本上限");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);

        // A note can be visible through versions without a head (for example an explicit
        // promote=false package upload or a restored conflict candidate). Union both sources so
        // every owner-visible material version is discoverable by the MCP list tool.
        var noteIds = ledger.Versions.Values
            .Select(entry => entry.NoteId)
            .Concat(ledger.Notes.Keys
                .Select(key => Guid.TryParseExact(key, "D", out var id) ? id : Guid.Empty))
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        var items = new List<NativeNoteMcpNoteSummaryDto>();
        foreach (var noteId in noteIds)
        {
            var noteStatus = NoteStatus(ledger, noteId);
            if (!StatusMatches(noteStatus, normalizedStatus))
                continue;
            var versions = ledger.Versions
                .Where(item => item.Value.NoteId == noteId)
                .OrderByDescending(item => item.Value.CreatedAt)
                .ThenBy(item => item.Key, StringComparer.Ordinal)
                .ToArray();
            if (versions.Length == 0)
            {
                // A failed database commit may leave only the durable purge marker. Keep
                // this generation visible so a fresh client can retry the unfinished work.
                if (noteStatus == "Recycled" && ledger.DeletedNotes.TryGetValue(Key(noteId), out var pending)
                    && pending.PurgeStartedAt.HasValue)
                    items.Add(new NativeNoteMcpNoteSummaryDto(noteId, pending.Title, null,
                        RevisionOf(ledger, noteId), noteStatus, false, 0, 0, pending.DeletedAt, pending.DeletedAt));
                continue;
            }
            var headVersionId = Current(ledger, noteId);
            if (headVersionId is { } candidate &&
                (!ledger.Versions.TryGetValue(Key(candidate), out var headEntry) ||
                 headEntry.NoteId != noteId))
                headVersionId = null;
            var titleEntry = headVersionId is { } headId
                ? versions.First(item => item.Key == Key(headId))
                : versions.FirstOrDefault(item => item.Value.Phase == "Uploaded");
            if (string.IsNullOrEmpty(titleEntry.Key))
                titleEntry = versions[0];
            var title = CurrentTitle(ledger, noteId, ReadTitle((await RequestAsync(userId,
                Guid.ParseExact(titleEntry.Key, "D"), ct)).InputJson));
            var conflicts = versions.Count(item =>
                item.Value.HasConflict || item.Value.Phase == "Conflict");
            items.Add(new NativeNoteMcpNoteSummaryDto(
                noteId,
                title,
                headVersionId,
                RevisionOf(ledger, noteId),
                noteStatus,
                conflicts > 0,
                versions.Length,
                conflicts,
                UpdatedAtOf(ledger, noteId),
                NoteDeletedAt(ledger, noteId)));
        }

        var ordered = items
            .OrderByDescending(item => normalizedStatus == "Recycled"
                ? item.RecycledAt ?? DateTimeOffset.MinValue
                : item.UpdatedAt)
            .ThenBy(item => item.NoteId)
            .ToArray();
        return new NativeNoteMcpPageDto(ordered.Length, offset, limit,
            ordered.Skip(offset).Take(limit).ToArray());
    }

    /// <summary>Owner-scoped aggregate material snapshot (current version + conflict candidates).</summary>
    public async Task<NativeNoteMcpSnapshotDto> GetMcpSnapshotAsync(Guid userId, Guid noteId,
        int versionLimit, CancellationToken ct = default)
    {
        if (versionLimit is < 1 or > 100) throw Invalid("版本分页范围无效，单页最多100个版本");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var entries = ledger.Versions
            .Where(item => item.Value.NoteId == noteId)
            .OrderByDescending(item => item.Value.CreatedAt)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .ToArray();
        if (entries.Length == 0) throw new DomainException(40401, "笔记不存在");
        RejectPurgedNote(ledger, noteId);

        var currentVersionId = Current(ledger, noteId);
        if (currentVersionId is { } currentId &&
            (!ledger.Versions.TryGetValue(Key(currentId), out var currentEntry) ||
             currentEntry.NoteId != noteId))
            currentVersionId = null;

        KeyValuePair<string, StoredVersion> titleEntry;
        if (currentVersionId is { } currentForTitle)
        {
            titleEntry = entries.First(item => item.Key == Key(currentForTitle));
        }
        else
        {
            titleEntry = entries.FirstOrDefault(item => item.Value.Phase == "Uploaded");
            if (string.IsNullOrEmpty(titleEntry.Key)) titleEntry = entries[0];
        }
        var titleVersionId = Guid.ParseExact(titleEntry.Key, "D");
        var titleRequest = await RequestAsync(userId, titleVersionId, ct);
        var title = CurrentTitle(ledger, noteId, ReadTitle(titleRequest.InputJson));
        var versionEntries = entries.Take(versionLimit).ToList();
        if (currentVersionId is { } currentVersion)
        {
            var selectedCurrentEntry = entries.First(item => item.Key == Key(currentVersion));
            if (versionEntries.All(item => item.Key != selectedCurrentEntry.Key))
            {
                if (versionEntries.Count == versionLimit)
                    versionEntries.RemoveAt(versionEntries.Count - 1);
                versionEntries.Add(selectedCurrentEntry);
                versionEntries.Sort((left, right) =>
                {
                    var created = right.Value.CreatedAt.CompareTo(left.Value.CreatedAt);
                    return created != 0 ? created : string.CompareOrdinal(left.Key, right.Key);
                });
            }
        }
        var allConflictEntries = entries
            .Where(item => item.Value.HasConflict || item.Value.Phase == "Conflict")
            .ToArray();
        var conflictEntries = allConflictEntries.Take(100).ToArray();
        var versions = await DescribeMcpVersionsAsync(userId, versionEntries, ledger, ct);
        var conflicts = await DescribeMcpVersionsAsync(userId, conflictEntries, ledger, ct);
        return new NativeNoteMcpSnapshotDto(
            noteId,
            title,
            NoteStatus(ledger, noteId),
            RevisionOf(ledger, noteId),
            currentVersionId,
            allConflictEntries.Length > 0,
            entries.Length,
            allConflictEntries.Length,
            UpdatedAtOf(ledger, noteId),
            versions,
            conflicts);
    }

    /// <summary>
    /// Current recycle-bin status. Notes created before the lifecycle ledger existed have no
    /// ledger entry; they remain usable and are reported as Active so an upgrade cannot make
    /// existing processing or material reads disappear.
    /// </summary>
    public async Task<string> GetMcpNoteStatusAsync(Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        return NoteStatus(ledger, noteId);
    }

    /// <summary>
    /// Moves a note to the recycle bin. Versions and files stay on disk so a restore is lossless;
    /// only the note status changes. Native notes have no separate archive state: folders are the
    /// normal archive location and the recycle bin is the deleted state (R05 A05/A07 rules).
    /// The optional expected revision is a strict CAS.
    /// </summary>
    public async Task<NativeNoteMcpRecycleDto> RecycleAsync(Guid userId, Guid noteId,
        Guid? expectedRevision, CancellationToken ct = default)
        => await SetRecycledAsync(userId, noteId, recycled: true, expectedRevision, ct);

    /// <summary>Restores a recycled note without resuming any processing task.</summary>
    public async Task<NativeNoteMcpRecycleDto> RestoreAsync(Guid userId, Guid noteId,
        Guid? expectedRevision, CancellationToken ct = default)
        => await SetRecycledAsync(userId, noteId, recycled: false, expectedRevision, ct);

    public async Task<IReadOnlyList<Guid>> ListNoteVersionIdsAsync(Guid userId, Guid noteId,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireNote(ledger, noteId);
        return ledger.Versions
            .Where(item => item.Value.NoteId == noteId)
            .Select(item => Guid.ParseExact(item.Key, "D"))
            .ToArray();
    }

    public async Task<IReadOnlyList<NativeNoteDeletedItem>> ListDeletedAsync(
        Guid userId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        var result = new List<NativeNoteDeletedItem>();
        foreach (var entry in ledger.Notes
                     .Where(item => string.Equals(item.Value.Status, "Recycled", StringComparison.Ordinal))
                     .OrderByDescending(item => item.Value.RecycledAt ?? item.Value.UpdatedAt)
                     .ThenBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!Guid.TryParseExact(entry.Key, "D", out var noteId)) continue;
            var deleted = await DeletedItemAsync(userId, noteId, ledger, ct);
            if (deleted is not null) result.Add(deleted);
        }
        return result;
    }

    public Task<NativeNoteDeletedItem?> GetDeletedAsync(Guid userId, Guid noteId,
        CancellationToken ct = default) => GetDeletedAsync(userId, noteId, null, ct);

    internal async Task<NativeNoteDeletedItem?> GetDeletedAsync(
        Guid userId, Guid noteId, Guid? expectedRevision, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        CheckLifecycleRevision(ledger, noteId, expectedRevision);
        if (!IsRecycled(ledger, noteId)) return null;
        return await DeletedItemAsync(userId, noteId, ledger, ct);
    }

    internal async Task EnsureNoteActiveAsync(Guid userId, Guid noteId,
        CancellationToken ct = default)
    {
        await using var lease = await LockActiveNoteAsync(userId, noteId, ct);
    }

    // Take the task-store lock first, then hold the ledger lock through the final write.
    // Recycle uses this same lock. Never re-enter the material store or await a provider
    // while holding it. A missing lifecycle entry is still valid for pre-ledger notes.
    internal Task<IAsyncDisposable> LockActiveNoteAsync(Guid userId, Guid noteId, CancellationToken ct) =>
        LockNoteAsync(userId, noteId, allowRecycled: false, ct);

    // Only checkpoints for calls already in flight may be saved after recycle. Neither
    // kind of write may recreate content once the destructive phase has started.
    internal Task<IAsyncDisposable> LockResultWriteAsync(Guid userId, Guid noteId, CancellationToken ct) =>
        LockNoteAsync(userId, noteId, allowRecycled: true, ct);

    // Read-only viewers can show previously saved results until irreversible cleanup starts.
    internal Task<IAsyncDisposable> LockReadableNoteAsync(Guid userId, Guid noteId, CancellationToken ct) =>
        LockNoteAsync(userId, noteId, allowRecycled: true, ct);

    // Task descriptors may take task-store locks and read more materials. Check their final
    // snapshot together, after those locks are released, so a purge cannot leak a stale row.
    internal async Task<IReadOnlyList<T>> FilterReadableTasksAsync<T>(Guid userId,
        IReadOnlyList<T> tasks, Func<T, Guid> noteId, CancellationToken ct)
    {
        if (tasks.Count == 0) return tasks;
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct, readOnly: true);
        return tasks.Where(task => !IsPurgingOrPurged(ledger, noteId(task))).ToArray();
    }

    private async Task<IAsyncDisposable> LockNoteAsync(Guid userId, Guid noteId,
        bool allowRecycled, CancellationToken ct)
    {
        var lease = await LockAsync(userId, ct);
        try
        {
            var ledger = await LoadLedgerAsync(userId, ct, readOnly: true);
            RejectPurgedNote(ledger, noteId);
            if (!allowRecycled) RequireActive(ledger, noteId, "执行操作");
            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    internal async Task EnsureVersionNoteActiveAsync(Guid userId, Guid versionId,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var entry = Find(ledger, versionId);
        RequireActive(ledger, entry.NoteId, "执行操作");
    }

    internal async Task<bool> IsPurgeStartedAsync(
        Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var currentDeletedAt = NoteDeletedAt(ledger, noteId);
        return currentDeletedAt.HasValue
            && ledger.DeletedNotes.TryGetValue(Key(noteId), out var item)
            && item.DeletedAt == currentDeletedAt.Value
            && item.PurgeStartedAt.HasValue;
    }

    internal async Task<int> CountVersionsForNoteAsync(
        Guid userId, Guid noteId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        return ledger.Versions.Count(item => item.Value.NoteId == noteId);
    }

    public Task<NativeNoteDeletedItem> SoftDeleteAsync(Guid userId, Guid noteId,
        CancellationToken ct = default) => SoftDeleteAsync(userId, noteId, null, ct);

    internal async Task<NativeNoteDeletedItem> SoftDeleteAsync(
        Guid userId, Guid noteId, Guid? expectedRevision, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        CheckLifecycleRevision(ledger, noteId, expectedRevision);
        if (IsRecycled(ledger, noteId))
            return await DeletedItemAsync(userId, noteId, ledger, ct)
                ?? throw new DomainException(40401, "笔记不存在或已永久删除");

        RequireRecordingStopped(ledger, noteId);
        var now = NextLifecycleTime(ledger, noteId);
        var stored = await ReadDeletionAsync(userId, noteId, ledger, now, ct)
            ?? throw new DomainException(40401, "笔记不存在或上传已过期");
        StageNoteDeletion(ledger, stored);
        await SaveLedgerAsync(userId, ledger, ct);
        return Public(stored);
    }

    private static void StageNoteDeletion(Ledger ledger, StoredNoteDeletion stored)
    {
        var key = Key(stored.NoteId);
        ledger.Notes[key] = new StoredNoteState("Recycled", stored.DeletedAt, stored.DeletedAt);
        ledger.DeletedNotes[key] = stored;
    }

    public Task<bool> RestoreSoftDeletedAsync(
        Guid userId, Guid noteId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default) => RestoreSoftDeletedAsync(userId, noteId, expectedDeletedAt, null, ct);

    internal async Task<bool> RestoreSoftDeletedAsync(
        Guid userId, Guid noteId, DateTimeOffset? expectedDeletedAt, Guid? expectedRevision, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        CheckLifecycleRevision(ledger, noteId, expectedRevision);
        if (!ledger.Notes.TryGetValue(Key(noteId), out var state) || state.Status != "Recycled")
            return false;
        var currentDeletedAt = state.RecycledAt ?? state.UpdatedAt;
        EnsureExpectedDeletedAt(currentDeletedAt, expectedDeletedAt);
        EnsureRestorableVersion(ledger, noteId, currentDeletedAt);

        var now = NextLifecycleTime(ledger, noteId);
        ResumeUploadExpiry(ledger, noteId, currentDeletedAt, now);
        ledger.Notes[Key(noteId)] = state with
        {
            Status = "Active",
            UpdatedAt = now,
            RecycledAt = null,
        };
        ledger.DeletedNotes.Remove(Key(noteId));
        await SaveLedgerAsync(userId, ledger, ct);
        return true;
    }

    internal async Task MarkPurgeStartedAsync(
        Guid userId, Guid noteId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var deleted = await EnsurePurgeMarkerAsync(userId, noteId, ledger, expectedDeletedAt, ct);
        if (deleted.PurgeStartedAt.HasValue) return;
        ledger.DeletedNotes![Key(noteId)] = deleted with
        {
            PurgeStartedAt = _clock.GetUtcNow(),
            MaterialVersionCount = Math.Max(deleted.MaterialVersionCount,
                ledger.Versions.Count(item => item.Value.NoteId == noteId)),
        };
        await SaveLedgerAsync(userId, ledger, ct);
    }

    public async Task<NativeNotePurgeResult> PurgeDeletedAsync(
        Guid userId, Guid noteId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var deleted = await EnsurePurgeMarkerAsync(userId, noteId, ledger, expectedDeletedAt, ct);
        var versions = ledger.Versions.Where(item => item.Value.NoteId == noteId)
            .Select(item => item.Key).ToArray();
        var updated = deleted with
        {
            PurgeStartedAt = deleted.PurgeStartedAt ?? _clock.GetUtcNow(),
            MaterialVersionCount = Math.Max(deleted.MaterialVersionCount, versions.Length),
        };
        ledger.DeletedNotes[Key(noteId)] = updated;
        foreach (var key in versions)
        {
            await DeleteAudioCacheAsync(userId, key, ct, requireCleanup: true);
            ledger.Versions.Remove(key);
            ledger.Deletions.Add(key);
        }
        var headChanged = ledger.Heads.Remove(Key(noteId));
        if (versions.Length > 0 || headChanged || updated != deleted)
            await SaveLedgerAsync(userId, ledger, ct);

        await PurgeAsync(userId, ledger, ct);
        return new NativeNotePurgeResult(updated.MaterialVersionCount, 0, 0, 0, 0, 0);
    }

    public async Task<bool> CompletePurgeAsync(
        Guid userId, Guid noteId, DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        var key = Key(noteId);
        if (!ledger.DeletedNotes.TryGetValue(key, out var deleted)) return false;
        EnsureExpectedDeletedAt(deleted.DeletedAt, expectedDeletedAt);
        if (!deleted.PurgeStartedAt.HasValue || NoteDeletedAt(ledger, noteId) != deleted.DeletedAt
            || ledger.Heads.ContainsKey(key) || ledger.Versions.Values.Any(entry => entry.NoteId == noteId))
            throw Conflict("笔记状态已变化或材料尚未清理，不能完成永久删除");
        ledger.DeletedNotes.Remove(key);
        ledger.Notes.Remove(key);
        RemovePurgedNoteOrganizationState(ledger, noteId);
        // Retain only the stable identity. A pre-lifecycle note and a purged note
        // otherwise both look like an absent member of Notes to late task writers.
        ledger.PurgedNoteIds.Add(noteId);
        await SaveLedgerAsync(userId, ledger, ct);
        return true;
    }

    private static Guid? RecycleVersionId(Ledger ledger, Guid noteId)
    {
        if (Current(ledger, noteId) is { } head)
        {
            return ledger.Versions.TryGetValue(Key(head), out var entry) &&
                entry.NoteId == noteId && entry.Phase == "Uploaded" ? head : null;
        }

        // A first upload has a frozen request before it has a published head. Use the
        // same title precedence as the MCP list without promoting the selected version.
        return ledger.Versions
            .Where(item => item.Value.NoteId == noteId && item.Value.Phase is "Uploaded" or "Uploading")
            .OrderByDescending(item => item.Value.Phase == "Uploaded")
            .ThenByDescending(item => item.Value.CreatedAt)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => (Guid?)Guid.ParseExact(item.Key, "D"))
            .FirstOrDefault();
    }

    private static StoredNoteDeletion? CurrentDeletionMarker(Ledger ledger, Guid noteId, DateTimeOffset deletedAt)
    {
        if (!ledger.DeletedNotes.TryGetValue(Key(noteId), out var marker)) return null;
        // After purge starts the material may already be gone. The durable marker
        // then identifies the same deletion for a retry across process restarts.
        if (marker.NoteId != noteId || marker.DeletedAt != deletedAt ||
            (marker.PurgeStartedAt is null && marker.CurrentVersionId != RecycleVersionId(ledger, noteId)))
            throw Conflict("笔记回收记录与材料版本不一致，请刷新回收站后重试");
        return marker;
    }

    private static void EnsureRestorableVersion(Ledger ledger, Guid noteId, DateTimeOffset deletedAt)
    {
        var marker = CurrentDeletionMarker(ledger, noteId, deletedAt);
        if (marker?.PurgeStartedAt is not null)
            throw Conflict("笔记的永久删除已开始，不能恢复；请重试永久删除");
        if (marker is null && RecycleVersionId(ledger, noteId) is null)
            throw Conflict("笔记材料已清理，不能恢复");
    }

    private async Task<StoredNoteDeletion?> ReadDeletionAsync(Guid userId, Guid noteId,
        Ledger ledger, DateTimeOffset deletedAt, CancellationToken ct)
    {
        if (CurrentDeletionMarker(ledger, noteId, deletedAt) is { } marker) return marker;
        // Older MCP deletions saved only the lifecycle state. Reconstruct their
        // material reference in the same way as for a new deletion.
        if (RecycleVersionId(ledger, noteId) is not { } versionId) return null;
        var request = await RequestAsync(userId, versionId, ct);
        if (request.NoteId != noteId || request.VersionId != versionId)
            throw new InvalidDataException("Native note material identity is inconsistent.");
        return new StoredNoteDeletion(noteId, ReadTitle(request.InputJson), deletedAt, versionId);
    }

    private async Task<NativeNoteDeletedItem?> DeletedItemAsync(
        Guid userId, Guid noteId, Ledger ledger, CancellationToken ct)
    {
        if (NoteDeletedAt(ledger, noteId) is not { } deletedAt) return null;
        var deletion = await ReadDeletionAsync(userId, noteId, ledger, deletedAt, ct);
        return deletion is null ? null : Public(deletion);
    }

    private async Task<StoredNoteDeletion> EnsurePurgeMarkerAsync(
        Guid userId, Guid noteId, Ledger ledger, DateTimeOffset? expectedDeletedAt,
        CancellationToken ct)
    {
        if (NoteDeletedAt(ledger, noteId) is not { } deletedAt)
            throw new DomainException(40901, "笔记不在回收站，不能永久删除");
        EnsureExpectedDeletedAt(deletedAt, expectedDeletedAt);
        var marker = await ReadDeletionAsync(userId, noteId, ledger, deletedAt, ct)
            ?? throw new DomainException(40901, "笔记材料已清理，不能继续永久删除");
        ledger.DeletedNotes[Key(noteId)] = marker;
        return marker;
    }

    private static void EnsureExpectedDeletedAt(DateTimeOffset? actual, DateTimeOffset? expected)
    {
        if (expected.HasValue && actual != expected)
            throw new DomainException(40901, "笔记状态已变化，请刷新回收站后重试");
    }

    private static DateTimeOffset? NoteDeletedAt(Ledger ledger, Guid noteId)
        => ledger.Notes.TryGetValue(Key(noteId), out var state)
           && string.Equals(state.Status, "Recycled", StringComparison.Ordinal)
            ? state.RecycledAt ?? state.UpdatedAt
            : null;

    private static NativeNoteDeletedItem Public(StoredNoteDeletion item)
        => new(item.NoteId, item.Title, item.DeletedAt, item.CurrentVersionId);

    private async Task<NativeNoteMcpRecycleDto> SetRecycledAsync(Guid userId, Guid noteId,
        bool recycled, Guid? expectedRevision, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireNote(ledger, noteId);
        var currentStatus = NoteStatus(ledger, noteId);
        CheckLifecycleRevision(ledger, noteId, expectedRevision);
        var targetStatus = recycled ? "Recycled" : "Active";
        if (currentStatus == targetStatus)
            return new NativeNoteMcpRecycleDto(currentStatus, RevisionOf(ledger, noteId), UpdatedAtOf(ledger, noteId));

        if (recycled) RequireRecordingStopped(ledger, noteId);
        var now = NextLifecycleTime(ledger, noteId);
        if (!recycled && NoteDeletedAt(ledger, noteId) is { } deletedAt)
        {
            if (ledger.DeletedNotes.ContainsKey(Key(noteId)))
                EnsureRestorableVersion(ledger, noteId, deletedAt);
            ResumeUploadExpiry(ledger, noteId, deletedAt, now);
            ledger.DeletedNotes.Remove(Key(noteId));
        }

        var state = ledger.Notes.TryGetValue(Key(noteId), out var existing)
            ? existing
            : new StoredNoteState(currentStatus, now);
        var updated = state with
        {
            Status = targetStatus,
            UpdatedAt = now,
            RecycledAt = recycled ? now : null,
        };
        ledger.Notes[Key(noteId)] = updated;
        await SaveLedgerAsync(userId, ledger, ct);
        return new NativeNoteMcpRecycleDto(targetStatus, RevisionOf(ledger, noteId), now);
    }

    private async Task<IReadOnlyList<NoteMaterialUploadDto>> DescribeMcpVersionsAsync(Guid userId,
        IEnumerable<KeyValuePair<string, StoredVersion>> entries, Ledger ledger, CancellationToken ct)
    {
        var result = new List<NoteMaterialUploadDto>();
        foreach (var (key, entry) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var versionId = Guid.ParseExact(key, "D");
            var files = NoteMaterialManifestValidator.Validate(await RequestAsync(userId, versionId, ct),
                ReadLimits);
            result.Add(await DescribeAsync(userId, versionId, entry, ledger, files, ct));
        }
        return result;
    }

    private static string NormalizeStatus(string? status)
    {
        var value = string.IsNullOrWhiteSpace(status) ? "Active" : status.Trim();
        if (value.Equals("Active", StringComparison.OrdinalIgnoreCase)) return "Active";
        if (value.Equals("Recycled", StringComparison.OrdinalIgnoreCase)) return "Recycled";
        if (value.Equals("All", StringComparison.OrdinalIgnoreCase)) return "All";
        throw Invalid("status 必须是 Active、Recycled 或 All");
    }

    private static bool StatusMatches(string status, string filter)
        => filter == "All" || string.Equals(status, filter, StringComparison.Ordinal);

    private static string NoteStatus(Ledger ledger, Guid noteId)
        => ledger.Notes.TryGetValue(Key(noteId), out var state) ? state.Status : "Active";

    private static void CheckLifecycleRevision(Ledger ledger, Guid noteId, Guid? expectedRevision)
    {
        if (expectedRevision.HasValue && expectedRevision.Value != RevisionOf(ledger, noteId))
            throw Conflict("笔记版本已变化，请先重新读取 get_native_note_versions 后再试");
    }

    private static bool IsPurgingOrPurged(Ledger ledger, Guid noteId) =>
        ledger.PurgedNoteIds.Contains(noteId) ||
        ledger.DeletedNotes.TryGetValue(Key(noteId), out var marker) && marker.PurgeStartedAt.HasValue;

    private static void RejectPurgedNote(Ledger ledger, Guid noteId)
    {
        if (IsPurgingOrPurged(ledger, noteId))
            throw Conflict("笔记已进入永久清理，无法继续访问内容");
    }

    // A rapid restore and recycle must advance the generation even with a coarse
    // clock. One microsecond is the precision retained by the PostgreSQL timestamp.
    private DateTimeOffset NextLifecycleTime(Ledger ledger, Guid noteId)
    {
        var now = _clock.GetUtcNow();
        return ledger.Notes.TryGetValue(Key(noteId), out var previous) && previous.UpdatedAt >= now
            ? previous.UpdatedAt.AddTicks(TimeSpan.TicksPerMicrosecond)
            : now;
    }

    private static void ResumeUploadExpiry(Ledger ledger, Guid noteId,
        DateTimeOffset deletedAt, DateTimeOffset restoredAt)
    {
        var paused = restoredAt - deletedAt;
        if (paused <= TimeSpan.Zero) return;
        foreach (var (key, entry) in ledger.Versions)
        {
            if (entry.NoteId == noteId && entry.Phase == "Uploading")
                ledger.Versions[key] = entry with { ExpiresAt = entry.ExpiresAt + paused };
        }
    }

    private static DateTimeOffset UpdatedAtOf(Ledger ledger, Guid noteId)
    {
        var latest = ledger.Versions
            .Where(item => item.Value.NoteId == noteId)
            .Select(item => item.Value.CreatedAt)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        if (ledger.Notes.TryGetValue(Key(noteId), out var state) && state.UpdatedAt > latest)
            latest = state.UpdatedAt;
        return latest;
    }

    private static Guid RevisionOf(Ledger ledger, Guid noteId)
    {
        var builder = new StringBuilder(256);
        builder.Append(Key(noteId)).Append('|').Append(NoteStatus(ledger, noteId))
            .Append("|recycled:")
            .Append(ledger.Notes.TryGetValue(Key(noteId), out var noteState)
                ? noteState.RecycledAt?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "-"
                : "-")
            .Append("|head:").Append(Current(ledger, noteId)?.ToString("D") ?? "-");
        if (noteState is { Status: "Active" })
            builder.Append("|restored:").Append(noteState.UpdatedAt.UtcTicks);
        foreach (var (key, entry) in ledger.Versions
                     .Where(item => item.Value.NoteId == noteId)
                     .OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            builder.Append('|').Append(key).Append(':').Append(entry.Phase).Append(':')
                .Append(entry.HasConflict ? '1' : '0').Append(':')
                .Append(entry.CreatedAt.UtcTicks);
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes);
    }

    private static void RequireNote(Ledger ledger, Guid noteId)
    {
        if (!ledger.Versions.Values.Any(item => item.NoteId == noteId) &&
            !ledger.Notes.ContainsKey(Key(noteId)))
            throw new DomainException(40401, "笔记不存在");
    }

    private static bool IsRecycled(Ledger ledger, Guid noteId)
        => ledger.Notes.TryGetValue(Key(noteId), out var state) &&
           string.Equals(state.Status, "Recycled", StringComparison.Ordinal);

    private static void RequireActive(Ledger ledger, Guid noteId, string action)
    {
        if (IsRecycled(ledger, noteId))
            throw new DomainException(40901, $"笔记在回收站，请先恢复后再{action}");
    }

    private async Task VerifyFileAsync(Guid userId, Guid versionId, int index, NoteUploadedMaterial file, CancellationToken ct)
    {
        var cacheKey = VerifyKey(userId, versionId, index);
        var signature = FileSignature(userId, versionId, index, file);
        if (_verifiedFiles.TryGet(cacheKey, out var verified) && verified == signature) return;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var header = new byte[44];
        var headerLength = 0;
        NoteOggOpus.Validator? opus = null;
        long? audioSamples = null;
        if (file.Kind == "AudioChunk")
        {
            if (file.Samples is not { } samples || samples < 0)
                throw Invalid("录音格式或样本数不符合本次固定材料");
            audioSamples = samples;
            if ((file.AudioFormat ?? NoteAudioFormat.Wav) == NoteAudioFormat.Opus)
                opus = new NoteOggOpus.Validator();
        }
        for (var part = 0; part < PartCount(file); part++)
        {
            var path = PartFile(userId, versionId, index, part);
            if (!File.Exists(path)) throw Conflict("材料尚未齐备，请继续上传缺失分块");
            await using var stream = File.OpenRead(path);
            if (stream.Length != PartLength(file, part)) throw Invalid("已保存分块损坏，完整性校验失败");
            while (true)
            {
                var read = await stream.ReadAsync(buffer, ct); if (read == 0) break;
                var take = Math.Min(header.Length - headerLength, read);
                buffer.AsSpan(0, take).CopyTo(header.AsSpan(headerLength)); headerLength += take;
                hash.AppendData(buffer, 0, read);
                opus?.Write(buffer.AsSpan(0, read));
            }
        }
        if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != file.Sha256)
            throw Invalid("材料文件摘要不匹配，未接受为完整版本");
        if (file.Kind is "Photo" or "PhotoOriginal" or "InkPreview")
        {
            var mime = ImageFileSignature.Detect(header.AsSpan(0, headerLength));
            var valid = file.Path.EndsWith(".png", StringComparison.Ordinal) && mime == "image/png" ||
                file.Path.EndsWith(".jpg", StringComparison.Ordinal) && mime == "image/jpeg" ||
                file.Path.EndsWith(".webp", StringComparison.Ordinal) && mime == "image/webp";
            if (!valid) throw Invalid("照片、照片原图或手写预览图的文件类型与固定材料不一致");
        }
        if (file.Kind == "AudioChunk")
        {
            var format = file.AudioFormat ?? NoteAudioFormat.Wav;
            var samples = audioSamples!.Value;
            if (format == NoteAudioFormat.Wav)
            {
                if (file.SizeBytes < 44 || headerLength < 44 ||
                    !header.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                    !header.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) != file.SizeBytes - 8 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16)) != 16 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(20)) != 1 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22)) != 1 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24)) != NoteAsrPlan.SampleRate ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28)) != NoteAsrPlan.SampleRate * 2 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32)) != 2 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34)) != 16 ||
                    !header.AsSpan(36, 4).SequenceEqual("data"u8) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40)) != samples * 2)
                    throw Invalid("录音格式或样本数不符合本次固定材料");
            }
            else
            {
                var inspected = opus!.Complete(samples, file.AudioMetadata is not null);
                if (file.AudioMetadata is { } expected &&
                    (inspected.PreSkip48kSamples != expected.PreSkip48kSamples ||
                     inspected.GranulePosition48kSamples != (ulong)expected.GranulePosition48kSamples ||
                     inspected.TailPadding48kSamples != (ulong)expected.TailPadding48kSamples))
                    throw Invalid("Ogg Opus 头部、granule 或尾部 padding 与录音清单不一致");
            }
        }
        _verifiedFiles.Set(cacheKey, signature);
    }

    private async Task<byte[]> ReadWavSliceAsync(Guid owner, Guid versionId, int fileIndex,
        long offsetSamples, long samples, CancellationToken ct)
    {
        var bytes = new byte[checked(44 + (int)samples * 2)];
        NoteAudioFormats.WriteWavHeader(bytes, checked((int)samples * 2));
        long position = 44 + offsetSamples * 2;
        var written = 44;
        while (written < bytes.Length)
        {
            var part = (int)(position / NoteMaterialUploadOptions.PartSizeBytes);
            var within = position % NoteMaterialUploadOptions.PartSizeBytes;
            await using var stream = File.OpenRead(PartFile(owner, versionId, fileIndex, part));
            stream.Position = within;
            var count = (int)Math.Min(bytes.Length - written, stream.Length - within);
            if (count <= 0) throw Invalid("录音材料分块损坏");
            await stream.ReadExactlyAsync(bytes.AsMemory(written, count), ct);
            written += count;
            position += count;
        }
        return bytes;
    }

    private async Task EnsureOpusDecodedAsync(Guid owner, Guid versionId, int fileIndex,
        NoteUploadedMaterial file, string cachePath, CancellationToken ct)
    {
        var expectedBytes = checked(file.Samples!.Value * 2);
        var gate = AudioDecodeGate(
            file.Sha256 + ":" + file.Samples.Value.ToString(CultureInfo.InvariantCulture));
        await gate.WaitAsync(ct);
        try
        {
            if (IsValidPcmCache(cachePath, expectedBytes)) return;
            TryDelete(cachePath);
            string? source = null;
            string? pcmTemp = null;
            try
            {
                // The account lock protects the immutable part files while they are copied once to
                // the private work folder. Decoding and the expensive hash verification happen
                // outside that per-user transaction.
                await using (var lease = await LockAsync(owner, ct))
                    source = await WriteAudioWorkFileAsync(owner, versionId, fileIndex, file, ct);
                pcmTemp = Path.Combine(AudioWorkFolder,
                    Guid.NewGuid().ToString("N") + "-" + file.Sha256 + ".pcm.tmp");
                await using (var output = OpenPrivateWrite(pcmTemp))
                {
                    await _audioDecoder.DecodeOpusFileAsync(source, output, file.Samples.Value, ct);
                    await output.FlushAsync(ct);
                    output.Flush(flushToDisk: true);
                }
                if (new FileInfo(pcmTemp).Length != expectedBytes)
                    throw Invalid("Ogg Opus 录音解码后的样本数与固定材料不一致，未发送至转写服务");
                // Decoding ran outside the account lock. A purge can have removed this
                // version in the meantime. Publish only while it is still active.
                await using var publishLease = await LockAsync(owner, ct);
                var current = await LoadLedgerAsync(owner, ct);
                var version = Find(current, versionId);
                RequireActive(current, version.NoteId, "保存录音缓存");
                EnsurePrivateDirectory(AudioCacheFolder);
                // Content-addressed entries are identical by construction, so replacing a file
                // created by another process is safe and avoids a non-deterministic IOException.
                File.Move(pcmTemp, cachePath, overwrite: true);
                if (!IsValidPcmCache(cachePath, expectedBytes))
                    throw Invalid("Ogg Opus 解码缓存写入失败，未发送至转写服务");
                SetPrivateFile(cachePath);
            }
            finally
            {
                TryDelete(source);
                TryDelete(pcmTemp);
            }
            PruneAudioStorage(force: true, keepPath: cachePath);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> WriteAudioWorkFileAsync(Guid owner, Guid versionId, int fileIndex,
        NoteUploadedMaterial file, CancellationToken ct)
    {
        EnsurePrivateDirectory(AudioWorkFolder);
        var path = Path.Combine(AudioWorkFolder,
            $"pim-audio-{Guid.NewGuid():N}{NoteAudioFormats.Extension(NoteAudioFormat.Opus)}");
        try
        {
            await using (var output = OpenPrivateWrite(path))
            {
                for (var part = 0; part < PartCount(file); part++)
                {
                    await using var source = File.OpenRead(PartFile(owner, versionId, fileIndex, part));
                    await source.CopyToAsync(output, ct);
                }
            }
            return path;
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private static async Task<byte[]> ReadPcmSliceAsync(string cachePath, long offsetSamples,
        long samples, CancellationToken ct)
    {
        var pcmBytes = checked((int)samples * 2);
        var bytes = new byte[checked(44 + pcmBytes)];
        NoteAudioFormats.WriteWavHeader(bytes, pcmBytes);
        await using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        stream.Position = checked(offsetSamples * 2);
        await stream.ReadExactlyAsync(bytes.AsMemory(44, pcmBytes), ct);
        return bytes;
    }

    private string AudioCachePath(NoteUploadedMaterial file) => Path.Combine(AudioCacheFolder,
        file.Sha256 + "-" + file.Samples!.Value.ToString(CultureInfo.InvariantCulture) + ".pcm");
    private string AudioCacheFolder => Path.Combine(Path.GetFullPath(_options.StorageRoot), "audio-cache");
    private string AudioWorkFolder => Path.Combine(Path.GetFullPath(_options.StorageRoot), "audio-work");

    private SemaphoreSlim AudioDecodeGate(string key)
    {
        var hash = 2166136261u;
        foreach (var character in key)
        {
            hash ^= character;
            hash *= 16777619u;
        }
        return _audioDecodeGates[(int)(hash % (uint)AudioDecodeGateSlots)];
    }

    private static bool IsValidPcmCache(string path, long expectedBytes)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == expectedBytes;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Removes decoded PCM older than the configured retention, enforces the cache byte budget
    /// oldest-first, and clears work files abandoned by a crashed decode. Active work files are
    /// recent, so the one-hour floor never races the bounded FFmpeg timeout.
    /// </summary>
    internal void PruneAudioStorage(bool force = false, string? keepPath = null)
    {
        var now = _clock.GetUtcNow();
        lock (_audioPruneLock)
        {
            if (!force && now < _nextAudioPruneAt) return;
            _nextAudioPruneAt = now.Add(AudioPruneInterval);
        }
        try
        {
            var cache = new DirectoryInfo(AudioCacheFolder);
            if (cache.Exists)
            {
                var expired = now.AddHours(-_options.AudioCacheMaxAgeHours);
                var entries = cache.EnumerateFiles("*.pcm").OrderBy(file => file.LastWriteTimeUtc).ToArray();
                long total = 0;
                foreach (var entry in entries)
                {
                    if (entry.LastWriteTimeUtc < expired.UtcDateTime)
                    {
                        TryDelete(entry.FullName);
                        continue;
                    }
                    total += entry.Length;
                }
                foreach (var entry in entries)
                {
                    if (total <= _options.AudioCacheMaxBytes) break;
                    if (!entry.Exists) continue;
                    if (keepPath is not null &&
                        string.Equals(entry.FullName, keepPath, StringComparison.Ordinal)) continue;
                    if (TryDelete(entry.FullName)) total -= entry.Length;
                }
            }
            var work = new DirectoryInfo(AudioWorkFolder);
            if (work.Exists)
            {
                var stale = now.Subtract(AudioWorkMaxAge).UtcDateTime;
                foreach (var entry in work.EnumerateFiles())
                    if (entry.LastWriteTimeUtc < stale) TryDelete(entry.FullName);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryDelete(string? path)
    {
        if (path is null) return false;
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private string VerifyKey(Guid userId, Guid versionId, int index) =>
        userId.ToString("D") + "/" + versionId.ToString("D") + "/" +
        index.ToString(CultureInfo.InvariantCulture);

    private string FileSignature(Guid userId, Guid versionId, int index,
        NoteUploadedMaterial file)
    {
        var signature = new StringBuilder(160);
        signature.Append(file.Sha256).Append(':').Append(file.SizeBytes).Append(':')
            .Append(PartCount(file));
        for (var part = 0; part < PartCount(file); part++)
        {
            var info = new FileInfo(PartFile(userId, versionId, index, part));
            signature.Append('|').Append(part).Append(':')
                .Append(info.Exists ? info.Length : -1).Append(':')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0);
        }
        return signature.ToString();
    }

    private static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static FileStream OpenPrivateWrite(string path)
    {
        EnsurePrivateDirectory(Path.GetDirectoryName(path)!);
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows())
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, streamOptions);
    }

    private static void SetPrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<NoteMaterialUploadDto> DescribeAsync(Guid userId, Guid versionId, StoredVersion entry,
        Ledger ledger, IReadOnlyList<NoteUploadedMaterial> files, CancellationToken ct)
    {
        var current = Current(ledger, entry.NoteId);
        var described = files.Select((file, index) =>
        {
            ct.ThrowIfCancellationRequested();
            var uploaded = Enumerable.Range(0, PartCount(file)).Where(part =>
            {
                var item = new FileInfo(PartFile(userId, versionId, index, part));
                return item.Exists && item.Length == PartLength(file, part);
            }).ToArray();
            return new NoteMaterialUploadFileDto(index, file.Path, file.Kind, file.Sha256, file.SizeBytes, PartCount(file), uploaded);
        }).ToArray();
        return new NoteMaterialUploadDto(versionId, entry.NoteId, entry.BaseVersionId, current,
            entry.Phase, entry.CreatedAt, entry.ExpiresAt, current == versionId, entry.HasConflict,
            await GetLimitsAsync(userId, ct), described)
        {
            LastModifiedAt = entry.ContentSavedAtMillis is { } millis
                ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                : null,
            FailureReason = entry.FailureReason,
            FailedAt = entry.FailedAt,
        };
    }

    private async Task PruneAsync(Guid userId, Ledger ledger, CancellationToken ct)
    {
        PruneAudioStorage();
        // Only this account's transaction can create a temporary file; leftovers belong to interrupted writes.
        foreach (var temp in Directory.EnumerateFiles(UserFolder(userId), "*.tmp", SearchOption.AllDirectories)) File.Delete(temp);
        var now = _clock.GetUtcNow();
        var expired = ledger.Versions.Where(item => item.Value.Phase == "Uploading" &&
                item.Value.ExpiresAt <= now && !IsRecycled(ledger, item.Value.NoteId))
            .Select(item => item.Key).ToArray();
        foreach (var key in expired) { ledger.Versions.Remove(key); ledger.Deletions.Add(key); }
        if (expired.Length > 0) await SaveLedgerAsync(userId, ledger, ct);
        await PurgeAsync(userId, ledger, ct);
    }

    private async Task PurgeAsync(Guid userId, Ledger ledger, CancellationToken ct)
    {
        if (ledger.Deletions.Count == 0) return;
        foreach (var key in ledger.Deletions)
        {
            ct.ThrowIfCancellationRequested(); var version = Guid.ParseExact(key, "D");
            await _binaries.DeleteCollectionAsync(userId, ManagedBinaryStore.NoteParts, version, ct);
            DeleteFolder(VersionFolder(userId, version));
            var prefix = userId.ToString("D") + "/" + version.ToString("D") + "/";
            _verifiedFiles.RemoveWhere(verified => verified.StartsWith(prefix, StringComparison.Ordinal));
        }
        ledger.Deletions.Clear();
        await SaveLedgerAsync(userId, ledger, ct);
    }

    // This lock spans attachment reference checks through the final database commit. It
    // must be distinct from the ledger lock, which is acquired during that same work.
    internal Task<FileStream> LockAttachmentPurgeAsync(Guid userId, CancellationToken ct) =>
        LockAsync(userId, ct, "attachment-purge.lock");

    private async Task<FileStream> LockAsync(Guid userId, CancellationToken ct, string lockName = "transaction.lock")
    {
        if (!_options.IsValid()) throw new DomainException(50301, "笔记存储配置无效，请联系管理员");
        var folder = UserFolder(userId);
        try { Directory.CreateDirectory(folder); }
        catch (IOException error) when (ManagedBinaryStore.IsDiskFull(error)) { throw ManagedBinaryStore.DiskFull(); }
        var path = Path.Combine(folder, lockName);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (ManagedBinaryStore.IsDiskFull(error)) { throw ManagedBinaryStore.DiskFull(); }
            catch (IOException) when (attempt < 100) { await Task.Delay(50, ct); }
            catch (IOException) { throw new DomainException(50301, "本账号的材料操作尚在进行，请稍后重试"); }
        }
    }

    private string UserFolder(Guid userId)
    {
        if (userId == Guid.Empty) throw new DomainException(40101, "请先登录");
        return Path.Combine(Path.GetFullPath(_options.StorageRoot), Key(userId));
    }
    private string VersionFolder(Guid userId, Guid versionId) => Path.Combine(UserFolder(userId), Key(versionId));
    private string LegacyPartFile(Guid userId, Guid versionId, int file, int part) => Path.Combine(VersionFolder(userId, versionId),
        "parts", file.ToString(CultureInfo.InvariantCulture), part.ToString(CultureInfo.InvariantCulture) + ".part");
    private static string PartKey(int file, int part) => NoteMaterialManifestValidator.Hash($"{file}/{part}");
    private string PartFile(Guid userId, Guid versionId, int file, int part)
    {
        var path = _binaries.ObjectPath(userId, ManagedBinaryStore.NoteParts, versionId, PartKey(file, part));
        return File.Exists(path) ? path : LegacyPartFile(userId, versionId, file, part);
    }
    private static string Key(Guid id) { if (id == Guid.Empty) throw Invalid("标识无效"); return id.ToString("D"); }
    internal static string MaterialPromotionFingerprint(Guid versionId, Guid? expectedCurrentVersionId) =>
        $"material-promotion:{versionId:D}:{expectedCurrentVersionId?.ToString("D") ?? "none"}";
    internal static string MaterialResolutionFingerprint(Guid versionId, Guid expectedCurrentVersionId) =>
        $"material-resolution:{versionId:D}:{expectedCurrentVersionId:D}";
    private Task<BeginNoteMaterialUploadRequest> RequestAsync(Guid userId, Guid versionId, CancellationToken ct) =>
        ReadAsync<BeginNoteMaterialUploadRequest>(Path.Combine(VersionFolder(userId, versionId), "request.json"), ct);
    private async Task<Ledger> LoadLedgerAsync(Guid userId, CancellationToken ct, bool readOnly = false)
    {
        var path = Path.Combine(UserFolder(userId), "ledger.json");
        var ledger = File.Exists(path) ? await ReadAsync<Ledger>(path, ct) : new Ledger();
        if (ledger.SchemaVersion == 1)
        {
            // v1 cached the material package root as lastModifiedAt, which is no longer trusted
            // as a content save clock. Drop it and recompute once under the v2 rules while
            // preserving master's recycle-bin state.
            ledger = ledger with
            {
                SchemaVersion = 2,
                Versions = ledger.Versions.ToDictionary(pair => pair.Key,
                    pair => pair.Value with
                    {
                        LastModifiedAt = null, ContentSavedAtMillis = null,
                        ContentFingerprint = null, ContentClockResolved = false,
                        NoteCreatedAtMillis = null
                    })
            };
            if (!readOnly) await SaveLedgerAsync(userId, ledger, ct);
        }
        if (ledger.SchemaVersion != 2) throw new InvalidDataException("Unsupported note storage metadata");
        var legacyLifecycleMigrated = false;
        foreach (var (key, deletion) in ledger.DeletedNotes.ToArray())
        {
            if (!ledger.Notes.TryGetValue(key, out var state))
            {
                ledger.Notes[key] = new StoredNoteState(
                    "Recycled", deletion.DeletedAt, deletion.DeletedAt);
                legacyLifecycleMigrated = true;
                continue;
            }

            if (string.Equals(state.Status, "Recycled", StringComparison.Ordinal)
                && (state.RecycledAt ?? state.UpdatedAt) == deletion.DeletedAt)
            {
                continue;
            }

            if (string.Equals(state.Status, "Active", StringComparison.Ordinal)
                && deletion.PurgeStartedAt is null)
            {
                // Older MCP restore code could clear Notes.Status without removing this
                // non-purge marker. Preserve the canonical active state and discard only
                // that stale marker. A marker tied to an active purge is ambiguous and
                // fails closed below.
                ledger.DeletedNotes.Remove(key);
                legacyLifecycleMigrated = true;
                continue;
            }

            throw new InvalidDataException(
                "Native note lifecycle metadata is inconsistent; refusing automatic recovery.");
        }
        if (legacyLifecycleMigrated && !readOnly)
            await SaveLedgerAsync(userId, ledger, ct);
        if (!readOnly) await PurgeAsync(userId, ledger, ct);
        return ledger;
    }
    private Task SaveLedgerAsync(Guid userId, Ledger value, CancellationToken ct) =>
        _binaries.CommitNoteLedgerAsync(userId,
            () => WriteAsync(Path.Combine(UserFolder(userId), "ledger.json"), value, ct), ct);
    private static async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct) ?? throw new InvalidDataException("Invalid note storage metadata");
    }
    private static Task WriteAsync<T>(string path, T value, CancellationToken ct) =>
        WriteFileAsync(path, stream => JsonSerializer.SerializeAsync(stream, value, Json, ct), ct);
    private static async Task WriteFileAsync(string path, Func<FileStream, Task> write, CancellationToken ct)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            { await write(stream); await stream.FlushAsync(ct); stream.Flush(flushToDisk: true); }
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException error) when (ManagedBinaryStore.IsDiskFull(error))
        {
            throw ManagedBinaryStore.DiskFull();
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static void DeleteFolder(string path) { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    private static StoredVersion Find(Ledger ledger, Guid id) => ledger.Versions.TryGetValue(Key(id), out var entry)
        ? entry : throw new DomainException(40401, "材料版本不存在或已过期");
    private static Guid? Current(Ledger ledger, Guid noteId) => ledger.Heads.TryGetValue(Key(noteId), out var id) ? id : null;
    private static string CurrentTitle(Ledger ledger, Guid noteId, string fallback) =>
        ledger.Titles.TryGetValue(Key(noteId), out var title) ? title.Title : fallback;
    private static string ReadTitle(string inputJson)
    {
        return ReadMetadata(inputJson).Title;
    }
    internal static NativeNoteMetadata ReadMetadata(string inputJson)
    {
        using var document = JsonDocument.Parse(inputJson);
        var note = document.RootElement.GetProperty("note");
        var titleNode = note.GetProperty("title");
        var title = titleNode.ValueKind == JsonValueKind.String ? titleNode.GetString() : null;
        if (title is null || title.Length > 500) throw new InvalidDataException("Invalid native note title metadata");
        var createdAtMillis = note.GetProperty("createdAtMillis").GetInt64();
        if (createdAtMillis is < 0 or > 253_402_300_799_999)
            throw new InvalidDataException("Invalid native note creation time metadata");
        var recordings = document.RootElement.GetProperty("recordings");
        var totalSamples = recordings.EnumerateArray().Sum(recording =>
            recording.GetProperty("chunks").EnumerateArray().Sum(chunk => chunk.GetProperty("samples").GetInt64()));
        var contentSavedAtMillis = CandidateContentSavedAtMillis(note, createdAtMillis);
        return new(title,
            DateTimeOffset.FromUnixTimeMilliseconds(createdAtMillis),
            contentSavedAtMillis is { } saved
                ? DateTimeOffset.FromUnixTimeMilliseconds(saved)
                : null,
            contentSavedAtMillis,
            ContentFingerprint(note, recordings),
            new NativeNoteRecordingSummaryDto(recordings.GetArrayLength(), totalSamples, NoteAsrPlan.SampleRate,
                totalSamples * 1000L / NoteAsrPlan.SampleRate));
    }

    /// <summary>
    /// Optional client-side content save clock. Values that cannot belong to this note's content
    /// (non-integer, before creation, or later than the accepted upload plus the tolerance window)
    /// are treated as absent rather than rejected, so a skewed clock never blocks a save.
    /// </summary>
    internal static long? CandidateContentSavedAtMillis(JsonElement note, long createdAtMillis,
        DateTimeOffset? acceptedAt = null)
    {
        if (!note.TryGetProperty("updatedAtMillis", out var node) ||
            node.ValueKind != JsonValueKind.Number ||
            !node.TryGetInt64(out var value))
            return null;
        if (value < createdAtMillis || value > 253_402_300_799_999) return null;
        if (acceptedAt is { } accepted)
        {
            var upperBound = accepted.ToUnixTimeMilliseconds() + ContentClockToleranceMilliseconds;
            if (value > upperBound) return null;
        }
        return value;
    }

    internal const long ContentClockToleranceMilliseconds = 24 * 60 * 60 * 1000;

    /// <summary>
    /// Identity of the note's content independent of block ids and package timestamps, so a
    /// same-content repackage can keep the previous trusted save clock while a real edit cannot.
    /// </summary>
    private static string ContentFingerprint(JsonElement note, JsonElement recordings,
        bool ignorePhotoCardSeparator = false)
    {
        var builder = new StringBuilder(1024);
        builder.Append("title:").Append(note.TryGetProperty("title", out var title) ? title.GetString() : null)
            .Append('\n');
        if (note.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            var next = blocks.EnumerateArray();
            for (var hasBlock = next.MoveNext(); hasBlock;)
            {
                var block = next.Current;
                hasBlock = next.MoveNext();
                var kind = block.TryGetProperty("kind", out var kindNode) ? kindNode.GetString() : null;
                switch (kind)
                {
                    case "markdown":
                        var markdown = block.TryGetProperty("text", out var text) ? text.GetString() : null;
                        if (ignorePhotoCardSeparator && hasBlock &&
                            next.Current.TryGetProperty("kind", out var nextKind) && nextKind.GetString() == "photo")
                        {
                            if (markdown?.EndsWith("\r\n\r\n", StringComparison.Ordinal) == true)
                                markdown = markdown[..^4];
                            else if (markdown?.EndsWith("\n\n", StringComparison.Ordinal) == true)
                                markdown = markdown[..^2];
                        }
                        builder.Append("md:").Append(markdown);
                        break;
                    case "photo":
                        builder.Append("photo:")
                            .Append(block.TryGetProperty("assetId", out var asset) ? asset.GetString() : null)
                            .Append(':')
                            .Append(block.TryGetProperty("mimeType", out var mime) ? mime.GetString() : null)
                            .Append(':')
                            .Append(block.TryGetProperty("sha256", out var sha) ? sha.GetString() : null);
                        break;
                    case "ink":
                        builder.Append("ink:")
                            .Append(block.TryGetProperty("ink", out var ink) ? ink.GetRawText() : string.Empty);
                        break;
                    default:
                        builder.Append("other:").Append(kind).Append(':').Append(block.GetRawText());
                        break;
                }
                builder.Append('\n');
            }
        }
        if (recordings.ValueKind == JsonValueKind.Array)
        foreach (var recording in recordings.EnumerateArray())
        {
            builder.Append("rec:")
                .Append(recording.TryGetProperty("id", out var id) ? id.GetString() : null);
            if (recording.TryGetProperty("chunks", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
            foreach (var chunk in chunks.EnumerateArray())
            {
                builder.Append(':')
                    .Append(chunk.TryGetProperty("segment", out var segment) && segment.TryGetInt32(out var s) ? s : 0)
                    .Append('/')
                    .Append(chunk.TryGetProperty("index", out var indexNode) && indexNode.TryGetInt32(out var i) ? i : 0)
                    .Append('/')
                    .Append(chunk.TryGetProperty("samples", out var samplesNode) &&
                            samplesNode.TryGetInt64(out var n) ? n : 0);
                if (chunk.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String)
                    builder.Append('/').Append(format.GetString());
            }
            builder.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }
    private static NoteUploadedMaterial FileAt(IReadOnlyList<NoteUploadedMaterial> files, int index) => index >= 0 && index < files.Count
        ? files[index] : throw new DomainException(40401, "材料文件不存在");
    private static int PartCount(NoteUploadedMaterial file) => checked((int)((file.SizeBytes + NoteMaterialUploadOptions.PartSizeBytes - 1) / NoteMaterialUploadOptions.PartSizeBytes));
    private static long PartLength(NoteUploadedMaterial file, int index) => Math.Min(NoteMaterialUploadOptions.PartSizeBytes,
        file.SizeBytes - (long)index * NoteMaterialUploadOptions.PartSizeBytes);
    private static async Task<string> HashAsync(Stream stream, CancellationToken ct) => Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    private static DomainException Invalid(string message) => new(40001, message);
    private static DomainException Conflict(string message) => new(40901, message);
    private static string NormalizeFailureReason(string? reason)
    {
        var redacted = AiRedactor.RedactPlainText(reason?.Trim()) ?? string.Empty;
        var normalizedWhitespace = new string(redacted
            .Select(character => char.IsControl(character) ? ' ' : character)
            .ToArray());
        var normalized = string.Join(" ", normalizedWhitespace
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length == 0) return "未提供失败原因";
        return normalized.Length <= 512 ? normalized : normalized[..512].TrimEnd();
    }
    private sealed record Ledger
    {
        public Dictionary<string, StoredVersion> Versions { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, Guid> Heads { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> Deletions { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredFolder> Folders { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredDeletedFolder> DeletedFolders { get; init; } = new(StringComparer.Ordinal);
        public HashSet<Guid> PurgedFolderIds { get; init; } = [];
        public Dictionary<string, Guid> NoteFolders { get; init; } = new(StringComparer.Ordinal);
        public HashSet<Guid> PinnedNotes { get; init; } = [];
        public HashSet<Guid> FavoriteNotes { get; init; } = [];
        public Dictionary<Guid, StoredRecordingLease> RecordingLeases { get; init; } = [];
        public Dictionary<string, StoredBulkAttempt> BulkAttempts { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredOrganizationPreferences> OrganizationPreferences { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredTitleState> Titles { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredTag> Tags { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, Guid[]> NoteTags { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredDeletedTag> DeletedTags { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> ManualTagAssignments { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ManualTagAssignmentFingerprints { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredTagAlias> TagAliases { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredNoteState> Notes { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredMaterialEditOperationReceipt> EditOperationReceipts { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoredNoteDeletion> DeletedNotes { get; init; } = new(StringComparer.Ordinal);
        public HashSet<Guid> PurgedNoteIds { get; init; } = [];
        public int SchemaVersion { get; init; } = 2;
    }

    private sealed record StoredVersion(Guid NoteId, Guid? BaseVersionId, string Fingerprint, long SizeBytes,
        DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string Phase, bool HasConflict = false,
        DateTimeOffset? LastModifiedAt = null,
        Guid? RequestedFolderId = null,
        long? ContentSavedAtMillis = null,
        string? ContentFingerprint = null,
        bool ContentClockResolved = false,
        long? NoteCreatedAtMillis = null,
        string? FailureReason = null,
        DateTimeOffset? FailedAt = null);

    private sealed record StoredMaterialEditOperationReceipt(
        string Fingerprint, Guid VersionId, DateTimeOffset CreatedAt, Guid? ResultVersionId = null);

    private sealed record StoredFolder(Guid FolderId, Guid? ParentFolderId, string Name,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    private sealed record StoredDeletedFolder(Guid RootFolderId, DateTimeOffset DeletedAt,
        StoredFolder[] Folders, Dictionary<string, Guid> NoteFolders, bool Pending = true);

    private sealed record StoredTag(Guid TagId, string Name, DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt = null);

    private sealed record StoredDeletedTag(Guid TagId, DateTimeOffset DeletedAt,
        Guid[] NoteIds);

    private sealed record StoredTagAlias(
        Guid TargetTagId,
        DateTimeOffset? SourceDeletedAt,
        int AssociatedNoteCount);

    private sealed record StoredNoteState(string Status, DateTimeOffset UpdatedAt,
        DateTimeOffset? RecycledAt = null);

    private sealed record StoredNoteDeletion(
        Guid NoteId,
        string Title,
        DateTimeOffset DeletedAt,
        Guid CurrentVersionId,
        DateTimeOffset? PurgeStartedAt = null,
        int MaterialVersionCount = 0);

    internal sealed record NativeNoteMetadata(string Title, DateTimeOffset CreatedAt,
        DateTimeOffset? LastModifiedAt, long? ContentSavedAtMillis, string ContentFingerprint,
        NativeNoteRecordingSummaryDto Audio);
}

internal sealed record NativeNoteSearchSource(
    Guid NoteId,
    Guid VersionId,
    string InputJson,
    long? ContentSavedAtMillis,
    DateTimeOffset CreatedAt,
    bool IsCurrent,
    bool Pending,
    IReadOnlyList<string>? OrganizationTags = null,
    bool IsPinned = false,
    bool IsFavorite = false,
    IReadOnlyList<NativeNoteFolderPathSegmentDto>? FolderPath = null,
    string? CurrentTitle = null);
