using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Immutable derived versions plus per-artifact head pointers on the persistent NativeNotes volume.
/// The first generated version becomes the initial head. Later generation advances an unchanged
/// model baseline and leaves edited content available for explicit comparison and selection.
/// </summary>
public sealed class NoteDerivedStore(IOptions<NoteMaterialUploadOptions> options, TimeProvider? clock = null,
    NoteMaterialUploadStore? materials = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxArtifactScan = 8192;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly NoteMaterialUploadStore _materials = materials ?? new(options, clock);

    private string Root => Path.Combine(Path.GetFullPath(options.Value.StorageRoot), "derived");

    internal async Task<NoteDerivedTaskState> CreateTaskAsync(Guid owner, StartNoteDerivedTaskRequest request,
        NoteDerivedPlan plan, string fingerprint, CancellationToken ct, bool awaitingAsr = false)
    {
        await using var lease = await LockAsync(owner, ct);
        await using var lifecycle = await _materials.LockActiveNoteAsync(owner, plan.Input.NoteId, ct);
        var existing = await TryReadTaskAsync(owner, request.TaskId, ct);
        if (existing is not null)
        {
            if (existing.Fingerprint != fingerprint)
                throw Conflict("任务标识已经绑定另一份派生输入，原任务保留");
            var existingRecord = await EnsureArtifactUnlockedAsync(owner, existing.NoteId,
                NoteDerivedArtifactKind.CompleteRecord, ct);
            var existingAnalysis = await EnsureArtifactUnlockedAsync(owner, existing.NoteId,
                NoteDerivedArtifactKind.IndependentAnalysis, ct);
            if (existingRecord.ArtifactId != existing.CompleteRecordArtifactId ||
                existingAnalysis.ArtifactId != existing.IndependentAnalysisArtifactId)
                throw new InvalidDataException("Derived task artifact identity no longer matches storage");
            var chain = await ReadChainUnlockedAsync(owner, request.VersionId, ct);
            if (chain is null || chain.TaskId == request.TaskId)
                await WriteChainUnlockedAsync(owner, request.VersionId, request.TaskId, ct);
            return existing;
        }
        var chained = await TryReadInitialUnlockedAsync(owner, request.VersionId, ct,
            lifecycleLocked: true);
        if (chained is not null && chained.Request.TaskId != request.TaskId)
        {
            if (!SameInitialRequest(chained.Request, request))
                throw Conflict(
                    $"同一材料版本已有整理任务 {chained.Request.TaskId:D}；请使用原任务或显式重试");
            return chained;
        }

        var tasks = Directory.Exists(TasksFolder(owner))
            ? Directory.GetFiles(TasksFolder(owner), "*.json")
            : [];
        if (tasks.Length >= 200) throw new DomainException(41301, "派生任务数量达到200，请归档后继续");
        var active = 0;
        foreach (var path in tasks)
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)) continue;
            var state = await ReadTaskFileAsync(path, owner, id, ct);
            if (IsActive(state)) active++;
        }
        if (active >= 10) throw new DomainException(41301, "本账号待处理派生任务已达10个，请等待或停止部分任务");

        var record = await EnsureArtifactUnlockedAsync(owner, plan.Input.NoteId,
            NoteDerivedArtifactKind.CompleteRecord, ct);
        var analysis = await EnsureArtifactUnlockedAsync(owner, plan.Input.NoteId,
            NoteDerivedArtifactKind.IndependentAnalysis, ct);
        var now = _clock.GetUtcNow();
        var task = new NoteDerivedTaskState
        {
            Owner = owner,
            Request = request,
            Fingerprint = fingerprint,
            NoteId = plan.Input.NoteId,
            InputSha256 = plan.Input.InputSha256,
            ManifestSha256 = plan.Input.ManifestSha256,
            CreatedAt = now,
            UpdatedAt = now,
            AwaitingAsr = awaitingAsr,
            Blocked = plan.Steps.Count == 0 || plan.InitialCoverage.Issues.Count > 0,
            Plan = plan,
            Coverage = plan.InitialCoverage,
            Issues = plan.InitialCoverage.Issues.ToList(),
            Steps = plan.Steps.Select(step => new NoteDerivedStepState
            {
                Key = step.Key,
                Kind = step.Kind,
                DependsOn = step.DependsOn,
                Images = step.Images,
                InputCharacters = step.InputCharacters,
                Audio = step.Audio ?? [],
                TextRanges = step.TextRanges ?? [],
                TranscriptOrdinals = step.TranscriptOrdinals ?? [],
                MaxOutputCharacters = step.MaxOutputCharacters,
                SingleCall = step.SingleCall,
                Attempts = [new()]
            }).ToList(),
            CompleteRecordArtifactId = record.ArtifactId,
            IndependentAnalysisArtifactId = analysis.ArtifactId
        };
        await SaveTaskAsync(task, ct);
        await WriteChainUnlockedAsync(owner, request.VersionId, request.TaskId, ct);
        return task;
    }

    internal async Task<NoteDerivedTaskState> ReadTaskAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        if (taskId == Guid.Empty) throw Invalid("派生任务标识无效");
        var state = await TryReadTaskAsync(owner, taskId, ct);
        return state ?? throw new DomainException(40401, "派生任务不存在");
    }

    /// <summary>
    /// Resolves the one initial paid derived chain for an owner/version. Step retries reuse the
    /// same task id and never allocate a second chain.
    /// </summary>
    internal async Task<NoteDerivedTaskState?> TryReadInitialForVersionAsync(Guid owner,
        Guid versionId, CancellationToken ct)
    {
        if (versionId == Guid.Empty) throw Invalid("材料版本标识无效");
        await using var lease = await LockAsync(owner, ct);
        return await TryReadInitialUnlockedAsync(owner, versionId, ct);
    }

    internal async Task<bool> IsCanonicalInitialAsync(Guid owner, Guid taskId, Guid versionId,
        CancellationToken ct)
    {
        var initial = await TryReadInitialForVersionAsync(owner, versionId, ct);
        return initial?.Request.TaskId == taskId;
    }

    /// <summary>Checks the initial chain while the caller already holds the owner-wide store lease.</summary>
    internal async Task<bool> IsCanonicalInitialLockedAsync(Guid owner, Guid taskId,
        Guid versionId, CancellationToken ct)
    {
        var initial = await TryReadInitialUnlockedAsync(owner, versionId, ct);
        return initial?.Request.TaskId == taskId;
    }

    private async Task<NoteDerivedTaskState?> TryReadInitialUnlockedAsync(Guid owner,
        Guid versionId, CancellationToken ct, bool lifecycleLocked = false)
    {
        var path = ChainPath(owner, versionId);
        if (File.Exists(path))
        {
            var chain = await ReadChainAsync(path, ct);
            if (chain is not null)
            {
                var state = await TryReadTaskAsync(owner, chain.TaskId, ct);
                if (state is not null && state.Request.VersionId == versionId)
                    return state;
            }
        }
        if (!Directory.Exists(TasksFolder(owner))) return null;
        NoteDerivedTaskState? earliest = null;
        foreach (var file in Directory.EnumerateFiles(TasksFolder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id))
                continue;
            var state = await ReadTaskFileAsync(file, owner, id, ct);
            if (state.Request.VersionId != versionId) continue;
            if (earliest is null || state.CreatedAt < earliest.CreatedAt ||
                state.CreatedAt == earliest.CreatedAt &&
                state.Request.TaskId.CompareTo(earliest.Request.TaskId) < 0)
                earliest = state;
        }
        if (earliest is null) return null;
        // A legacy chain lookup also repairs the index. Creation already holds the ledger
        // lease, while a read or a late runner must first fence this write against purge.
        await using var lifecycle = lifecycleLocked ? null :
            await _materials.LockResultWriteAsync(owner, earliest.NoteId, ct);
        await WriteChainUnlockedAsync(owner, versionId, earliest.Request.TaskId, ct);
        return earliest;
    }

    internal static bool SameInitialRequest(StartNoteDerivedTaskRequest left,
        StartNoteDerivedTaskRequest right) =>
        left.VersionId == right.VersionId &&
        left.ExpectedUserId == right.ExpectedUserId &&
        left.AsrTaskId == right.AsrTaskId &&
        Equals(left.Consent, right.Consent);

    private string ChainPath(Guid owner, Guid versionId) =>
        Path.Combine(OwnerFolder(owner), "chains", versionId.ToString("D") + ".json");

    private async Task WriteChainUnlockedAsync(Guid owner, Guid versionId, Guid taskId,
        CancellationToken ct)
    {
        var path = ChainPath(owner, versionId);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, new DerivedChain(taskId), Json, ct);
                await stream.FlushAsync(ct);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private async Task<DerivedChain?> ReadChainUnlockedAsync(Guid owner, Guid versionId,
        CancellationToken ct)
    {
        var path = ChainPath(owner, versionId);
        return File.Exists(path) ? await ReadChainAsync(path, ct) : null;
    }

    private static async Task<DerivedChain?> ReadChainAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var chain = await JsonSerializer.DeserializeAsync<DerivedChain>(stream, Json, ct);
        return chain is { TaskId: var taskId } && taskId != Guid.Empty ? chain : null;
    }

    private sealed record DerivedChain(Guid TaskId);

    internal async Task<NoteDerivedTaskState> UpdateTaskAsync(Guid owner, Guid taskId,
        Action<NoteDerivedTaskState> update, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await UpdateTaskUnlockedAsync(owner, taskId, update, ct);
    }

    // Stop checkpoints and the results of existing attempts may settle while recycled.
    // Creating a plan, claiming a send, retrying and resuming still require an active note.
    internal async Task<NoteDerivedTaskState> UpdateResultAsync(Guid owner, Guid taskId,
        Action<NoteDerivedTaskState> update, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await UpdateTaskUnlockedAsync(owner, taskId, update, ct, allowRecycled: true);
    }

    internal Task<NoteDerivedTaskState> StopTaskAsync(Guid owner, Guid taskId, CancellationToken ct,
        Guid? unsentRequestId = null, Guid? logId = null) =>
        UpdateResultAsync(owner, taskId, current =>
        {
            current.StopRequested = true;
            foreach (var step in current.Steps)
            {
                // A running claim might have reached the provider. Only its worker can
                // identify an attempt rejected before dispatch and cancel that claim.
                var attempt = step.Current;
                var rejected = attempt.Status == "Running" && attempt.RequestId == unsentRequestId;
                if (!rejected && attempt.Status != "Queued") continue;
                if (rejected) attempt.LogId = logId;
                attempt.Status = "Cancelled";
                attempt.ErrorCode = "stopped_by_user";
                attempt.ErrorMessage = "任务已停止，此步骤尚未发送";
            }
        }, ct);

    internal async Task<NoteDerivedTaskState> UpdateCanonicalInitialTaskAsync(Guid owner,
        Guid taskId, Guid versionId, Action<NoteDerivedTaskState> update, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        if (!await IsCanonicalInitialLockedAsync(owner, taskId, versionId, ct))
            throw Conflict("该材料版本已有当前整理链；历史重复任务不能重试或外发");
        return await UpdateTaskUnlockedAsync(owner, taskId, update, ct);
    }

    private async Task<NoteDerivedTaskState> UpdateTaskUnlockedAsync(Guid owner, Guid taskId,
        Action<NoteDerivedTaskState> update, CancellationToken ct, bool allowRecycled = false)
    {
        var state = await ReadTaskAsync(owner, taskId, ct);
        var before = JsonSerializer.Serialize(state, Json);
        update(state);
        var after = JsonSerializer.Serialize(state, Json);
        if (before == after) return state;
        await using var lifecycle = allowRecycled
            ? await _materials.LockResultWriteAsync(owner, state.NoteId, ct)
            : await _materials.LockActiveNoteAsync(owner, state.NoteId, ct);
        state.Revision = Guid.NewGuid();
        state.UpdatedAt = _clock.GetUtcNow();
        await SaveTaskAsync(state, ct);
        return state;
    }

    internal async Task<IReadOnlyList<NoteDerivedTaskState>> ListTasksAsync(Guid owner, Guid? noteId,
        CancellationToken ct)
    {
        if (!Directory.Exists(TasksFolder(owner))) return [];
        var result = new List<NoteDerivedTaskState>();
        foreach (var path in Directory.EnumerateFiles(TasksFolder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)) continue;
            var state = await ReadTaskFileAsync(path, owner, id, ct);
            if (noteId is null || state.NoteId == noteId) result.Add(state);
        }
        return result.OrderByDescending(x => x.CreatedAt).ToArray();
    }

    internal IEnumerable<(Guid Owner, Guid Id)> EnumerateTasks(Guid? owner = null)
    {
        if (!Directory.Exists(Root)) yield break;
        var owners = owner.HasValue ? [owner.Value] : Directory.EnumerateDirectories(Root)
            .Select(Path.GetFileName)
            .Where(x => Guid.TryParseExact(x, "D", out _))
            .Select(x => Guid.Parse(x!))
            .ToArray();
        foreach (var account in owners)
        {
            if (!Directory.Exists(TasksFolder(account))) continue;
            foreach (var path in Directory.EnumerateFiles(TasksFolder(account), "*.json"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id))
                    yield return (account, id);
        }
    }

    public async Task DeleteNoteAsync(Guid owner, Guid noteId, CancellationToken ct = default)
    {
        if (noteId == Guid.Empty) throw Invalid("笔记标识无效");
        await using var ownerLease = await LockAsync(owner, ct);
        var taskFolder = TasksFolder(owner);
        var matching = new List<NoteDerivedTaskState>();
        if (Directory.Exists(taskFolder))
        {
            foreach (var path in Directory.EnumerateFiles(taskFolder, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var taskId))
                    continue;
                var state = await ReadTaskFileAsync(path, owner, taskId, ct);
                if (state.NoteId == noteId) matching.Add(state);
            }
        }

        var runLeases = new List<FileStream>();
        try
        {
            foreach (var state in matching)
            {
                var lease = TryRunLease(owner, state.Request.TaskId);
                if (lease is null)
                    throw Conflict("派生任务正在执行，当前不能删除材料；请等待任务结束或停止后重试");
                runLeases.Add(lease);
            }

            var artifactIds = matching.SelectMany(state => new[]
                {
                    state.CompleteRecordArtifactId,
                    state.IndependentAnalysisArtifactId
                })
                .Where(id => id != Guid.Empty)
                .ToHashSet();
            foreach (var kind in Enum.GetValues<NoteDerivedArtifactKind>())
            {
                var artifactPath = ArtifactPath(owner, noteId, kind);
                if (!File.Exists(artifactPath)) continue;
                try
                {
                    var artifact = await ReadArtifactFileAsync(artifactPath, owner, noteId, kind, ct);
                    artifactIds.Add(artifact.ArtifactId);
                }
                catch (Exception error) when (error is IOException or JsonException or InvalidDataException)
                {
                    // Delete the note-scoped tree even if its locator metadata is damaged.
                }
            }

            foreach (var state in matching)
            {
                var chain = ChainPath(owner, state.Request.VersionId);
                if (File.Exists(chain)) File.Delete(chain);
                File.Delete(TaskPath(owner, state.Request.TaskId));
            }
            var artifactFolder = Path.Combine(ArtifactsFolder(owner), Id(noteId));
            if (Directory.Exists(artifactFolder)) Directory.Delete(artifactFolder, recursive: true);
            foreach (var artifactId in artifactIds)
            {
                var locator = LocatorPath(owner, artifactId);
                if (File.Exists(locator)) File.Delete(locator);
            }
        }
        finally
        {
            foreach (var lease in runLeases) await lease.DisposeAsync();
        }
        foreach (var state in matching)
            File.Delete(TaskPath(owner, state.Request.TaskId) + ".running");
    }

    internal FileStream? TryRunLease(Guid owner, Guid taskId)
    {
        if (taskId == Guid.Empty) return null;
        var path = TaskPath(owner, taskId);
        if (!File.Exists(path)) return null;
        try
        {
            var lease = new FileStream(path + ".running", FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            // Purge may have removed the task between the lookup and taking this lease.
            if (File.Exists(path)) return lease;
            lease.Dispose();
            File.Delete(path + ".running");
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    internal async Task<NoteDerivedArtifactState> EnsureArtifactAsync(Guid owner, Guid noteId,
        NoteDerivedArtifactKind kind, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        await using var lifecycle = await _materials.LockActiveNoteAsync(owner, noteId, ct);
        return await EnsureArtifactUnlockedAsync(owner, noteId, kind, ct);
    }

    internal async Task<NoteDerivedArtifactState> GetArtifactAsync(Guid owner, Guid artifactId,
        CancellationToken ct)
    {
        if (artifactId == Guid.Empty) throw Invalid("派生产物标识无效");
        return await ReadArtifactByIdAsync(owner, artifactId, ct);
    }

    internal async Task<IReadOnlyList<NoteDerivedArtifactState>> ListArtifactsAsync(Guid owner, Guid noteId,
        CancellationToken ct)
    {
        var result = new List<NoteDerivedArtifactState>();
        foreach (var kind in Enum.GetValues<NoteDerivedArtifactKind>())
        {
            var path = ArtifactPath(owner, noteId, kind);
            if (!File.Exists(path)) continue;
            result.Add(await ReadArtifactFileAsync(path, owner, noteId, kind, ct));
        }
        return result;
    }

    internal async Task<IReadOnlyDictionary<Guid, NoteDerivedSearchSnapshot>> ListSearchSnapshotsAsync(
        Guid owner, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        var result = new Dictionary<Guid, NoteDerivedSearchSnapshot>();
        var root = ArtifactsFolder(owner);
        if (!Directory.Exists(root)) return result;

        foreach (var noteFolder in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(noteFolder), "D", out var noteId)) continue;
            var record = "";
            var analysis = "";
            var updatedAt = DateTimeOffset.MinValue;
            foreach (var kind in Enum.GetValues<NoteDerivedArtifactKind>())
            {
                var path = ArtifactPath(owner, noteId, kind);
                if (!File.Exists(path)) continue;
                var artifact = await ReadArtifactFileAsync(path, owner, noteId, kind, ct);
                if (artifact.HeadVersionId is not { } headVersionId) continue;
                var version = await TryReadVersionAsync(owner, artifact, headVersionId, ct);
                if (version is null) continue;
                if (kind == NoteDerivedArtifactKind.CompleteRecord)
                    record = version.ContentMarkdown;
                else
                    analysis = version.ContentMarkdown;
                if (version.CreatedAt > updatedAt) updatedAt = version.CreatedAt;
                if (artifact.UpdatedAt > updatedAt) updatedAt = artifact.UpdatedAt;
            }
            if (record.Length > 0 || analysis.Length > 0)
                result[noteId] = new NoteDerivedSearchSnapshot(record, analysis, updatedAt);
        }
        return result;
    }

    internal async Task<NoteDerivedVersionState> AppendGeneratedAsync(Guid owner, Guid artifactId,
        NoteDerivedVersionDraft draft, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await AppendGeneratedUnlockedAsync(owner, artifactId, draft, ct, verifiedReceipt: false);
    }

    /// <summary>
    /// Holds the owner-wide derived lock for the whole callback. Publication uses this so the
    /// final receipt/task checks and the candidate append are one critical section: a retry,
    /// stop or receipt rewrite cannot slip in between validation and the version write.
    /// </summary>
    internal async Task<T> WithOwnerLeaseAsync<T>(Guid owner, Func<Task<T>> action,
        CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await action();
    }

    internal async Task<NoteDerivedVersionState> AppendGeneratedLockedAsync(Guid owner,
        Guid artifactId, NoteDerivedVersionDraft draft, CancellationToken ct) =>
        await AppendGeneratedUnlockedAsync(owner, artifactId, draft, ct, verifiedReceipt: true);

    private async Task<NoteDerivedVersionState> AppendGeneratedUnlockedAsync(Guid owner,
        Guid artifactId, NoteDerivedVersionDraft draft, CancellationToken ct, bool verifiedReceipt)
    {
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        if (draft.VersionId == Guid.Empty) throw Invalid("派生版本标识无效");
        if (draft.Kind != artifact.Kind) throw Conflict("派生版本类型与产物不一致");
        var existing = await TryReadVersionAsync(owner, artifact, draft.VersionId, ct);
        var idempotencyHash = GeneratedFingerprint(artifact.ArtifactId, draft);
        if (existing is not null)
        {
            if (existing.Author != NoteDerivedVersionAuthor.Model ||
                existing.IdempotencyHash != idempotencyHash)
                throw Conflict("派生版本标识已绑定另一份内容，原版本保留");
            if (artifact.HeadVersionId == existing.VersionId) return existing;

            await using var replayLifecycle = verifiedReceipt
                ? await _materials.LockResultWriteAsync(owner, artifact.NoteId, ct)
                : await _materials.LockActiveNoteAsync(owner, artifact.NoteId, ct);
            artifact = await ReadArtifactByIdAsync(owner, artifact.ArtifactId, ct);
            if (artifact.HeadVersionId != existing.ObservedHeadVersionId) return existing;
            var replayHead = artifact.HeadVersionId is { } replayHeadId
                ? await TryReadVersionAsync(owner, artifact, replayHeadId, ct)
                : null;
            var replayBaseline = await ResolveModelBaselineAsync(owner, artifact, replayHead, ct);
            var canRestoreHead = replayHead is null ||
                replayBaseline is not null && GeneratedContentMatches(replayHead,
                    replayBaseline.ContentSha256, replayBaseline.OverviewFingerprint ??
                    BuildOverviewFingerprint(replayBaseline.OverviewHeadline,
                        replayBaseline.OverviewIntroduction, replayBaseline.OverviewModules));
            if (canRestoreHead)
            {
                artifact.HeadVersionId = existing.VersionId;
                artifact.HeadRevision = Guid.NewGuid();
                artifact.HeadOperationId = null;
                artifact.ModelBaselineVersionId = existing.VersionId;
                artifact.UpdatedAt = _clock.GetUtcNow();
                await SaveArtifactAsync(artifact, ct);
            }
            return existing;
        }

        await using var lifecycle = verifiedReceipt
            ? await _materials.LockResultWriteAsync(owner, artifact.NoteId, ct)
            : await _materials.LockActiveNoteAsync(owner, artifact.NoteId, ct);
        var head = artifact.HeadVersionId is { } headId
            ? await TryReadVersionAsync(owner, artifact, headId, ct)
            : null;
        var modelBaseline = await ResolveModelBaselineAsync(owner, artifact, head, ct);
        var contentHash = Hash(draft.ContentMarkdown);
        var overviewFingerprint = artifact.Kind == NoteDerivedArtifactKind.IndependentAnalysis
            ? BuildOverviewFingerprint(draft.OverviewHeadline, draft.OverviewIntroduction,
                draft.OverviewModules)
            : null;
        var version = new NoteDerivedVersionState
        {
            Owner = owner,
            ArtifactId = artifact.ArtifactId,
            NoteId = artifact.NoteId,
            Kind = artifact.Kind,
            VersionId = draft.VersionId,
            Author = NoteDerivedVersionAuthor.Model,
            IdempotencyHash = idempotencyHash,
            ParentVersionId = draft.ParentVersionId,
            ObservedHeadVersionId = artifact.HeadVersionId,
            SourceCompleteRecordVersionId = draft.SourceCompleteRecordVersionId,
            SourceVersionId = draft.SourceVersionId,
            GenerationTaskId = draft.GenerationTaskId,
            ContentMarkdown = draft.ContentMarkdown,
            TitleSuggestion = draft.TitleSuggestion,
            Tags = draft.Tags.ToList(),
            OverviewModules = draft.OverviewModules.ToList(),
            OverviewHeadline = draft.OverviewHeadline,
            OverviewIntroduction = draft.OverviewIntroduction,
            OverviewFingerprint = overviewFingerprint,
            Recommendations = draft.Recommendations?.ToList(),
            ContentSha256 = contentHash,
            InputSha256 = draft.InputSha256,
            ManifestSha256 = draft.ManifestSha256,
            PlanVersion = draft.PlanVersion,
            PromptVersion = draft.PromptVersion,
            AiCallLogId = draft.AiCallLogId,
            ModelProfileId = draft.ModelProfileId,
            ModelRevision = draft.ModelRevision,
            ModelEndpoint = draft.ModelEndpoint,
            Coverage = draft.Coverage,
            CreatedAt = _clock.GetUtcNow()
        };
        await SaveVersionAsync(version, ct);
        var mayAdopt = head is null ||
            modelBaseline is not null && GeneratedContentMatches(head, modelBaseline.ContentSha256,
                modelBaseline.OverviewFingerprint ?? BuildOverviewFingerprint(
                    modelBaseline.OverviewHeadline, modelBaseline.OverviewIntroduction,
                    modelBaseline.OverviewModules));
        if (mayAdopt)
        {
            artifact.HeadVersionId = version.VersionId;
            artifact.HeadRevision = Guid.NewGuid();
            artifact.HeadOperationId = null;
            artifact.ModelBaselineVersionId = version.VersionId;
        }
        artifact.UpdatedAt = version.CreatedAt;
        await SaveArtifactAsync(artifact, ct);
        return version;
    }

    internal async Task<NoteDerivedMutationDto> AppendManualAsync(Guid owner, Guid artifactId,
        SaveNoteDerivedManualRevisionRequest request, CancellationToken ct)
    {
        if (request.RevisionId == Guid.Empty) throw Invalid("人工修订标识无效");
        if (request.ContentMarkdown is null ||
            request.ContentMarkdown.Length > NoteDerivedLimits.MaxDerivedContentCharacters)
            throw new DomainException(41301, "人工修订正文超过允许长度，原稿保留");
        await using var lease = await LockAsync(owner, ct);
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        var existing = await TryReadVersionAsync(owner, artifact, request.RevisionId, ct);
        var idempotencyHash = ManualFingerprint(artifact.ArtifactId, request);
        if (existing is not null)
        {
            if (existing.Author != NoteDerivedVersionAuthor.User ||
                existing.IdempotencyHash != idempotencyHash)
                throw Conflict("人工修订标识已绑定另一份内容，原稿保留");
            if (!existing.HasConflict && artifact.HeadVersionId != existing.VersionId &&
                artifact.HeadVersionId == existing.ObservedHeadVersionId &&
                artifact.HeadRevision == request.ExpectedHeadRevision &&
                request.ExpectedHeadVersionId == existing.ObservedHeadVersionId)
            {
                await using var replayLifecycle = await _materials.LockActiveNoteAsync(owner,
                    artifact.NoteId, ct);
                artifact = await ReadArtifactByIdAsync(owner, artifact.ArtifactId, ct);
                if (artifact.HeadVersionId == existing.ObservedHeadVersionId &&
                    artifact.HeadRevision == request.ExpectedHeadRevision)
                {
                    artifact.HeadVersionId = existing.VersionId;
                    artifact.HeadRevision = Guid.NewGuid();
                    artifact.HeadOperationId = null;
                    artifact.UpdatedAt = _clock.GetUtcNow();
                    await SaveArtifactAsync(artifact, ct);
                }
            }
            var isHead = artifact.HeadVersionId == existing.VersionId;
            return new(await DescribeArtifactAsync(owner, artifact, ct), existing.VersionId,
                existing.HasConflict, isHead);
        }

        if (artifact.HeadVersionId is null)
            throw Conflict("请先明确选择一个派生版本，再创建人工修订");
        if (request.ExpectedHeadVersionId is null)
            throw Conflict("人工修订必须绑定当前人工/选中版本");
        var parent = await TryReadVersionAsync(owner, artifact, request.ExpectedHeadVersionId.Value, ct)
            ?? throw Conflict("提交所基于的派生版本不存在，请刷新后重试");

        await using var lifecycle = await _materials.LockActiveNoteAsync(owner, artifact.NoteId, ct);
        var matches = artifact.HeadRevision == request.ExpectedHeadRevision &&
            artifact.HeadVersionId == request.ExpectedHeadVersionId;
        var hasStructuredOverview = request.OverviewModules is not null ||
            request.OverviewHeadline is not null || request.OverviewIntroduction is not null;
        if (artifact.Kind == NoteDerivedArtifactKind.IndependentAnalysis &&
            hasStructuredOverview &&
            (!request.EditSessionId.HasValue || request.EditSessionId.Value == Guid.Empty))
            throw Invalid("概览编辑会话标识无效");
        IReadOnlyList<NoteDerivedOverviewModuleDto> overviewModules;
        string? overviewHeadline;
        string? overviewIntroduction;
        if (artifact.Kind == NoteDerivedArtifactKind.IndependentAnalysis &&
            !hasStructuredOverview)
        {
            overviewModules = parent.OverviewModules?.ToList() ?? [];
            overviewHeadline = parent.OverviewHeadline;
            overviewIntroduction = parent.OverviewIntroduction;
        }
        else
        {
            try
            {
                overviewModules = request.OverviewModules is null
                    ? parent.OverviewModules?.ToList() ?? []
                    : NoteDerivedStructuredOutput.ValidateManualOverviewModules(request.OverviewModules);
            }
            catch (InvalidDataException error)
            {
                throw Invalid(error.Message);
            }
            overviewHeadline = request.OverviewHeadline ?? parent.OverviewHeadline;
            overviewIntroduction = request.OverviewIntroduction ?? parent.OverviewIntroduction;
        }
        if (artifact.Kind != NoteDerivedArtifactKind.IndependentAnalysis &&
            (request.OverviewModules is not null || request.OverviewHeadline is not null ||
             request.OverviewIntroduction is not null || request.EditSessionId is not null))
            throw Invalid("只有概览产物可以提交概览内容");
        var contentMarkdown = request.ContentMarkdown;
        if (artifact.Kind == NoteDerivedArtifactKind.IndependentAnalysis &&
            hasStructuredOverview)
        {
            try
            {
                NoteDerivedStructuredOutput.ValidateManualOverviewText(overviewHeadline,
                    overviewIntroduction);
            }
            catch (InvalidDataException error)
            {
                throw Invalid(error.Message);
            }
            contentMarkdown = NoteDerivedStructuredOutput.BuildManualOverviewMarkdown(
                overviewHeadline!, overviewIntroduction!, overviewModules);
        }
        if (contentMarkdown.Length > NoteDerivedLimits.MaxDerivedContentCharacters)
            throw new DomainException(41301, "人工修订正文超过允许长度，原稿保留");
        var contentHash = Hash(contentMarkdown);
        var overviewFingerprint = artifact.Kind == NoteDerivedArtifactKind.IndependentAnalysis
            ? BuildOverviewFingerprint(overviewHeadline, overviewIntroduction, overviewModules)
            : null;
        var version = new NoteDerivedVersionState
        {
            Owner = owner,
            ArtifactId = artifact.ArtifactId,
            NoteId = artifact.NoteId,
            Kind = artifact.Kind,
            VersionId = request.RevisionId,
            Author = NoteDerivedVersionAuthor.User,
            IdempotencyHash = idempotencyHash,
            ParentVersionId = parent.VersionId,
            ObservedHeadVersionId = artifact.HeadVersionId,
            SourceCompleteRecordVersionId = parent.SourceCompleteRecordVersionId,
            SourceVersionId = parent.SourceVersionId,
            GenerationTaskId = null,
            ContentMarkdown = contentMarkdown,
            TitleSuggestion = parent.TitleSuggestion,
            Tags = parent.Tags?.ToList() ?? [],
            OverviewModules = overviewModules.ToList(),
            OverviewHeadline = overviewHeadline,
            OverviewIntroduction = overviewIntroduction,
            OverviewFingerprint = overviewFingerprint,
            Recommendations = parent.Recommendations?.ToList(),
            ContentSha256 = contentHash,
            InputSha256 = parent.InputSha256,
            ManifestSha256 = parent.ManifestSha256,
            PlanVersion = parent.PlanVersion,
            PromptVersion = parent.PromptVersion,
            Coverage = parent.Coverage,
            HasConflict = !matches,
            CreatedAt = _clock.GetUtcNow()
        };
        await SaveVersionAsync(version, ct);
        if (matches)
        {
            artifact.HeadVersionId = version.VersionId;
            artifact.HeadRevision = Guid.NewGuid();
            artifact.HeadOperationId = null;
        }
        artifact.UpdatedAt = version.CreatedAt;
        await SaveArtifactAsync(artifact, ct);
        return new(await DescribeArtifactAsync(owner, artifact, ct), version.VersionId,
            version.HasConflict, artifact.HeadVersionId == version.VersionId);
    }

    internal async Task<NoteDerivedArtifactDto> SelectHeadAsync(Guid owner, Guid artifactId,
        SelectNoteDerivedVersionRequest request, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        var version = await TryReadVersionAsync(owner, artifact, request.VersionId, ct)
            ?? throw new DomainException(40401, "派生版本不存在");
        if (artifact.HeadRevision != request.ExpectedHeadRevision)
            throw Conflict("派生产物 head 已变化，请重新比较后选择；当前版本保留");
        if (artifact.HeadVersionId != version.VersionId)
        {
            await using var lifecycle = await _materials.LockActiveNoteAsync(owner, artifact.NoteId, ct);
            artifact.HeadVersionId = version.VersionId;
            artifact.HeadRevision = Guid.NewGuid();
            artifact.HeadOperationId = null;
            if (version.Author == NoteDerivedVersionAuthor.Model)
                artifact.ModelBaselineVersionId = version.VersionId;
            artifact.UpdatedAt = _clock.GetUtcNow();
            await SaveArtifactAsync(artifact, ct);
        }
        return await DescribeArtifactAsync(owner, artifact, ct);
    }

    internal async Task<NoteDerivedArtifactDto> SelectHeadForHistoryAsync(Guid owner,
        Guid artifactId, Guid expectedHeadVersionId, Guid expectedHeadRevision,
        Guid targetVersionId, Guid operationId, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        if (artifact.HeadVersionId == targetVersionId && artifact.HeadOperationId == operationId)
            return await DescribeArtifactAsync(owner, artifact, ct);
        if (artifact.HeadVersionId == targetVersionId)
            throw Conflict("概览历史操作未推进当前 head，请刷新后重新核对");
        if (artifact.HeadVersionId != expectedHeadVersionId ||
            artifact.HeadRevision != expectedHeadRevision)
            throw Conflict("概览当前版本已变化，请刷新后重新核对撤销或重做");
        var version = await TryReadVersionAsync(owner, artifact, targetVersionId, ct)
            ?? throw new DomainException(40401, "概览历史版本不存在");
        await using var lifecycle = await _materials.LockActiveNoteAsync(owner, artifact.NoteId, ct);
        artifact.HeadVersionId = version.VersionId;
        artifact.HeadRevision = Guid.NewGuid();
        artifact.HeadOperationId = operationId;
        artifact.UpdatedAt = _clock.GetUtcNow();
        await SaveArtifactAsync(artifact, ct);
        return await DescribeArtifactAsync(owner, artifact, ct);
    }

    internal async Task<NoteDerivedVersionDto> GetVersionAsync(Guid owner, Guid artifactId, Guid versionId,
        CancellationToken ct)
    {
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        return await GetVersionAsync(owner, artifact, versionId, ct);
    }

    internal async Task<NoteDerivedVersionDto> GetVersionAsync(Guid owner, NoteDerivedArtifactState artifact,
        Guid versionId, CancellationToken ct)
    {
        var version = await TryReadVersionAsync(owner, artifact, versionId, ct)
            ?? throw new DomainException(40401, "派生版本不存在");
        return DescribeVersion(artifact, version);
    }

    internal async Task<string> GetSourceReferenceCorpusAsync(Guid owner, Guid artifactId,
        Guid versionId, CancellationToken ct)
    {
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        if (artifact.Kind is not (NoteDerivedArtifactKind.CompleteRecord or
            NoteDerivedArtifactKind.IndependentAnalysis))
            throw Invalid("来源引用正文只能读取完整记录或独立分析产物");

        var version = await TryReadVersionAsync(owner, artifact, versionId, ct)
            ?? throw new DomainException(40401, "派生版本不存在");
        var visited = new HashSet<Guid>();
        while (true)
        {
            if (!visited.Add(version.VersionId))
                throw new InvalidDataException("Derived version parent chain contains a cycle");
            if (version.Author == NoteDerivedVersionAuthor.Model &&
                version.GenerationTaskId is { } taskId)
            {
                var task = await ReadTaskAsync(owner, taskId, ct);
                var taskArtifactId = artifact.Kind == NoteDerivedArtifactKind.CompleteRecord
                    ? task.CompleteRecordArtifactId : task.IndependentAnalysisArtifactId;
                if (task.NoteId != artifact.NoteId || taskArtifactId != artifact.ArtifactId ||
                    task.Request.VersionId != version.SourceVersionId)
                    throw new InvalidDataException("Derived source task does not match its version");
                return SourceReferenceCorpus(task.Plan.Input);
            }

            if (version.ParentVersionId is not { } parentVersionId)
                throw new DomainException(40401, "派生版本没有可核对的固定源正文");
            version = await TryReadVersionAsync(owner, artifact, parentVersionId, ct)
                ?? throw new DomainException(40401, "派生版本的原始生成版本不存在");
        }
    }

    private static string SourceReferenceCorpus(NoteDerivedInputSnapshot input)
    {
        var sections = new List<string>(1 + input.Transcripts.Count);
        if (!string.IsNullOrWhiteSpace(input.NoteMarkdown))
            sections.Add(input.NoteMarkdown);
        else
            sections.AddRange(input.TextBlocks.OrderBy(item => item.Ordinal).Select(item => item.Text));
        sections.AddRange(input.Transcripts.OrderBy(item => item.Ordinal).Select(item => item.Text));
        return string.Join("\n\n", sections.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    internal async Task<NoteDerivedArtifactDto> DescribeArtifactAsync(Guid owner, Guid artifactId,
        CancellationToken ct)
    {
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        return await DescribeArtifactAsync(owner, artifact, ct);
    }

    internal async Task<bool> IsHeadFromHistoryOperationAsync(Guid owner, Guid artifactId,
        Guid targetVersionId, Guid operationId, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        var artifact = await ReadArtifactByIdAsync(owner, artifactId, ct);
        return artifact.HeadVersionId == targetVersionId &&
            artifact.HeadOperationId == operationId;
    }

    internal static string DescribePhase(NoteDerivedTaskState state)
    {
        if (state.AwaitingAsr && state.StopRequested) return "Stopped";
        if (state.AwaitingAsr) return "WaitingForAsr";
        if (state.Request.AsrTaskId is not null && state.StopRequested &&
            (state.Plan is null || state.Plan.Input.Transcripts.Count == 0))
            return "Stopped";
        if (state.Blocked) return "Blocked";
        if (state.Steps.Count > 0 && state.Steps.All(x => x.Current.Status == "Succeeded")) return "Succeeded";
        if (state.StopRequested) return "Stopped";
        if (state.Steps.Any(x => x.Current.Status == "Running")) return "Running";
        if (state.Steps.Any(x => x.Current.Status == "Queued")) return "Queued";
        return "NeedsAttention";
    }

    internal static bool IsActive(NoteDerivedTaskState state) =>
        !state.StopRequested && (state.AwaitingAsr || !state.Blocked && state.Steps.Any(x =>
            x.Current.Status == "Running" ||
            !state.StopRequested && x.Current.Status == "Queued"));

    internal static bool NeedsAsrRecovery(NoteDerivedTaskState state) =>
        state.Request.AsrTaskId is not null &&
        !state.AwaitingAsr &&
        !state.Blocked &&
        (state.Plan is null ||
         state.Plan.Input.Audio.Count == 0 && state.Plan.Input.Transcripts.Count == 0);

    internal static NoteDerivedTaskDto DescribeTask(NoteDerivedTaskState state) => new(
        state.Request.TaskId,
        state.Revision,
        state.NoteId,
        state.Request.VersionId,
        state.Request.AsrTaskId,
        state.Plan?.Input?.AsrRevision,
        state.InputSha256,
        state.ManifestSha256,
        DescribePhase(state),
        state.Request.Consent,
        state.Coverage,
        [
            new(state.CompleteRecordArtifactId, NoteDerivedArtifactKind.CompleteRecord, null),
            new(state.IndependentAnalysisArtifactId, NoteDerivedArtifactKind.IndependentAnalysis, null)
        ],
        state.Issues,
        state.Steps.Take(10).Select(DescribeStep).ToArray(),
        state.Plan?.PlanVersion ?? NoteDerivedLimits.PlanVersion,
        state.CreatedAt,
        state.UpdatedAt,
        state.StopRequested,
        IsCanonicalInitial: false,
        AwaitingAsr: state.AwaitingAsr,
        OrganizationMode: state.Request.Organization?.Mode ?? NoteOrganizationMode.Auto);

    internal static NoteDerivedStepDto DescribeStep(NoteDerivedStepState step) => new(
        step.Key,
        DisplayKind(step.Kind),
        step.Current.Status,
        step.DependsOn,
        step.Attempts.Select(x => new NoteDerivedAttemptDto(
            x.RequestId, x.LogId, x.Status, x.ErrorCode, x.ErrorMessage)).ToArray());

    internal static NoteDerivedStepDisplayKind DisplayKind(NoteDerivedStepKind kind) => kind switch
    {
        NoteDerivedStepKind.ImageEvidence => NoteDerivedStepDisplayKind.ImageEvidence,
        // The public display enum is pinned by older native clients. Text batches are
        // identified by their stable step key and rendered explicitly by newer clients.
        NoteDerivedStepKind.TextEvidence => NoteDerivedStepDisplayKind.ImageEvidence,
        NoteDerivedStepKind.AnalysisSynthesis => NoteDerivedStepDisplayKind.AnalysisSynthesis,
        _ => NoteDerivedStepDisplayKind.RecordSynthesis
    };

    private async Task<NoteDerivedArtifactState> EnsureArtifactUnlockedAsync(Guid owner, Guid noteId,
        NoteDerivedArtifactKind kind, CancellationToken ct)
    {
        if (noteId == Guid.Empty) throw Invalid("笔记标识无效");
        var path = ArtifactPath(owner, noteId, kind);
        if (File.Exists(path))
        {
            var existing = await ReadArtifactFileAsync(path, owner, noteId, kind, ct);
            await EnsureLocatorAsync(existing, ct);
            return existing;
        }
        var now = _clock.GetUtcNow();
        var artifact = new NoteDerivedArtifactState
        {
            Owner = owner,
            ArtifactId = Guid.NewGuid(),
            NoteId = noteId,
            Kind = kind,
            CreatedAt = now,
            UpdatedAt = now
        };
        await SaveArtifactAsync(artifact, ct);
        return artifact;
    }

    private async Task<NoteDerivedArtifactState> ReadArtifactByIdAsync(Guid owner, Guid artifactId,
        CancellationToken ct)
    {
        var locatorPath = LocatorPath(owner, artifactId);
        if (File.Exists(locatorPath))
        {
            try
            {
                var locator = await ReadAsync<ArtifactLocator>(locatorPath, ct);
                if (locator.ArtifactId == artifactId)
                {
                    var artifact = await ReadArtifactFileAsync(ArtifactPath(owner, locator.NoteId, locator.Kind),
                        owner, locator.NoteId, locator.Kind, ct);
                    if (artifact.ArtifactId == artifactId) return artifact;
                }
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException or DomainException)
            {
                // A stale or interrupted locator is repaired below from the owner's bounded artifact set.
            }
        }
        return await RecoverArtifactLocatorAsync(owner, artifactId, ct)
            ?? throw new DomainException(40401, "派生产物不存在");
    }

    private async Task<NoteDerivedArtifactState> ReadArtifactFileAsync(string path, Guid owner, Guid noteId,
        NoteDerivedArtifactKind kind, CancellationToken ct)
    {
        if (!File.Exists(path)) throw new DomainException(40401, "派生产物不存在");
        var artifact = await ReadAsync<NoteDerivedArtifactState>(path, ct);
        if (artifact.SchemaVersion != 1 || artifact.Owner != owner || artifact.NoteId != noteId ||
            artifact.Kind != kind || artifact.ArtifactId == Guid.Empty)
            throw new InvalidDataException("Invalid derived artifact state");
        return artifact;
    }

    private async Task SaveArtifactAsync(NoteDerivedArtifactState artifact, CancellationToken ct)
    {
        await WriteAsync(ArtifactPath(artifact.Owner, artifact.NoteId, artifact.Kind), artifact, ct);
        await WriteLocatorAsync(artifact, ct);
    }

    private async Task EnsureLocatorAsync(NoteDerivedArtifactState artifact, CancellationToken ct)
    {
        var path = LocatorPath(artifact.Owner, artifact.ArtifactId);
        if (File.Exists(path))
        {
            try
            {
                var locator = await ReadAsync<ArtifactLocator>(path, ct);
                if (locator.ArtifactId == artifact.ArtifactId && locator.NoteId == artifact.NoteId &&
                    locator.Kind == artifact.Kind) return;
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException)
            {
                // Rewrite only the derived index; the immutable artifact remains authoritative.
            }
        }
        await WriteLocatorAsync(artifact, ct);
    }

    private Task WriteLocatorAsync(NoteDerivedArtifactState artifact, CancellationToken ct) =>
        WriteAsync(LocatorPath(artifact.Owner, artifact.ArtifactId),
            new ArtifactLocator(artifact.ArtifactId, artifact.NoteId, artifact.Kind), ct);

    private async Task<NoteDerivedArtifactState?> RecoverArtifactLocatorAsync(Guid owner, Guid artifactId,
        CancellationToken ct)
    {
        var root = ArtifactsFolder(owner);
        if (!Directory.Exists(root)) return null;
        var paths = Directory.EnumerateFiles(root, "artifact.json", SearchOption.AllDirectories)
            .Take(MaxArtifactScan + 1).ToArray();
        if (paths.Length > MaxArtifactScan)
            throw new DomainException(50301, "派生产物索引需要修复，当前扫描数量超过安全上限");
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var artifact = await ReadAsync<NoteDerivedArtifactState>(path, ct);
                if (artifact.SchemaVersion != 1 || artifact.Owner != owner || artifact.ArtifactId != artifactId ||
                    artifact.NoteId == Guid.Empty || !Enum.IsDefined(artifact.Kind)) continue;
                var expectedPath = ArtifactPath(owner, artifact.NoteId, artifact.Kind);
                if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
                    continue;
                // A read-side repair must not recreate the index after permanent cleanup.
                await using var lifecycle = await _materials.LockResultWriteAsync(owner, artifact.NoteId, ct);
                if (!File.Exists(expectedPath)) continue;
                await WriteLocatorAsync(artifact, ct);
                return artifact;
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException)
            {
                // Ignore only a corrupt unrelated artifact file and continue the bounded owner scan.
            }
        }
        return null;
    }

    private async Task<NoteDerivedVersionState?> TryReadVersionAsync(Guid owner,
        NoteDerivedArtifactState artifact, Guid versionId, CancellationToken ct)
    {
        var path = VersionPath(owner, artifact.NoteId, artifact.Kind, versionId);
        if (!File.Exists(path)) return null;
        var version = await ReadAsync<NoteDerivedVersionState>(path, ct);
        if (version.SchemaVersion != 1 || version.Owner != owner || version.ArtifactId != artifact.ArtifactId ||
            version.NoteId != artifact.NoteId || version.Kind != artifact.Kind || version.VersionId != versionId)
            throw new InvalidDataException("Invalid derived version state");
        return version;
    }

    private async Task<NoteDerivedVersionState?> ResolveModelBaselineAsync(Guid owner,
        NoteDerivedArtifactState artifact, NoteDerivedVersionState? head, CancellationToken ct)
    {
        if (artifact.ModelBaselineVersionId is { } baselineId)
        {
            var stored = await TryReadVersionAsync(owner, artifact, baselineId, ct);
            if (stored?.Author == NoteDerivedVersionAuthor.Model) return stored;
            artifact.ModelBaselineVersionId = null;
        }

        var candidate = head;
        var visited = new HashSet<Guid>();
        while (candidate is not null && visited.Add(candidate.VersionId))
        {
            if (candidate.Author == NoteDerivedVersionAuthor.Model)
            {
                artifact.ModelBaselineVersionId = candidate.VersionId;
                return candidate;
            }
            if (candidate.ParentVersionId is not { } parentId) break;
            candidate = await TryReadVersionAsync(owner, artifact, parentId, ct);
        }
        return null;
    }

    private Task SaveVersionAsync(NoteDerivedVersionState version, CancellationToken ct) =>
        WriteAsync(VersionPath(version.Owner, version.NoteId, version.Kind, version.VersionId), version, ct);

    internal async Task<NoteDerivedArtifactDto> DescribeArtifactAsync(Guid owner,
        NoteDerivedArtifactState artifact, CancellationToken ct)
    {
        var versions = new List<NoteDerivedVersionState>();
        var folder = VersionsFolder(owner, artifact.NoteId, artifact.Kind);
        if (Directory.Exists(folder))
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)) continue;
                var version = await TryReadVersionAsync(owner, artifact, id, ct);
                if (version is not null) versions.Add(version);
            }
        }
        return new(
            artifact.ArtifactId,
            artifact.NoteId,
            artifact.Kind,
            artifact.HeadRevision,
            artifact.HeadVersionId,
            versions.OrderByDescending(x => x.CreatedAt).Select(x => new NoteDerivedVersionSummaryDto(
                x.VersionId, x.Author, x.SourceVersionId, x.ParentVersionId, x.SourceCompleteRecordVersionId,
                x.GenerationTaskId, x.ContentSha256, x.HasConflict, x.CreatedAt,
                artifact.HeadVersionId == x.VersionId)).ToArray());
    }

    private static NoteDerivedVersionDto DescribeVersion(NoteDerivedArtifactState artifact,
        NoteDerivedVersionState version) => new(
        version.VersionId,
        version.ArtifactId,
        version.Kind,
        version.Author,
        version.ParentVersionId,
        version.ObservedHeadVersionId,
        version.SourceCompleteRecordVersionId,
        version.SourceVersionId,
        version.GenerationTaskId,
        version.ContentMarkdown,
        version.ContentSha256,
        version.InputSha256,
        version.ManifestSha256,
        version.PlanVersion,
        version.PromptVersion,
        version.AiCallLogId,
        version.ModelProfileId,
        version.ModelRevision,
        version.ModelEndpoint,
        version.Coverage,
        version.HasConflict,
        version.CreatedAt,
        artifact.HeadVersionId == version.VersionId,
        version.TitleSuggestion,
        version.Tags ?? [],
        version.OverviewModules ?? [],
        version.OverviewHeadline,
        version.OverviewIntroduction,
        version.Recommendations);

    private async Task<NoteDerivedTaskState?> TryReadTaskAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        var path = TaskPath(owner, taskId);
        return File.Exists(path) ? await ReadTaskFileAsync(path, owner, taskId, ct) : null;
    }

    private async Task<NoteDerivedTaskState> ReadTaskFileAsync(string path, Guid owner, Guid taskId,
        CancellationToken ct)
    {
        var state = await ReadAsync<NoteDerivedTaskState>(path, ct);
        if (state.SchemaVersion != 1 || state.Owner != owner || state.Request.TaskId != taskId)
            throw new InvalidDataException("Invalid derived task state");
        return state;
    }

    private Task SaveTaskAsync(NoteDerivedTaskState task, CancellationToken ct) =>
        WriteAsync(TaskPath(task.Owner, task.Request.TaskId), task, ct);

    private string OwnerFolder(Guid owner)
    {
        if (owner == Guid.Empty) throw new DomainException(40101, "请先登录");
        return Path.Combine(Root, owner.ToString("D"));
    }

    private string ArtifactsFolder(Guid owner) => Path.Combine(OwnerFolder(owner), "artifacts");
    private string ArtifactFolder(Guid owner, Guid noteId, NoteDerivedArtifactKind kind) =>
        Path.Combine(ArtifactsFolder(owner), Id(noteId), kind.ToString());
    private string ArtifactPath(Guid owner, Guid noteId, NoteDerivedArtifactKind kind) =>
        Path.Combine(ArtifactFolder(owner, noteId, kind), "artifact.json");
    private string VersionsFolder(Guid owner, Guid noteId, NoteDerivedArtifactKind kind) =>
        Path.Combine(ArtifactFolder(owner, noteId, kind), "versions");
    private string VersionPath(Guid owner, Guid noteId, NoteDerivedArtifactKind kind, Guid versionId) =>
        Path.Combine(VersionsFolder(owner, noteId, kind), Id(versionId) + ".json");
    private string LocatorPath(Guid owner, Guid artifactId) =>
        Path.Combine(OwnerFolder(owner), "artifact-index", Id(artifactId) + ".json");
    private string TasksFolder(Guid owner) => Path.Combine(OwnerFolder(owner), "tasks");
    private string TaskPath(Guid owner, Guid taskId) => Path.Combine(TasksFolder(owner), Id(taskId) + ".json");

    private async Task<FileStream> LockAsync(Guid owner, CancellationToken ct)
    {
        var folder = OwnerFolder(owner);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "derived.lock");
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                await Task.Delay(50, ct);
            }
            catch (IOException)
            {
                throw new DomainException(50301, "本账号的派生产物操作尚在进行，请稍后重试");
            }
        }
    }

    private static async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct)
            ?? throw new InvalidDataException("Invalid derived storage metadata");
    }

    private static Task WriteAsync<T>(string path, T value, CancellationToken ct) =>
        WriteFileAsync(path, stream => JsonSerializer.SerializeAsync(stream, value, Json, ct), ct);

    private static async Task WriteFileAsync(string path, Func<FileStream, Task> write, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                await write(stream);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string Id(Guid id)
    {
        if (id == Guid.Empty) throw Invalid("标识无效");
        return id.ToString("D");
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string BuildOverviewFingerprint(string? headline, string? introduction,
        IReadOnlyList<NoteDerivedOverviewModuleDto>? modules)
    {
        var normalized = new
        {
            headline = headline ?? string.Empty,
            introduction = introduction ?? string.Empty,
            modules = (modules ?? []).Select(module => new
            {
                key = module.Key,
                kind = module.Kind,
                title = module.Title,
                contentMarkdown = module.ContentMarkdown
            }).ToArray()
        };
        return Hash(JsonSerializer.Serialize(normalized, Json));
    }

    private static bool GeneratedContentMatches(NoteDerivedVersionState? version,
        string contentHash, string? overviewFingerprint)
    {
        if (version is null || version.ContentSha256 != contentHash) return false;
        if (version.Kind != NoteDerivedArtifactKind.IndependentAnalysis) return true;
        var storedFingerprint = version.OverviewFingerprint ?? BuildOverviewFingerprint(
            version.OverviewHeadline, version.OverviewIntroduction, version.OverviewModules);
        return string.Equals(storedFingerprint, overviewFingerprint, StringComparison.Ordinal);
    }

    private static string GeneratedFingerprint(Guid artifactId, NoteDerivedVersionDraft draft) =>
        Hash(JsonSerializer.Serialize(new { artifactId, draft }, Json));

    private static string ManualFingerprint(Guid artifactId, SaveNoteDerivedManualRevisionRequest request) =>
        Hash(JsonSerializer.Serialize(new
        {
            artifactId,
            request = request with { EditSessionId = null }
        }, Json));

    private static DomainException Invalid(string message) => new(40001, message);
    private static DomainException Conflict(string message) => new(40901, message);

    private sealed record ArtifactLocator(Guid ArtifactId, Guid NoteId, NoteDerivedArtifactKind Kind);
}

internal sealed record NoteDerivedSearchSnapshot(
    string CompleteRecord,
    string IndependentAnalysis,
    DateTimeOffset UpdatedAt);
