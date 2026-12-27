using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Operations;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.Services;
using Xunit;

namespace Pim.UnitTests.Harness.RealDb;

/// <summary>
/// Q03 PostgreSQL evidence for permanent note purge recovery. The failure is injected at
/// the single SaveChanges that commits the deleted rows, audit row and db_committed phase,
/// after material/ASR/derived files have already been removed. A retry must converge from
/// the durable intent solely; no cleanup handle may depend on the deleted task files.
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class NativeNotePurgeRecoveryRealDbTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-25T02:00:00Z");

    private readonly Guid _user = Guid.Parse("eeeeeeee-1111-2222-3333-444444444444");
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "pim-q03-purge-recovery", Guid.NewGuid().ToString("N"));

    private TempMigrationDatabase? _temp;

    [SkippableFact]
    public async Task Purge_CommitRollbackAfterFilesDeleted_RetryUsesPersistedHandles()
    {
        RealDbTestConnection.SkipIfUnavailable();
        _temp = await TempMigrationDatabase.CreateAsync("wo_q03_note_purge_recovery");
        await _temp.MigrateAsync();
        SeedUser(_temp.Db);

        var options = Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = _root,
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024
        });
        var materials = new NoteMaterialUploadStore(options, new FixedClock(Now));
        var derived = new NoteDerivedStore(options, new FixedClock(Now));
        var asr = new NoteAsrTaskStore(options);
        var note = await SeedNoteAsync(materials, _user, "回滚后重试的笔记");
        var asrTaskId = SeedAsrTask(note);
        var derivedTaskId = SeedDerivedTask(note);
        var asrLog = SeedAiLog(_temp.Db, "native-note-asr-task", asrTaskId);
        var derivedLog = SeedAiLog(_temp.Db, "native-note-derived-task", derivedTaskId);
        var batchJobId = Guid.NewGuid();
        _temp.Db.NoteAsrBatchJobs.Add(new NoteAsrBatchJobEntity
        {
            Id = batchJobId,
            OwnerId = _user,
            TaskId = asrTaskId,
            Status = "Completed",
            Model = "test-model",
            BaseUrl = "https://provider.example/v1/",
            ExpectedCustomIdsJson = "[\"segment-0\"]"
        });
        var batchLog = SeedAiLog(_temp.Db, "note-asr-batch", batchJobId);
        _temp.Db.AiCallImages.Add(new AiCallImageEntity
        {
            LogId = asrLog.Id,
            Name = "frame.png",
            ContentType = "image/png",
            SizeBytes = 4,
            Sha256 = "a"
        });
        _temp.Db.AiCallAudio.Add(new AiCallAudioEntity
        {
            LogId = derivedLog.Id,
            Name = "clip.wav",
            Format = "wav",
            SizeBytes = 4,
            Sha256 = "b"
        });
        await _temp.Db.SaveChangesAsync();
        await materials.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await materials.GetDeletedAsync(_user, note.NoteId);
        Assert.NotNull(deleted);

        var dbOptions = new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(_temp.ConnectionString)
            .Options;
        await using (var failingDb = new FailOnSavePimDbContext(dbOptions, failOnSave: 3))
        {
            var notes = new NativeNoteRecycleService(
                failingDb,
                materials,
                derived,
                asr,
                new AuditLogService(failingDb),
                purgeContributors: [new NoteTaskSuggestionPurgeContributor(failingDb)]);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                notes.PurgeAsync(_user, note.NoteId, deleted!.DeletedAt));
            Assert.Contains("Synthetic purge commit failure", failure.Message);
        }

        // Destructive work already happened, but PostgreSQL rolled back and the ledger
        // tombstone remains so a retry still has an anchor.
        await Assert.ThrowsAsync<DomainException>(() => materials.GetAsync(_user, note.VersionId));
        Assert.False(File.Exists(AsrPath(asrTaskId)));
        Assert.False(File.Exists(DerivedPath(derivedTaskId)));
        Assert.NotNull(await materials.GetDeletedAsync(_user, note.NoteId));

        await using (var verifyDb = new PimDbContext(dbOptions))
        {
            var unpurgedLogs = await verifyDb.AiRequestLogs.AsNoTracking()
                .Where(row => row.Id == asrLog.Id || row.Id == derivedLog.Id || row.Id == batchLog.Id)
                .ToListAsync();
            Assert.Equal(3, unpurgedLogs.Count);
            Assert.All(unpurgedLogs, row => Assert.Equal("private reply", row.ResponseText));
            Assert.All(unpurgedLogs, row => Assert.False(AiRequestContentPurger.IsPurged(row.MetadataJson)));
            Assert.Equal(0, await verifyDb.AuditLogs.CountAsync(row =>
                row.Action == "recycle_bin.note.purge"));
            var intent = await verifyDb.RecycleBinPurgeIntents.AsNoTracking()
                .SingleAsync(row => row.UserId == _user
                    && row.ItemId == note.NoteId
                    && row.Domain == "note");
            Assert.Equal(RecycleBinPurgePhases.Pending, intent.Phase);
            Assert.Null(intent.LeaseToken);
            Assert.Contains(asrTaskId.ToString("D"), intent.AsrTaskIdsJson);
            Assert.Contains(derivedTaskId.ToString("D"), intent.DerivedTaskIdsJson);
            Assert.Contains(asrLog.Id.ToString("D"), intent.AiLogIdsJson);
            Assert.Contains(derivedLog.Id.ToString("D"), intent.AiLogIdsJson);
            Assert.Equal(1, intent.MaterialVersions);
            Assert.Equal(1, intent.AsrTasks);
            Assert.Equal(1, intent.DerivedTasks);
            Assert.Equal(3, intent.AiCalls);
        }

        await using var retryDb = new PimDbContext(dbOptions);
        var retryNotes = new NativeNoteRecycleService(
            retryDb,
            new NoteMaterialUploadStore(options, new FixedClock(Now)),
            new NoteDerivedStore(options, new FixedClock(Now)),
            new NoteAsrTaskStore(options),
            new AuditLogService(retryDb),
            purgeContributors: [new NoteTaskSuggestionPurgeContributor(retryDb)]);
        var result = await retryNotes.PurgeAsync(_user, note.NoteId, deleted!.DeletedAt);

        Assert.Equal(1, result.MaterialVersions);
        Assert.Equal(1, result.AsrTasks);
        Assert.Equal(1, result.DerivedTasks);
        Assert.Equal(3, result.AiCalls);
        Assert.Equal(1, result.AiImages);
        Assert.Equal(1, result.AiAudio);

        await using var finalDb = new PimDbContext(dbOptions);
        AssertPurgedLog(await finalDb.AiRequestLogs.AsNoTracking()
            .SingleAsync(row => row.Id == asrLog.Id));
        AssertPurgedLog(await finalDb.AiRequestLogs.AsNoTracking()
            .SingleAsync(row => row.Id == derivedLog.Id));
        AssertPurgedLog(await finalDb.AiRequestLogs.AsNoTracking()
            .SingleAsync(row => row.Id == batchLog.Id));
        Assert.Null(await finalDb.NoteAsrBatchJobs.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == batchJobId));
        Assert.Equal(0, await finalDb.AiCallImages.CountAsync());
        Assert.Equal(0, await finalDb.AiCallAudio.CountAsync());
        Assert.Equal(1, await finalDb.AuditLogs.CountAsync(row =>
            row.Action == "recycle_bin.note.purge"
            && row.ResourceId == note.NoteId.ToString("D")));
        Assert.Null(await materials.GetDeletedAsync(_user, note.NoteId));
        var completed = await finalDb.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.UserId == _user
                && row.ItemId == note.NoteId
                && row.Domain == "note");
        Assert.Equal(RecycleBinPurgePhases.Completed, completed.Phase);
        Assert.NotNull(completed.CompletedAt);
    }

    [SkippableFact]
    public async Task Purge_LedgerHandleWrittenButTombstoneNotCompleted_RetryFinishes()
    {
        RealDbTestConnection.SkipIfUnavailable();
        _temp = await TempMigrationDatabase.CreateAsync("wo_q03_note_ledger_recovery");
        await _temp.MigrateAsync();
        SeedUser(_temp.Db);

        var options = Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = _root,
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024
        });
        var materials = new NoteMaterialUploadStore(options, new FixedClock(Now));
        var note = await SeedNoteAsync(materials, _user, "台账完成前中断的笔记");
        var asrTaskId = SeedAsrTask(note);
        var asrLog = SeedAiLog(_temp.Db, "native-note-asr-task", asrTaskId);
        await _temp.Db.SaveChangesAsync();
        await materials.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await materials.GetDeletedAsync(_user, note.NoteId);

        // Simulate a crash after ledger handles and material files were handled but before
        // CompletePurgeAsync removed the recycle-bin tombstone.
        var ledgerResult = await materials.PurgeDeletedAsync(
            _user, note.NoteId, deleted!.DeletedAt);
        Assert.Equal(1, ledgerResult.MaterialVersions);
        Assert.NotNull(await materials.GetDeletedAsync(_user, note.NoteId));
        await Assert.ThrowsAsync<DomainException>(() => materials.GetAsync(_user, note.VersionId));

        var dbOptions = new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(_temp.ConnectionString)
            .Options;
        await using var db = new PimDbContext(dbOptions);
        var notes = new NativeNoteRecycleService(
            db,
            new NoteMaterialUploadStore(options, new FixedClock(Now)),
            new NoteDerivedStore(options, new FixedClock(Now)),
            new NoteAsrTaskStore(options),
            new AuditLogService(db),
            purgeContributors: [new NoteTaskSuggestionPurgeContributor(db)]);

        var result = await notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt);

        Assert.Equal(1, result.MaterialVersions);
        Assert.Null(await materials.GetDeletedAsync(_user, note.NoteId));
        AssertPurgedLog(await db.AiRequestLogs.AsNoTracking()
            .SingleAsync(row => row.Id == asrLog.Id));
        Assert.Equal(1, await db.AuditLogs.CountAsync(row =>
            row.Action == "recycle_bin.note.purge"
            && row.ResourceId == note.NoteId.ToString("D")));
    }

    [SkippableFact]
    public async Task FailedPrecheckThenRestore_StaleOrTokenlessPurgeCannotDeleteActiveNote()
    {
        RealDbTestConnection.SkipIfUnavailable();
        _temp = await TempMigrationDatabase.CreateAsync("wo_q03_note_restore_guard");
        await _temp.MigrateAsync();
        SeedUser(_temp.Db);
        await _temp.Db.SaveChangesAsync();

        var options = Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = _root,
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024
        });
        var materials = new NoteMaterialUploadStore(options, new FixedClock(Now));
        var derived = new NoteDerivedStore(options, new FixedClock(Now));
        var asr = new NoteAsrTaskStore(options);
        var note = await SeedNoteAsync(materials, _user, "预检失败后恢复的 PostgreSQL 笔记");
        var asrTaskId = SeedAsrTask(note);
        _temp.Db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
        {
            OwnerId = _user,
            TaskId = asrTaskId,
            NoteId = note.NoteId,
            VersionId = note.VersionId,
            State = "Leased"
        });
        await _temp.Db.SaveChangesAsync();
        await materials.SoftDeleteAsync(_user, note.NoteId);
        var deleted = await materials.GetDeletedAsync(_user, note.NoteId);
        Assert.NotNull(deleted);

        var notes = new NativeNoteRecycleService(
            _temp.Db,
            materials,
            derived,
            asr,
            new AuditLogService(_temp.Db),
            purgeContributors: [new NoteTaskSuggestionPurgeContributor(_temp.Db)]);
        var precheck = await Assert.ThrowsAsync<DomainException>(() =>
            notes.PurgeAsync(_user, note.NoteId, deleted!.DeletedAt));
        Assert.Equal(40901, precheck.ErrorCode);

        var pending = await _temp.Db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.UserId == _user
                && row.Domain == "note"
                && row.ItemId == note.NoteId);
        Assert.Equal(RecycleBinPurgePhases.Pending, pending.Phase);
        Assert.Null(pending.LeaseToken);

        var restore = await notes.RestoreAsync(_user, note.NoteId, deleted.DeletedAt);
        Assert.True(restore.Changed);
        var abandoned = await _temp.Db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == pending.Id);
        Assert.Equal(RecycleBinPurgePhases.Abandoned, abandoned.Phase);
        Assert.Null(abandoned.LeaseToken);

        var expectedRetry = await Assert.ThrowsAsync<DomainException>(() =>
            notes.PurgeAsync(_user, note.NoteId, deleted.DeletedAt));
        var tokenlessRetry = await Assert.ThrowsAsync<DomainException>(() =>
            notes.PurgeAsync(_user, note.NoteId));
        Assert.Equal(40901, expectedRetry.ErrorCode);
        Assert.Equal(40901, tokenlessRetry.ErrorCode);

        var current = await materials.GetCurrentAsync(_user, note.NoteId);
        Assert.Equal(note.VersionId, current.Upload.VersionId);
        Assert.NotNull(await materials.GetAsync(_user, note.VersionId));
        Assert.True(File.Exists(AsrPath(asrTaskId)));
        Assert.NotNull(await _temp.Db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TaskId == asrTaskId && row.NoteId == note.NoteId));
        Assert.Equal(0, await _temp.Db.AuditLogs.CountAsync(row =>
            row.Action == "recycle_bin.note.purge"
            && row.ResourceId == note.NoteId.ToString("D")));
        Assert.Equal(RecycleBinPurgePhases.Abandoned,
            (await _temp.Db.RecycleBinPurgeIntents.AsNoTracking()
                .SingleAsync(row => row.Id == pending.Id)).Phase);
    }

    [SkippableFact]
    public async Task PurgeIntent_StaleLeaseTokenCannotCompleteOrClearNewLease()
    {
        RealDbTestConnection.SkipIfUnavailable();
        _temp = await TempMigrationDatabase.CreateAsync("wo_q03_intent_token");
        await _temp.MigrateAsync();
        SeedUser(_temp.Db);
        await _temp.Db.SaveChangesAsync();

        var options = Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = _root,
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024
        });
        var notes = new NativeNoteRecycleService(
            _temp.Db,
            new NoteMaterialUploadStore(options, new FixedClock(Now)),
            new NoteDerivedStore(options, new FixedClock(Now)),
            new NoteAsrTaskStore(options),
            new AuditLogService(_temp.Db));
        var staleToken = Guid.NewGuid();
        var newToken = Guid.NewGuid();
        var deletedAt = DateTimeOffset.UtcNow;
        var intent = new RecycleBinPurgeIntentEntity
        {
            UserId = _user,
            Domain = "note",
            ItemId = Guid.NewGuid(),
            Generation = deletedAt.ToUniversalTime().UtcTicks.ToString(CultureInfo.InvariantCulture),
            ExpectedDeletedAt = deletedAt,
            Title = "租约令牌回归",
            Phase = RecycleBinPurgePhases.Pending,
            LeaseToken = staleToken,
            LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2)
        };
        _temp.Db.RecycleBinPurgeIntents.Add(intent);
        await _temp.Db.SaveChangesAsync();

        intent.LeaseToken = newToken;
        intent.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        intent.AttemptCount = 2;
        intent.UpdatedAt = DateTimeOffset.UtcNow;
        await _temp.Db.SaveChangesAsync();
        _temp.Db.ChangeTracker.Clear();

        var stale = await Assert.ThrowsAsync<DomainException>(() =>
            notes.MarkCompletedAsync(intent.Id, staleToken, default));
        Assert.Equal(40901, stale.ErrorCode);
        var staleRenew = await Assert.ThrowsAsync<DomainException>(() =>
            notes.RenewIntentLeaseAsync(intent.Id, staleToken, default));
        Assert.Equal(40901, staleRenew.ErrorCode);
        await notes.ReleaseIntentAsync(intent.Id, staleToken, "stale release", default);

        var afterStale = await _temp.Db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == intent.Id);
        Assert.Equal(RecycleBinPurgePhases.Pending, afterStale.Phase);
        Assert.Equal<Guid?>(newToken, afterStale.LeaseToken);
        Assert.True(afterStale.LeaseExpiresAt > DateTimeOffset.UtcNow);
        Assert.Null(afterStale.LastError);

        await notes.RenewIntentLeaseAsync(intent.Id, newToken, default);
        await notes.MarkCompletedAsync(intent.Id, newToken, default);
        var completed = await _temp.Db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleAsync(row => row.Id == intent.Id);
        Assert.Equal(RecycleBinPurgePhases.Completed, completed.Phase);
        Assert.Null(completed.LeaseToken);
        Assert.NotNull(completed.CompletedAt);
    }

    private void SeedUser(PimDbContext db)
    {
        db.Users.Add(new UserEntity
        {
            Id = _user,
            Username = "q03-purge-recovery",
            Email = "q03-purge-recovery@example.com",
            PasswordHash = "hash",
            Role = "user"
        });
    }

    private async Task<(Guid NoteId, Guid VersionId)> SeedNoteAsync(
        NoteMaterialUploadStore materials, Guid owner, string title)
    {
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var blockId = Guid.NewGuid();
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title,
            revision = 1,
            createdAtMillis = 1,
            blocks = new[] { new { id = blockId.ToString("D"), kind = "markdown", text = "正文" } }
        }, Json);
        var inputJson =
            $"{{\"schemaVersion\":1,\"id\":\"{versionId:D}\",\"createdAtMillis\":1,\"note\":{noteJson},\"recordings\":[]}}";
        var document = Encoding.UTF8.GetBytes("正文");
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = 1,
            inputSha256 = Hash(inputJson),
            files = new object[]
            {
                new { path = "note.json", kind = "Document", sha256 = Hash(noteJson), sizeBytes = noteBytes.Length,
                    blockId = (string?)null, recordingId = (string?)null, segment = (int?)null,
                    chunkIndex = (int?)null, samples = (long?)null },
                new { path = "document.md", kind = "Markdown", sha256 = Hash(document), sizeBytes = document.Length,
                    blockId = (string?)null, recordingId = (string?)null, segment = (int?)null,
                    chunkIndex = (int?)null, samples = (long?)null }
            }
        }, Json);
        var request = new BeginNoteMaterialUploadRequest(
            versionId, noteId, null, inputJson, manifestJson, true);
        await materials.BeginAsync(owner, request);
        await materials.UploadPartAsync(owner, versionId, 0, 0, Hash(noteBytes), new MemoryStream(noteBytes));
        await materials.UploadPartAsync(owner, versionId, 1, 0, Hash(document), new MemoryStream(document));
        await materials.CompleteAsync(owner, versionId);
        return (noteId, versionId);
    }

    private Guid SeedAsrTask((Guid NoteId, Guid VersionId) note)
    {
        var taskId = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(AsrPath(taskId))!);
        File.WriteAllText(AsrPath(taskId), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            owner = _user,
            request = new
            {
                taskId,
                expectedUserId = _user,
                versionId = note.VersionId,
                consent = (object?)null,
                language = "auto"
            },
            fingerprint = "asr-fingerprint",
            noteId = note.NoteId,
            inputSha256 = "asr-input",
            manifestSha256 = "asr-manifest",
            steps = Array.Empty<object>()
        }, Json));
        return taskId;
    }

    private Guid SeedDerivedTask((Guid NoteId, Guid VersionId) note)
    {
        var taskId = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(DerivedPath(taskId))!);
        File.WriteAllText(DerivedPath(taskId), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            owner = _user,
            request = new
            {
                taskId,
                expectedUserId = _user,
                versionId = note.VersionId,
                asrTaskId = (Guid?)null,
                consent = new { }
            },
            fingerprint = "derived-fingerprint",
            noteId = note.NoteId,
            inputSha256 = "derived-input",
            manifestSha256 = "derived-manifest",
            steps = Array.Empty<object>()
        }, Json));
        return taskId;
    }

    private AiRequestLogEntity SeedAiLog(PimDbContext db, string sourceType, Guid sourceId)
    {
        var log = new AiRequestLogEntity
        {
            UserId = _user,
            Module = "notes",
            Purpose = sourceType,
            SourceObjectType = sourceType,
            SourceObjectId = sourceId.ToString("D"),
            Status = "succeeded",
            StartedAt = Now.AddMinutes(-2),
            InitiatedAt = Now.AddMinutes(-1),
            FinishedAt = Now,
            Model = "test-model",
            CorrelationId = Guid.NewGuid().ToString("N"),
            RequestMessagesJson = "[{\"role\":\"user\",\"content\":\"private prompt\"}]",
            RequestPayloadJson = "{\"messages\":[{\"role\":\"user\",\"content\":\"private prompt\"}]}",
            ResponseRawJson = "{\"choices\":[{\"message\":{\"content\":\"private reply\"}}]}",
            ResponseText = "private reply",
            ParsedOutputJson = "{\"text\":\"private reply\"}",
            PromptTokens = 17,
            CompletionTokens = 23,
            TotalTokens = 40,
            EstimatedCost = 0.0012m,
            Currency = "USD",
            InputChars = 13,
            OutputChars = 12,
            InputHash = "input-hash",
            OutputHash = "output-hash",
            ErrorMessage = "private error detail",
            MetadataJson = "{\"providerAttempted\":true,\"outcomeKnown\":true,\"requestBodyCaptured\":true,\"responseBodyComplete\":true,\"privatePrompt\":\"private prompt\"}"
        };
        db.AiRequestLogs.Add(log);
        return log;
    }

    private static void AssertPurgedLog(AiRequestLogEntity log)
    {
        Assert.Equal("succeeded", log.Status);
        Assert.Equal(17, log.PromptTokens);
        Assert.Equal(23, log.CompletionTokens);
        Assert.Equal(40, log.TotalTokens);
        Assert.Equal(0.0012m, log.EstimatedCost);
        Assert.Equal("USD", log.Currency);
        Assert.Equal("[]", log.RequestMessagesJson);
        Assert.Equal("{}", log.RequestPayloadJson);
        Assert.Equal("{}", log.ResponseRawJson);
        Assert.Null(log.ResponseText);
        Assert.Null(log.ParsedOutputJson);
        Assert.Null(log.ErrorMessage);
        Assert.Equal(0, log.InputChars);
        Assert.Equal(0, log.OutputChars);
        Assert.Equal(string.Empty, log.OutputHash);
        using var metadata = JsonDocument.Parse(log.MetadataJson);
        Assert.True(metadata.RootElement.GetProperty("contentPurged").GetBoolean());
        Assert.DoesNotContain("private prompt", log.MetadataJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private reply", log.MetadataJson, StringComparison.Ordinal);
    }

    private string AsrPath(Guid taskId) =>
        Path.Combine(_root, "asr-tasks", _user.ToString("D"), taskId.ToString("D") + ".json");

    private string DerivedPath(Guid taskId) =>
        Path.Combine(_root, "derived", _user.ToString("D"), "tasks", taskId.ToString("D") + ".json");

    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public Task InitializeAsync()
    {
        PimDbContext.RegisterModuleAssembly(typeof(NoteTaskSuggestionExtractionEntity).Assembly);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_temp is not null) await _temp.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FailOnSavePimDbContext(
        DbContextOptions<PimDbContext> options, int failOnSave) : PimDbContext(options)
    {
        private int _saveCount;

        public override async Task<int> SaveChangesAsync(
            CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _saveCount);
            if (attempt == failOnSave)
                throw new InvalidOperationException(
                    "Synthetic purge commit failure after destructive file work.");
            return await base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
