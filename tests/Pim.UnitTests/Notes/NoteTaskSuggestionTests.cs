using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Operations;
using Pim.Infrastructure.Secrets;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.NoteTaskSuggestions;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.Jobs;
using Pim.Module.NoteTaskSuggestions.Services;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteTaskSuggestionTests
{
    [SkippableFact]
    public async Task StartRejectsMissingChargeConsentBeforeReadingSource()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_consent");
        var request = harness.Request() with { AcknowledgePossibleCharge = false };

        var error = await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.StartExtractionAsync(request, default));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal(0, harness.Source.ReadCount);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
    }

    [SkippableFact]
    public async Task StartPersistsFixedSourceAndReplaysSameRequestWithoutAnotherRead()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_start");
        var request = harness.Request();

        var first = await harness.Service.StartExtractionAsync(request, default);
        var replay = await harness.Service.StartExtractionAsync(
            request with { ExpectedContentSha256 = request.ExpectedContentSha256.ToUpperInvariant() },
            default);

        Assert.Equal(first.Id, replay.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Queued, replay.Status);
        Assert.Equal(harness.Source.ContentSha256, replay.SourceContentSha256);
        Assert.Equal(harness.Source.InputSha256, replay.SourceInputSha256);
        Assert.Equal(harness.Source.ManifestSha256, replay.SourceManifestSha256);
        Assert.Equal(harness.Profile.Id, replay.ModelProfileId);
        Assert.Equal(harness.Profile.Revision, replay.ModelRevision);
        Assert.Equal(NoteTaskSuggestionPrompt.Version, replay.PromptVersion);
        Assert.Equal(1, harness.Source.ReadCount);
        Assert.Equal(1, await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().CountAsync());

        var conflict = await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.StartExtractionAsync(
                request with { ExpectedContentSha256 = NoteTaskSuggestionService.Hash("another version") },
                default));
        Assert.Equal(40901, conflict.ErrorCode);
        Assert.Equal(1, harness.Source.ReadCount);
    }

    [SkippableFact]
    public async Task StartFailsClosedWithoutCreatingAnExtractionWhenDispatcherIsUnavailable()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_no_dispatcher", dispatchAvailable: false);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.StartExtractionAsync(harness.Request(), default));

        Assert.Equal(50301, error.ErrorCode);
        Assert.Equal(0, harness.Source.ReadCount);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
    }

    [SkippableFact]
    public async Task ImportUsesFrozenStructuredRecommendationsWithoutCallingTextModelAndReplaysByRequestId()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_structured_import");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        harness.Source.Recommendations =
        [
            new NoteDerivedTaskSuggestionDraft("Task", "补全测试覆盖", "核对结果", 5, null, null, null, null,
                "明天先补测试。", "先补测试")
        ];
        var request = new ImportNoteDerivedRecommendationsRequest(
            Guid.NewGuid(), harness.Owner, harness.Source.NoteId, harness.Source.ArtifactId,
            harness.Source.ArtifactVersionId, harness.Source.ContentSha256);

        var first = await harness.Service.ImportDerivedRecommendationsAsync(request, default);
        var replay = await harness.Service.ImportDerivedRecommendationsAsync(
            request with { ExpectedContentSha256 = request.ExpectedContentSha256.ToUpperInvariant() }, default);

        Assert.Equal(first.Id, replay.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Queued, replay.Status);
        Assert.Equal(NoteTaskSuggestionSourceKindDto.DerivedRecommendations, replay.SourceKind);
        Assert.Equal("derived-recommendations-v1", replay.PromptVersion);
        Assert.Equal(first.Id, (await harness.Service.GetDerivedRecommendationImportAsync(first.Id, default)).Id);
        var hiddenFromOtherAccount = await Assert.ThrowsAsync<DomainException>(() =>
            harness.NewService(harness.Db, owner: Guid.NewGuid())
                .GetDerivedRecommendationImportAsync(first.Id, default));
        Assert.Equal(40401, hiddenFromOtherAccount.ErrorCode);
        var hiddenFromTextExtractionEndpoint = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.GetExtractionAsync(first.Id, default));
        Assert.Equal(40401, hiddenFromTextExtractionEndpoint.ErrorCode);
        Assert.Equal(1, harness.Source.ReadCount);
        Assert.Equal(0, harness.Wire.Calls);

        await harness.Job.RunAsync(harness.Owner, first.Id, default);

        var imported = Assert.Single((await harness.Service.ListAsync(
            harness.Source.NoteId, null, default)).Items);
        Assert.Equal("补全测试覆盖", imported.Title);
        Assert.Equal("核对结果", imported.Description);
        Assert.Equal("明天先补测试。", imported.SourceReference);
        Assert.Equal("先补测试", imported.ActionReference);
        Assert.Equal(0, imported.Ordinal);
        Assert.NotNull(imported.StableItemKey);
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task StructuredRecommendationWithoutSourceCanBeImportedButRequiresExplicitCreationChoice()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_structured_import_without_source");
        harness.Source.Recommendations =
        [
            new NoteDerivedTaskSuggestionDraft(
                "Task", "待人工核对的事项", null, 5, null, null, null, null, null, null)
        ];
        var request = new ImportNoteDerivedRecommendationsRequest(
            Guid.NewGuid(), harness.Owner, harness.Source.NoteId, harness.Source.ArtifactId,
            harness.Source.ArtifactVersionId, harness.Source.ContentSha256);
        var extraction = await harness.Service.ImportDerivedRecommendationsAsync(request, default);

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        var suggestion = Assert.Single((await harness.Service.ListAsync(
            harness.Source.NoteId, null, default)).Items);
        Assert.Null(suggestion.SourceReference);
        Assert.Null(suggestion.StableItemKey);
        var implicitCreate = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ConfirmAsync(
                suggestion.Id, new(Guid.NewGuid(), suggestion.Revision), default));
        Assert.Equal(40901, implicitCreate.ErrorCode);
        Assert.Empty(await harness.AdminDb.Set<TaskEntity>().ToListAsync());

        var created = await harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), suggestion.Revision, CreateSeparate: true), default);
        Assert.NotNull(created.TaskId);
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task RecommendationImportRejectsWrongOwnerAndChangedFixedVersion()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_structured_import_owner");
        harness.Source.Recommendations = [];
        var request = new ImportNoteDerivedRecommendationsRequest(
            Guid.NewGuid(), harness.Owner, harness.Source.NoteId, harness.Source.ArtifactId,
            harness.Source.ArtifactVersionId, harness.Source.ContentSha256);

        var wrongOwner = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ImportDerivedRecommendationsAsync(
                request with { ExpectedUserId = Guid.NewGuid() }, default));
        Assert.Equal(40301, wrongOwner.ErrorCode);
        Assert.Equal(0, harness.Source.ReadCount);

        var changedSource = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ImportDerivedRecommendationsAsync(request with
            {
                RequestId = Guid.NewGuid(),
                ExpectedContentSha256 = NoteTaskSuggestionService.Hash("another version")
            }, default));
        Assert.Equal(40901, changedSource.ErrorCode);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
    }

    [SkippableFact]
    public async Task ExistingExtractionCanBeReadAndReplayedWithoutDispatcher()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_readback");
        var request = harness.Request();
        var first = await harness.Service.StartExtractionAsync(request, default);
        var unavailable = harness.NewService(harness.Db, dispatchAvailable: false);

        var replay = await unavailable.StartExtractionAsync(request, default);
        var readback = await unavailable.GetExtractionAsync(first.Id, default);

        Assert.Equal(first.Id, replay.Id);
        Assert.Equal(first.Id, readback.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Queued, readback.Status);
        Assert.Equal(1, await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task StartRejectsMismatchedIdentityHashAndOversizedSource()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_source");

        var identity = await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.StartExtractionAsync(
                harness.Request() with { NoteId = Guid.NewGuid() }, default));
        Assert.Equal(40901, identity.ErrorCode);

        var hash = await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.StartExtractionAsync(
                harness.Request() with { ExpectedContentSha256 = NoteTaskSuggestionService.Hash("changed") },
                default));
        Assert.Equal(40901, hash.ErrorCode);

        harness.Source.ContentMarkdown = new string('x', NoteTaskSuggestionPrompt.MaxSourceCharacters + 1);
        var oversized = await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.StartExtractionAsync(harness.Request(), default));
        Assert.Equal(41301, oversized.ErrorCode);
        Assert.Contains("不会静默截断", oversized.Message);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
    }

    [SkippableFact]
    public async Task RecycleDuringSourceReadPreventsPersistingTheExtractionSnapshot()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_recycle_read");
        var noteId = await harness.UploadNoteAsync();
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        harness.Source.BeforeReturn = () => recycle.SoftDeleteAsync(harness.Owner, noteId);

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.StartExtractionAsync(harness.Request(), default));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Equal(1, harness.Source.ReadCount);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task PurgeDuringSourceReadCannotResurrectAnExtractionAfterTheLedgerIsRemoved()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_purge_read");
        var noteId = await harness.UploadNoteAsync();
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        harness.Source.BeforeReturn = async () =>
        {
            var deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId);
            await recycle.PurgeAsync(harness.Owner, noteId, deleted.DeletedAt);
        };

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.StartExtractionAsync(harness.Request(), default));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Equal(RecycleBinPurgePhases.Completed,
            (await harness.AdminDb.RecycleBinPurgeIntents.AsNoTracking().SingleAsync()).Phase);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task RecycleWaitsForAnUncommittedEnqueueWithoutHoldingTheMaterialLedger()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_enqueue");
        var noteId = await harness.UploadNoteAsync();
        var pause = new PauseEnqueueCommit();
        await using var writing = harness.NewContext(pause);
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var enqueue = harness.NewService(writing).StartExtractionAsync(harness.Request(), ct);
        await pause.Ready.Task.WaitAsync(ct);
        var deleting = recycle.SoftDeleteAsync(harness.Owner, noteId, ct);
        try
        {
            while (await harness.Materials.GetMcpNoteStatusAsync(harness.Owner, noteId, ct) != "Recycled")
                await Task.Delay(10, ct);
            Assert.False(deleting.IsCompleted);
        }
        finally
        {
            pause.Resume.TrySetResult();
        }

        var extraction = await enqueue;
        var deleted = await deleting;
        await recycle.RestoreAsync(harness.Owner, noteId, deleted.DeletedAt, ct);
        await harness.Job.RunQueuedAsync(ct);
        var stopped = await harness.Service.GetExtractionAsync(extraction.Id, ct);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Failed, stopped.Status);
        Assert.Equal("note_recycled", stopped.ErrorCode);
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task RecycleThenImmediateRestoreStopsQueuedAndUnsentStaleWorkUntilANewRequest()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_stop_queue");
        var noteId = await harness.UploadNoteAsync();
        var request = harness.Request();
        var queued = await harness.Service.StartExtractionAsync(request, default);
        var orphan = await harness.Service.StartExtractionAsync(harness.Request(), default);
        var stale = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .SingleAsync(x => x.Id == orphan.Id);
        stale.Status = NoteTaskSuggestionExtractionStatuses.Running;
        stale.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        await harness.AdminDb.SaveChangesAsync();

        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        var deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId);
        var stopped = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == queued.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Failed, stopped.Status);
        Assert.Equal("note_recycled", stopped.ErrorCode);
        Assert.NotNull(stopped.FinishedAt);
        Assert.NotEqual(queued.Revision, stopped.Revision);
        Assert.Equal(0, stopped.AttemptCount);
        Assert.Equal(40901, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.StartExtractionAsync(request, default))).ErrorCode);
        Assert.Equal(40901, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.StartExtractionAsync(harness.Request(), default))).ErrorCode);
        await recycle.RestoreAsync(harness.Owner, noteId, deleted.DeletedAt);

        await using var restarted = harness.NewContext();
        var job = harness.NewJob(restarted);
        await job.RunAsync(harness.Owner, queued.Id, default);
        await job.RunQueuedAsync(default);
        var replay = await harness.Service.StartExtractionAsync(request, default);
        Assert.Equal(queued.Id, replay.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Failed, replay.Status);
        var recovered = await harness.Service.GetExtractionAsync(orphan.Id, default);
        Assert.Equal("note_recycled", recovered.ErrorCode);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Failed, recovered.Status);
        Assert.Empty(await harness.AdminDb.AiRequestLogs.ToListAsync());
        Assert.Equal(0, harness.Wire.Calls);

        var manual = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await job.RunQueuedAsync(default);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Succeeded,
            (await harness.Service.GetExtractionAsync(manual.Id, default)).Status);
        Assert.Equal(1, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task RecycleAndRestoreAfterClaimBeforeProviderDispatchRejectsTheOriginalSend()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_stop_dispatch");
        var noteId = await harness.UploadNoteAsync();
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);

        await harness.RunPausedAsync(extraction.Id, async ct =>
        {
            var deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId, ct);
            await recycle.RestoreAsync(harness.Owner, noteId, deleted.DeletedAt, ct);
            Assert.Equal("Active", await harness.Materials.GetMcpNoteStatusAsync(harness.Owner, noteId, ct));
        }, beforeDispatch: true);

        await harness.Job.RunQueuedAsync(default);
        var stopped = await harness.Service.GetExtractionAsync(extraction.Id, default);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Failed, stopped.Status);
        Assert.Equal("note_recycled", stopped.ErrorCode);
        var log = await harness.AdminDb.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal(log.Id, stopped.AiCallLogId);
        Assert.Equal("cancelled", log.Status);
        using var metadata = JsonDocument.Parse(log.MetadataJson!);
        Assert.False(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task RecycleDuringExtractionKeepsTheSuccessfulLateReplyOnTheOriginalNote()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_recycle_result");
        var noteId = await harness.UploadNoteAsync();
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply =
            """{"suggestions":[{"title":"迟到的建议","description":null,"priority":5,"due":null}]}""";
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        await harness.RunPausedAsync(extraction.Id, async ct =>
        {
            var deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId, ct);
            var blocked = await Assert.ThrowsAsync<DomainException>(() =>
                recycle.PurgeAsync(harness.Owner, noteId, deleted.DeletedAt, ct));
            Assert.Equal(40901, blocked.ErrorCode);
            Assert.Contains("任务建议", blocked.Message);
            await harness.NewJob(other).RunAsync(harness.Owner, extraction.Id, ct);
            var active = await other.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(NoteTaskSuggestionExtractionStatuses.Running, active.Status);
            Assert.Equal(1, active.AttemptCount);
            // A stale dispatcher may reconcile the same receipt while the original call is still live.
            await other.Set<NoteTaskSuggestionExtractionEntity>().Where(x => x.Id == extraction.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.UpdatedAt,
                    DateTimeOffset.UtcNow.AddMinutes(-6)), ct);
            await harness.NewJob(other).RunQueuedAsync(ct);
            var reconciled = await other.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(2, reconciled.AttemptCount);
            Assert.Equal(active.Revision, reconciled.Revision);
        });

        var stored = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking().SingleAsync();
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, stored.Status);
        Assert.Null(stored.ErrorCode);
        Assert.Equal(1, stored.SuggestionCount);
        Assert.Equal((await harness.AdminDb.AiRequestLogs.SingleAsync()).Id, stored.AiCallLogId);
        var draft = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking().SingleAsync();
        Assert.Equal(extraction.Id, draft.ExtractionId);
        Assert.Equal(noteId, draft.NoteId);
        Assert.Equal("Recycled", await harness.Materials.GetMcpNoteStatusAsync(harness.Owner, noteId));
        Assert.Empty((await harness.Service.ListAsync(null, null, default)).Items);
        Assert.Empty((await harness.Service.ListAsync(noteId, null, default)).Items);
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.GetExtractionAsync(extraction.Id, default))).ErrorCode);
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.GetAsync(draft.Id, default))).ErrorCode);

        await recycle.RestoreAsync(harness.Owner, noteId);
        Assert.Equal("迟到的建议", (await harness.Service.GetAsync(draft.Id, default)).Title);
        Assert.Equal(NoteTaskSuggestionExtractionStatusDto.Succeeded,
            (await harness.Service.GetExtractionAsync(extraction.Id, default)).Status);
        Assert.Equal(draft.Id, Assert.Single((await harness.Service.ListAsync(noteId,
            NoteTaskSuggestionStatusDto.Draft, default)).Items).Id);
        await harness.Job.RunQueuedAsync(default);
        Assert.Equal(1, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task RestartReconcilesTheSuccessfulReceiptOnARecycledNoteWithoutAnotherSend()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_reconcile");
        var noteId = await harness.UploadNoteAsync();
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        using var stopWorker = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using (var worker = harness.NewContext(new CancelDraftWrite(stopWorker)))
        {
            harness.Wire.Reply = """{"suggestions":[{"title":"核对成功回执","priority":5}]}""";
            harness.Wire.BeforeReply = () => recycle.SoftDeleteAsync(harness.Owner, noteId, stopWorker.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.NewJob(worker).RunAsync(harness.Owner, extraction.Id, stopWorker.Token));
            harness.Wire.BeforeReply = null;
        }

        var log = await harness.AdminDb.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("succeeded", log.Status);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionEntity>().ToListAsync());
        var stale = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().SingleAsync();
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Running, stale.Status);
        Assert.Equal("note_recycled", stale.ErrorCode);
        stale.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        await harness.AdminDb.SaveChangesAsync();

        await using var restarted = harness.NewContext();
        await harness.NewJob(restarted).RunQueuedAsync(default);
        var recovered = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking().SingleAsync();
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, recovered.Status);
        Assert.Equal(log.Id, recovered.AiCallLogId);
        Assert.Single(await harness.AdminDb.AiRequestLogs.ToListAsync());
        Assert.Equal(1, harness.Wire.Calls);
        Assert.Empty((await harness.Service.ListAsync(null, null, default)).Items);
        await recycle.RestoreAsync(harness.Owner, noteId);
        var draft = Assert.Single((await harness.Service.ListAsync(null, null, default)).Items);
        Assert.Equal("核对成功回执", draft.Title);
        Assert.Equal(extraction.Id, draft.ExtractionId);
    }

    [SkippableFact]
    public async Task PermanentCleanupFenceRejectsBothLateDraftsAndFailureCheckpoints()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_purge_fence");
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        foreach (var reply in new[] { """{"suggestions":[{"title":"清理后的建议","priority":5}]}""", "not-json" })
        {
            var noteId = await harness.UploadNoteAsync();
            var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
            harness.Wire.Reply = reply;
            await harness.RunPausedAsync(extraction.Id, async ct =>
            {
                var deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId, ct);
                // Simulate a cleanup that already owns the ledger when a worker returns.
                await harness.Materials.MarkPurgeStartedAsync(harness.Owner, noteId, deleted.DeletedAt, ct);
                var blocked = await Assert.ThrowsAsync<DomainException>(() =>
                    recycle.PurgeAsync(harness.Owner, noteId, deleted.DeletedAt, ct));
                Assert.Equal(40901, blocked.ErrorCode);
                Assert.Contains("模型调用", blocked.Message);
            });

            var stored = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
                .SingleAsync(x => x.Id == extraction.Id);
            Assert.Equal(NoteTaskSuggestionExtractionStatuses.Running, stored.Status);
            Assert.Equal("note_recycled", stored.ErrorCode);
            Assert.Null(stored.AiCallLogId);
            Assert.Null(stored.FinishedAt);
            Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionEntity>().ToListAsync());

            await recycle.PurgeAsync(harness.Owner, noteId);
            Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().ToListAsync());
            var purgedLog = await harness.AdminDb.AiRequestLogs.AsNoTracking()
                .SingleAsync(row => row.ClientRequestId == extraction.Id);
            Assert.Equal("succeeded", purgedLog.Status);
            Assert.Equal("[]", purgedLog.RequestMessagesJson);
            Assert.Equal("{}", purgedLog.RequestPayloadJson);
            Assert.Equal("{}", purgedLog.ResponseRawJson);
            Assert.Null(purgedLog.ResponseText);
            Assert.Null(purgedLog.ParsedOutputJson);
            Assert.True(AiRequestContentPurger.IsPurged(purgedLog.MetadataJson));
        }
        Assert.Equal(2, harness.Wire.Calls);
        Assert.Equal(2, await harness.AdminDb.AiRequestLogs.CountAsync());
    }

    [SkippableFact]
    public async Task RecycleHidesSuggestionsAndBlocksEditsButAdoptedTasksAndEventsSurvivePurge()
    {
        await using var harness = await Harness.CreateAsync("test_note_suggestion_recycle_adoption");
        var unrelated = await harness.CreateSuggestionAsync("其他笔记的建议");
        var noteId = await harness.UploadNoteAsync();
        harness.Source.SourceReferenceCorpus =
            "下周完成已采用任务。12月3日举行已采用日程。补充待处理建议。";
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = """
            {"suggestions":[
              {"kind":"Task","title":"已采用任务","priority":5,
               "sourceReference":"下周完成已采用任务。","actionReference":"完成已采用任务"},
              {"kind":"Event","title":"已采用日程","priority":5,"start":"2026-12-03T09:00:00Z",
               "end":"2026-12-03T10:00:00Z","timeZoneId":"UTC",
               "sourceReference":"12月3日举行已采用日程。","actionReference":"举行已采用日程"},
              {"kind":"Task","title":"待处理建议","priority":5,
               "sourceReference":"补充待处理建议。","actionReference":"补充待处理建议"}
            ]}
            """;
        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);
        var items = (await harness.Service.ListAsync(noteId, null, default)).Items;
        Assert.Equal(3, items.Count);
        var confirm = new ConfirmNoteTaskSuggestionRequest(
            Guid.NewGuid(), items[0].Revision, CreateSeparate: true);
        var task = await harness.Service.ConfirmAsync(items[0].Id, confirm, default);
        var calendarEvent = await harness.Service.ConfirmAsync(items[1].Id,
            new(Guid.NewGuid(), items[1].Revision, CreateSeparate: true), default);
        var draft = items[2];
        await using var other = harness.NewContext();
        var recycle = harness.NewRecycleService(other);
        var deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId);

        var visible = await harness.Service.ListAsync(null, NoteTaskSuggestionStatusDto.Draft, default);
        Assert.Equal(1, visible.Total);
        Assert.Equal(unrelated.Id, Assert.Single(visible.Items).Id);
        Assert.Empty((await harness.Service.ListAsync(null, NoteTaskSuggestionStatusDto.Confirmed, default)).Items);
        Assert.Empty((await harness.Service.ListAsync(noteId, null, default)).Items);
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.GetAsync(task.Id, default))).ErrorCode);
        Assert.Equal(40901, (await Assert.ThrowsAsync<DomainException>(() => harness.Service.UpdateAsync(
            draft.Id, new(draft.Revision, "越过回收状态", null, 5, null, null, null), default))).ErrorCode);
        Assert.Equal(40901, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.DismissAsync(draft.Id, new(draft.Revision), default))).ErrorCode);
        Assert.Equal(40901, (await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            draft.Id, new(Guid.NewGuid(), draft.Revision), default))).ErrorCode);
        Assert.Equal(40901, (await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ConfirmAsync(task.Id, confirm, default))).ErrorCode);

        await recycle.RestoreAsync(harness.Owner, noteId, deleted.DeletedAt);
        Assert.Equal(draft.Revision, (await harness.Service.GetAsync(draft.Id, default)).Revision);
        Assert.Equal(task.TaskId, (await harness.Service.GetAsync(task.Id, default)).TaskId);
        Assert.Equal(calendarEvent.EventId, (await harness.Service.GetAsync(calendarEvent.Id, default)).EventId);
        deleted = await recycle.SoftDeleteAsync(harness.Owner, noteId);
        await recycle.PurgeAsync(harness.Owner, noteId, deleted.DeletedAt);

        Assert.Equal(task.TaskId, (await harness.AdminDb.Set<TaskEntity>().AsNoTracking().SingleAsync()).Id);
        Assert.Equal(calendarEvent.EventId, (await harness.AdminDb.Set<EventEntity>().AsNoTracking().SingleAsync()).Id);
        Assert.Equal(unrelated.Id, (await harness.AdminDb.Set<NoteTaskSuggestionEntity>()
            .AsNoTracking().SingleAsync()).Id);
        Assert.Equal(unrelated.ExtractionId, (await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync()).Id);
        var retainedLogs = await harness.AdminDb.AiRequestLogs.AsNoTracking().ToListAsync();
        Assert.Equal(2, retainedLogs.Count);
        var unrelatedLog = retainedLogs.Single(log => log.ClientRequestId == unrelated.ExtractionId);
        var purgedLog = retainedLogs.Single(log => log.ClientRequestId == extraction.Id);
        Assert.False(AiRequestContentPurger.IsPurged(unrelatedLog.MetadataJson));
        Assert.True(AiRequestContentPurger.IsPurged(purgedLog.MetadataJson));
        Assert.Equal("[]", purgedLog.RequestMessagesJson);
        Assert.Equal("{}", purgedLog.RequestPayloadJson);
        Assert.Equal("{}", purgedLog.ResponseRawJson);
        Assert.Null(purgedLog.ResponseText);
        Assert.Null(purgedLog.ParsedOutputJson);
    }

    [SkippableFact]
    public async Task ExtractionJobPersistsOrderedSuggestionsAndAuditsControlledWireCall()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_job");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = """
            {"suggestions":[
              {"title":"先写测试","description":"覆盖真实 PostgreSQL","priority":9,"due":"2026-11-02T09:00:00+08:00"},
              {"title":"再写实现","description":null,"priority":5,"due":null}
            ]}
            """;

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var completed = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == extraction.Id);
        var suggestions = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.ExtractionId == extraction.Id)
            .OrderBy(x => x.Ordinal)
            .ToListAsync();
        var log = await harness.AdminDb.AiRequestLogs.AsNoTracking().SingleAsync();

        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, completed.Status);
        Assert.Equal(2, completed.SuggestionCount);
        Assert.NotNull(completed.AiCallLogId);
        Assert.Null(completed.ErrorCode);
        Assert.Equal(["先写测试", "再写实现"], suggestions.Select(x => x.Title));
        Assert.Equal([9, 5], suggestions.Select(x => x.Priority));
        Assert.Equal(harness.Source.ContentSha256, suggestions[0].SourceContentSha256);
        Assert.Equal(harness.Owner, log.UserId);
        Assert.Equal("note-derived-version", log.SourceObjectType);
        Assert.Equal(harness.Source.ArtifactVersionId.ToString("D"), log.SourceObjectId);
        Assert.Equal("note.task-suggestion.extract", log.Purpose);
        Assert.Equal(harness.Profile.Revision, log.ModelRevision);
        Assert.Equal(1, harness.Wire.Calls);

        using var requestBody = JsonDocument.Parse(harness.Wire.LastRequestBody!);
        var messages = requestBody.RootElement.GetProperty("messages");
        Assert.Equal(NoteTaskSuggestionPrompt.SystemPrompt, messages[0].GetProperty("content").GetString());
        Assert.Contains(harness.Source.ContentMarkdown,
            messages[1].GetProperty("content").GetString());

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);
        Assert.Equal(1, harness.Wire.Calls);
        Assert.Equal(2, await harness.AdminDb.Set<NoteTaskSuggestionEntity>().CountAsync());
        Assert.Equal(1, await harness.AdminDb.AiRequestLogs.CountAsync());
    }

    [SkippableFact]
    public async Task ExtractionJobPersistsTaskAndEventFieldsWithoutUsingDueForEvents()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_event_job");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = """
            {"suggestions":[
              {"kind":"Task","title":"回写会议纪要","description":null,"priority":5,"due":"2026-11-20T09:00:00+08:00"},
              {"kind":"Event","title":"机器学习答疑","description":"线上答疑","priority":5,"due":null,
               "start":"2026-11-21T19:00:00+08:00","end":"2026-11-21T20:00:00+08:00",
               "timeZoneId":"Asia/Shanghai"}
            ]}
            """;

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var suggestions = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.ExtractionId == extraction.Id)
            .OrderBy(x => x.Ordinal)
            .ToListAsync();
        Assert.Equal(["Task", "Event"], suggestions.Select(x => x.Kind));
        Assert.NotNull(suggestions[0].Due);
        Assert.Null(suggestions[0].StartAt);
        Assert.Null(suggestions[0].EndAt);
        Assert.Null(suggestions[1].Due);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T11:00:00Z"), suggestions[1].StartAt);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T12:00:00Z"), suggestions[1].EndAt);
        Assert.Equal("Asia/Shanghai", suggestions[1].TimeZoneId);
    }

    [SkippableFact]
    public async Task EventExtractionDeduplicatesAcrossCustomAndImplicitEarliestCalendar()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_calendar_dedupe");
        var earliest = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "最早日程日历",
            Kind = "calendar",
            IsDefault = false,
            CreatedAt = DateTimeOffset.Parse("2026-11-01T00:00:00Z")
        };
        var later = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "较晚日程日历",
            Kind = "calendar",
            IsDefault = false,
            CreatedAt = DateTimeOffset.Parse("2026-11-02T00:00:00Z")
        };
        harness.AdminDb.AddRange(earliest, later);
        await harness.AdminDb.SaveChangesAsync();

        var start = DateTimeOffset.Parse("2026-12-03T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "12月3日举行非默认最早日历日程。";
        harness.Wire.Reply = """
            {"suggestions":[{"kind":"Event","title":"非默认最早日历日程","description":null,
             "priority":5,"due":null,"start":"2026-12-03T09:00:00Z",
             "end":"2026-12-03T10:00:00Z","timeZoneId":"UTC",
             "sourceReference":"12月3日举行非默认最早日历日程。",
             "actionReference":"举行非默认最早日历日程"}]}
            """;
        var explicitExtraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await harness.Job.RunAsync(harness.Owner, explicitExtraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var draft = await harness.Service.ListAsync(
            harness.Source.NoteId, NoteTaskSuggestionStatusDto.Draft, default);
        var explicitDraft = Assert.Single(draft.Items);
        explicitDraft = await harness.Service.UpdateAsync(
            explicitDraft.Id,
            new(explicitDraft.Revision, explicitDraft.Title, null, 5, null, null, earliest.Id,
                start, end, "UTC"),
            default);
        await harness.Service.ConfirmAsync(
            explicitDraft.Id, new(Guid.NewGuid(), explicitDraft.Revision), default);

        var implicitExtraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await harness.Job.RunAsync(harness.Owner, implicitExtraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var suggestions = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.NoteId == harness.Source.NoteId)
            .ToListAsync();
        var storedImplicitExtraction = await harness.AdminDb
            .Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == implicitExtraction.Id);
        var evt = await harness.AdminDb.Set<EventEntity>().AsNoTracking().SingleAsync();

        Assert.Single(suggestions);
        Assert.Equal(NoteTaskSuggestionStatuses.Confirmed, suggestions[0].Status);
        Assert.Equal(earliest.Id, evt.CalendarId);
        Assert.Equal(0, storedImplicitExtraction.SuggestionCount);
    }

    [SkippableFact]
    public async Task ConfirmationReplayAndQueryUseTheSameCalendarResolverAsExtraction()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_resolver_replay");
        var earliest = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "最早日程日历",
            Kind = "calendar",
            IsDefault = false,
            CreatedAt = DateTimeOffset.Parse("2026-11-01T00:00:00Z")
        };
        var later = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "较晚日程日历",
            Kind = "calendar",
            IsDefault = false,
            CreatedAt = DateTimeOffset.Parse("2026-11-02T00:00:00Z")
        };
        harness.AdminDb.AddRange(earliest, later);
        await harness.AdminDb.SaveChangesAsync();
        var start = DateTimeOffset.Parse("2026-12-04T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "12月4日举行非默认日历重放日程A。";
        var first = await harness.CreateSuggestionAsync(
            "非默认日历重放日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "12月4日举行非默认日历重放日程A。",
            actionReference: "举行非默认日历重放日程A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "12月4日举行非默认日历重放日程B。";
        var second = await harness.CreateSuggestionAsync(
            "非默认日历重放日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "12月4日举行非默认日历重放日程B。",
            actionReference: "举行非默认日历重放日程B");

        var confirm = new ConfirmNoteTaskSuggestionRequest(Guid.NewGuid(), first.Revision);
        var confirmed = await harness.Service.ConfirmAsync(first.Id, confirm, default);
        var replay = await harness.Service.ConfirmAsync(first.Id, confirm, default);
        var duplicate = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            second.Id, new(Guid.NewGuid(), second.Revision), default));

        Assert.Equal(confirmed.EventId, replay.EventId);
        Assert.Equal(earliest.Id, confirmed.CalendarId);
        Assert.Equal(40901, duplicate.ErrorCode);
        Assert.Contains(confirmed.EventId!.Value.ToString("D"), duplicate.Message);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ExtractionPersistenceWaitsForConfirmationOfTheSameNote()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_note_lock_race");
        var start = DateTimeOffset.Parse("2026-12-05T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-12-05T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "12月5日安排竞态日程。";
        var first = await harness.CreateSuggestionAsync(
            "竞态日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "12月5日安排竞态日程。",
            actionReference: "安排竞态日程");
        var confirm = new ConfirmNoteTaskSuggestionRequest(Guid.NewGuid(), first.Revision);
        harness.Wire.Delay = TimeSpan.FromSeconds(5);
        harness.Wire.Reply = """
            {"suggestions":[{"kind":"Event","title":"竞态日程","description":"覆盖真实 PostgreSQL",
             "priority":9,"due":null,"start":"2026-12-05T09:00:00Z",
             "end":"2026-12-05T10:00:00Z","timeZoneId":"UTC",
             "sourceReference":"12月5日安排竞态日程。","actionReference":"安排竞态日程"}]}
            """;
        var replay = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await using var jobDb = harness.NewContext();
        var job = harness.NewJob(jobDb);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var jobRun = job.RunAsync(harness.Owner, replay.Id, timeout.Token);
        await harness.WaitForJobClaimAsync(replay.Id, timeout.Token);
        var confirmed = await harness.Service.ConfirmAsync(first.Id, confirm, timeout.Token);
        await jobRun;

        harness.Db.ChangeTracker.Clear();
        var suggestions = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.NoteId == harness.Source.NoteId)
            .ToListAsync();
        var storedReplay = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == replay.Id);
        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, confirmed.Status);
        Assert.Single(suggestions);
        Assert.Equal(NoteTaskSuggestionStatuses.Confirmed, suggestions[0].Status);
        Assert.Equal(0, storedReplay.SuggestionCount);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ReExtractionAllowsDeletedOriginalsButSkipsAnActiveReplacement()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_deleted_reextract");
        var start = DateTimeOffset.Parse("2026-12-07T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-12-07T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "12月7日举行删除后重加日程。";
        var first = await harness.CreateSuggestionAsync(
            "删除后重加日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "12月7日举行删除后重加日程。",
            actionReference: "举行删除后重加日程");
        var firstConfirmed = await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        await harness.DeleteEventAsync(firstConfirmed.EventId!.Value);

        harness.AdvanceSourceVersion();
        var reAdd = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await harness.Job.RunAsync(harness.Owner, reAdd.Id, default);
        harness.Db.ChangeTracker.Clear();
        var replacementDraft = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.ExtractionId == reAdd.Id);
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, replacementDraft.Status);

        var replacement = await harness.Service.CreateReplacementAsync(
            replacementDraft.Id,
            new(Guid.NewGuid(), replacementDraft.Revision, firstConfirmed.EventId!.Value), default);
        Assert.NotEqual(firstConfirmed.EventId, replacement.EventId);

        var activeReplay = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await harness.Job.RunAsync(harness.Owner, activeReplay.Id, default);
        harness.Db.ChangeTracker.Clear();
        var storedActiveReplay = await harness.AdminDb
            .Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == activeReplay.Id);
        Assert.Equal(0, storedActiveReplay.SuggestionCount);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());

        await harness.DeleteEventAsync(replacement.EventId!.Value);
        harness.AdvanceSourceVersion();
        var deletedReplay = await harness.Service.StartExtractionAsync(harness.Request(), default);
        await harness.Job.RunAsync(harness.Owner, deletedReplay.Id, default);
        harness.Db.ChangeTracker.Clear();
        var againDraft = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.ExtractionId == deletedReplay.Id);
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, againDraft.Status);
        Assert.Equal(0, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task RepeatedExtractionOfSameVersionSkipsDuplicateDrafts()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_same_version_dedupe");
        var first = await harness.CreateSuggestionAsync("同一固定版本只保留一条待确认建议");
        var replay = await harness.Service.StartExtractionAsync(harness.Request(), default);

        await harness.Job.RunAsync(harness.Owner, replay.Id, default);

        harness.Db.ChangeTracker.Clear();
        var drafts = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.Status == NoteTaskSuggestionStatuses.Draft)
            .ToListAsync();
        var storedReplay = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == replay.Id);

        Assert.Single(drafts);
        Assert.Equal(first.Id, drafts[0].Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, storedReplay.Status);
        Assert.Equal(0, storedReplay.SuggestionCount);
    }

    [SkippableFact]
    public async Task RepeatedExtractionOfSameVersionSkipsAlreadyConfirmedItems()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_same_version_confirmed_dedupe");
        harness.Source.SourceReferenceCorpus = "已确认事项不再生成新草稿。";
        var first = await harness.CreateSuggestionAsync(
            "已确认事项不再生成新草稿",
            sourceReference: "已确认事项不再生成新草稿。",
            actionReference: "不再生成新草稿");
        await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        var replay = await harness.Service.StartExtractionAsync(harness.Request(), default);

        await harness.Job.RunAsync(harness.Owner, replay.Id, default);

        harness.Db.ChangeTracker.Clear();
        var storedReplay = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == replay.Id);
        var suggestions = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .Where(x => x.NoteId == harness.Source.NoteId)
            .ToListAsync();

        Assert.Single(suggestions);
        Assert.Equal(NoteTaskSuggestionStatuses.Confirmed, suggestions[0].Status);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, storedReplay.Status);
        Assert.Equal(0, storedReplay.SuggestionCount);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ExtractionJobFailsClosedOnInvalidModelOutput()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_invalid_output");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = "not-json";

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var failed = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == extraction.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Failed, failed.Status);
        Assert.Equal("model_output_invalid", failed.ErrorCode);
        Assert.Equal(0, failed.SuggestionCount);
        Assert.Empty(await harness.AdminDb.Set<NoteTaskSuggestionEntity>().ToListAsync());
        Assert.Equal(1, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task ConcurrentExtractionClaimsAllowOnlyOneProviderCall()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_job_claim");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply =
            """{"suggestions":[{"title":"只调用一次","description":null,"priority":5,"due":null}]}""";
        harness.Wire.Delay = TimeSpan.FromMilliseconds(200);

        await using var secondDb = harness.NewContext();
        await Task.WhenAll(
            harness.Job.RunAsync(harness.Owner, extraction.Id, default),
            harness.NewJob(secondDb).RunAsync(harness.Owner, extraction.Id, default));

        var stored = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == extraction.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(1, harness.Wire.Calls);
        Assert.Single(await harness.AdminDb.Set<NoteTaskSuggestionEntity>()
            .Where(x => x.ExtractionId == extraction.Id).ToListAsync());
    }

    [SkippableFact]
    public async Task ExtractionJobRecoversOnlyAStaleRunningClaim()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_job_stale");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .SingleAsync(x => x.Id == extraction.Id);
        stored.Status = NoteTaskSuggestionExtractionStatuses.Running;
        stored.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        await harness.AdminDb.SaveChangesAsync();
        harness.Wire.Reply =
            """{"suggestions":[{"title":"恢复旧租约","description":null,"priority":5,"due":null}]}""";

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var completed = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == extraction.Id);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Succeeded, completed.Status);
        Assert.Equal(1, completed.AttemptCount);
        Assert.Equal(1, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task StaleExtractionRechecksAnExistingRunningAiCallWithoutPayingAgain()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_running_receipt");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = "not-json";
        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);
        harness.Db.ChangeTracker.Clear();

        var log = await harness.AdminDb.AiRequestLogs.SingleAsync();
        var stale = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .SingleAsync(x => x.Id == extraction.Id);
        log.Status = "running";
        log.ErrorCode = null;
        log.ErrorMessage = null;
        log.FinishedAt = null;
        log.ExecutionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        stale.Status = NoteTaskSuggestionExtractionStatuses.Running;
        stale.ErrorCode = null;
        stale.ErrorMessage = null;
        stale.FinishedAt = null;
        stale.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        await harness.AdminDb.SaveChangesAsync();
        var callsBeforeRetry = harness.Wire.Calls;

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == extraction.Id);
        var storedLog = await harness.AdminDb.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal(extraction.Id, storedLog.ClientRequestId);
        Assert.Equal(log.Id, stored.AiCallLogId);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Running, stored.Status);
        Assert.Equal("running", storedLog.Status);
        Assert.Equal(2, stored.AttemptCount);
        Assert.Equal(callsBeforeRetry, harness.Wire.Calls);
        Assert.Equal(1, await harness.AdminDb.AiRequestLogs.CountAsync());
    }

    [SkippableFact]
    public async Task StaleExtractionReplaysExistingTimedOutAiCallWithoutPayingAgain()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_timeout_receipt");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = "not-json";
        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);
        harness.Db.ChangeTracker.Clear();

        var log = await harness.AdminDb.AiRequestLogs.SingleAsync();
        var stale = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .SingleAsync(x => x.Id == extraction.Id);
        log.Status = "timed_out";
        log.ErrorCode = "timed_out";
        log.ErrorMessage = "synthetic timed out receipt";
        log.FinishedAt = DateTimeOffset.UtcNow;
        stale.Status = NoteTaskSuggestionExtractionStatuses.Running;
        stale.ErrorCode = null;
        stale.ErrorMessage = null;
        stale.FinishedAt = null;
        stale.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        await harness.AdminDb.SaveChangesAsync();
        var callsBeforeRetry = harness.Wire.Calls;

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        harness.Db.ChangeTracker.Clear();
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .AsNoTracking().SingleAsync(x => x.Id == extraction.Id);
        var storedLog = await harness.AdminDb.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal(extraction.Id, storedLog.ClientRequestId);
        Assert.Equal(log.Id, stored.AiCallLogId);
        Assert.Equal(NoteTaskSuggestionExtractionStatuses.Failed, stored.Status);
        Assert.Equal("ai_timedout", stored.ErrorCode);
        Assert.Equal("timed_out", storedLog.Status);
        Assert.Equal(callsBeforeRetry, harness.Wire.Calls);
        Assert.Equal(1, await harness.AdminDb.AiRequestLogs.CountAsync());
    }

    [SkippableFact]
    public async Task EditAndDismissUseRevisionCasAndDismissNeverCreatesTask()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_lifecycle");
        var suggestion = await harness.CreateSuggestionAsync();

        var updated = await harness.Service.UpdateAsync(suggestion.Id,
            new(suggestion.Revision, "人工修订标题", "人工修订说明", 1, null, null, null), default);
        Assert.NotEqual(suggestion.Revision, updated.Revision);
        Assert.Equal("人工修订标题", updated.Title);

        var stale = await Assert.ThrowsAsync<DomainException>(() => harness.Service.UpdateAsync(suggestion.Id,
            new(suggestion.Revision, "过期修订", null, 5, null, null, null), default));
        Assert.Equal(40901, stale.ErrorCode);
        Assert.Equal("人工修订标题", (await harness.Service.GetAsync(suggestion.Id, default)).Title);

        var dismissed = await harness.Service.DismissAsync(
            suggestion.Id, new(updated.Revision), default);
        Assert.Equal(NoteTaskSuggestionStatusDto.Dismissed, dismissed.Status);
        Assert.Null(dismissed.TaskId);
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task StableSourceReferenceCarriesConfirmedObjectAndReadsItsCurrentState()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_stable_identity");
        var first = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试");
        var confirmed = await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        var taskId = confirmed.TaskId!.Value;
        var storedTask = await harness.AdminDb.Set<TaskEntity>().SingleAsync(x => x.Id == taskId);
        storedTask.Title = "人工维护后的任务标题";
        storedTask.Status = TaskStatuses.Completed;
        storedTask.CompletedAt = DateTimeOffset.Parse("2026-12-26T03:00:00Z");
        await harness.AdminDb.SaveChangesAsync();

        harness.AdvanceSourceVersion();
        var linkedVersion = await harness.ExtractSuggestionAsync(
            "措辞变化后的任务", "明天先补测试");

        var linked = (await harness.Service.ListAsync(harness.Source.NoteId, null, default))
            .Items.Single(x => x.Id == linkedVersion.Id);
        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, linked.Status);
        Assert.Equal(taskId, linked.TaskId);
        Assert.Equal("明天先补测试", linked.SourceReference);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Completed, linked.LinkedObject?.State);
        Assert.Equal("人工维护后的任务标题", linked.LinkedObject?.Title);
        Assert.Equal("Created", linked.Resolution);
        Assert.Contains(linked.LinkHistory!, x => x.IsCurrent && x.TargetId == taskId);
        Assert.Single(linked.LinkHistory!);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task StableSourceReferenceUsesSameIdentityAcrossCompleteRecordAndIndependentAnalysis()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_cross_artifact_identity");
        var original = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试");
        var stableItemKey = Assert.IsType<string>(original.StableItemKey);
        var confirmed = await harness.Service.ConfirmAsync(
            original.Id, new(Guid.NewGuid(), original.Revision), default);
        var completeRecordArtifactId = harness.Source.ArtifactId;

        harness.Source.ArtifactId = Guid.NewGuid();
        harness.Source.ArtifactVersionId = Guid.NewGuid();
        harness.Source.GenerationTaskId = Guid.NewGuid();
        var analysis = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试");

        Assert.NotEqual(completeRecordArtifactId, harness.Source.ArtifactId);
        Assert.Equal(stableItemKey, analysis.StableItemKey);
        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, analysis.Status);
        Assert.Equal(confirmed.TaskId, analysis.TaskId);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task StableEventSourceReferenceUsesSameIdentityAcrossCompleteRecordAndIndependentAnalysis()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_cross_artifact_event_identity");
        var start = DateTimeOffset.UtcNow.AddDays(2);
        var end = start.AddHours(1);
        var original = await harness.ExtractSuggestionAsync(
            "机器学习答疑",
            "明天先补测试",
            kind: NoteTaskSuggestionKindDto.Event,
            start: start,
            end: end,
            timeZoneId: "UTC");
        var stableItemKey = Assert.IsType<string>(original.StableItemKey);
        var confirmed = await harness.Service.ConfirmAsync(
            original.Id, new(Guid.NewGuid(), original.Revision), default);
        var completeRecordArtifactId = harness.Source.ArtifactId;

        harness.Source.ArtifactId = Guid.NewGuid();
        harness.Source.ArtifactVersionId = Guid.NewGuid();
        harness.Source.GenerationTaskId = Guid.NewGuid();
        var analysis = await harness.ExtractSuggestionAsync(
            "机器学习专题答疑",
            "明天先补测试",
            kind: NoteTaskSuggestionKindDto.Event,
            start: start,
            end: end,
            timeZoneId: "UTC");

        Assert.NotEqual(completeRecordArtifactId, harness.Source.ArtifactId);
        Assert.Equal(stableItemKey, analysis.StableItemKey);
        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, analysis.Status);
        Assert.Equal(confirmed.EventId, analysis.EventId);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Active, analysis.LinkedObject?.State);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [Fact]
    public void StableItemKeyIsScopedToNoteKindAndActionReference()
    {
        var noteId = Guid.NewGuid();
        const string sourceReference = "明天先补测试";
        var taskKey = NoteTaskSuggestionService.StableItemKeyFor(
            noteId, NoteTaskSuggestionKinds.Task, sourceReference, "先补测试");

        Assert.NotEqual(taskKey, NoteTaskSuggestionService.StableItemKeyFor(
            noteId, NoteTaskSuggestionKinds.Event, sourceReference, "先补测试"));
        Assert.NotEqual(taskKey, NoteTaskSuggestionService.StableItemKeyFor(
            Guid.NewGuid(), NoteTaskSuggestionKinds.Task, sourceReference, "先补测试"));
        Assert.NotEqual(taskKey, NoteTaskSuggestionService.StableItemKeyFor(
            noteId, NoteTaskSuggestionKinds.Task, sourceReference, "再通知负责人"));
    }

    [Fact]
    public void StableItemKeyPreservesTheExactValidatedSourceReference()
    {
        var noteId = Guid.NewGuid();

        Assert.NotEqual(
            NoteTaskSuggestionService.StableItemKeyFor(
                noteId, NoteTaskSuggestionKinds.Task, "先 发送", "先发送"),
            NoteTaskSuggestionService.StableItemKeyFor(
                noteId, NoteTaskSuggestionKinds.Task, "先发送", "先发送"));
    }

    [SkippableFact]
    public async Task StableItemLinkHistorySpansVersionsAndTracksTheLatestExplicitChoice()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_link_history");
        var first = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试");
        var original = await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);

        harness.AdvanceSourceVersion();
        var changedRecommendation = await harness.ExtractSuggestionAsync(
            "调整后的测试任务",
            "明天先补测试",
            DateTimeOffset.Parse("2026-11-05T01:00:00Z"));
        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, changedRecommendation.Status);
        Assert.Single(changedRecommendation.PossibleDuplicates!);

        var separate = await harness.Service.ConfirmAsync(
            changedRecommendation.Id,
            new(Guid.NewGuid(), changedRecommendation.Revision, CreateSeparate: true),
            default);

        Assert.NotEqual(original.TaskId, separate.TaskId);
        Assert.Equal(2, separate.LinkHistory!.Count);
        Assert.Contains(separate.LinkHistory, link =>
            link.TargetId == original.TaskId && !link.IsCurrent && link.ReplacedAt is not null);
        Assert.Contains(separate.LinkHistory, link =>
            link.TargetId == separate.TaskId && link.IsCurrent);
        Assert.Single(separate.LinkHistory, link => link.IsCurrent);

        var originalVersion = await harness.Service.GetAsync(first.Id, default);
        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, originalVersion.Status);
        Assert.Equal(separate.TaskId, originalVersion.TaskId);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Active, originalVersion.LinkedObject?.State);
        Assert.Contains(originalVersion.LinkHistory!, link =>
            link.TargetId == separate.TaskId && link.IsCurrent);
    }

    [SkippableFact]
    public async Task DismissalPropagatesAcrossStableIdentityAndRestoreShowsItAgain()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_restore");
        var first = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试");
        await harness.Service.DismissAsync(first.Id, new(first.Revision), default);

        harness.AdvanceSourceVersion();
        var extracted = await harness.ExtractSuggestionAsync(
            "再次识别的待办", "明天先补测试");
        var ignored = (await harness.Service.ListAsync(harness.Source.NoteId, null, default))
            .Items.Single(x => x.Id == extracted.Id);
        Assert.Equal(NoteTaskSuggestionStatusDto.Dismissed, ignored.Status);

        var restored = await harness.Service.RestoreAsync(
            ignored.Id, new(ignored.Revision), default);
        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, restored.Status);
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task LinkingExistingCreatesNoObjectAndExplicitSeparateCreateBypassesDuplicateGuard()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_link_existing");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var originalSuggestion = await harness.CreateSuggestionAsync(
            sourceReference: "明天先补测试。", actionReference: "先补测试");
        var existing = await harness.Service.ConfirmAsync(
            originalSuggestion.Id,
            new(Guid.NewGuid(), originalSuggestion.Revision), default);

        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "明天完成另一项部署任务。";
        var recommendation = await harness.CreateSuggestionAsync(
            sourceReference: "明天完成另一项部署任务。", actionReference: "完成另一项部署任务");
        var linked = await harness.Service.LinkExistingAsync(recommendation.Id,
            new(Guid.NewGuid(), recommendation.Revision, existing.TaskId!.Value), default);
        Assert.Equal(existing.TaskId, linked.TaskId);
        Assert.Equal("Linked", linked.Resolution);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Active, linked.LinkedObject?.State);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());

        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "明天提交发布检查。";
        var separate = await harness.CreateSuggestionAsync(
            sourceReference: "明天提交发布检查。", actionReference: "提交发布检查");
        var newTask = await harness.Service.ConfirmAsync(separate.Id,
            new(Guid.NewGuid(), separate.Revision, CreateSeparate: true), default);
        Assert.NotEqual(existing.TaskId, newTask.TaskId);
        Assert.Equal(2, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConcurrentConfirmOfSameStableItemCreatesOnlyOneObject()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_stable_race");
        var first = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试");
        harness.AdvanceSourceVersion();
        var second = await harness.ExtractSuggestionAsync(
            "措辞略有变化", "明天先补测试");
        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);

        async Task<Exception?> Confirm(Func<Task<NoteTaskSuggestionDto>> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        var outcomes = await Task.WhenAll(
            Confirm(() => harness.Service.ConfirmAsync(
                first.Id, new(Guid.NewGuid(), first.Revision), default)),
            Confirm(() => secondService.ConfirmAsync(
                second.Id, new(Guid.NewGuid(), second.Revision), default)));

        Assert.Single(outcomes, outcome => outcome is null);
        var duplicate = Assert.IsType<DomainException>(Assert.Single(outcomes, outcome => outcome is not null));
        Assert.Equal(40901, duplicate.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ChangedTimingShowsCurrentHistoricalObjectAndCanLinkWithoutCreatingAnother()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_possible_duplicate");
        var originalSuggestion = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试");
        var original = await harness.Service.ConfirmAsync(
            originalSuggestion.Id, new(Guid.NewGuid(), originalSuggestion.Revision), default);
        var originalTask = await harness.AdminDb.Set<TaskEntity>()
            .SingleAsync(x => x.Id == original.TaskId);
        originalTask.Title = "人工更新后的测试任务";
        originalTask.Due = DateTimeOffset.Parse("2026-11-04T08:00:00Z");
        await harness.AdminDb.SaveChangesAsync();

        harness.AdvanceSourceVersion();
        var recommendation = await harness.ExtractSuggestionAsync(
            title: "更新日期后的测试任务",
            due: DateTimeOffset.Parse("2026-11-05T08:00:00Z"),
            sourceReference: "明天先补测试");

        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, recommendation.Status);
        var candidate = Assert.Single(recommendation.PossibleDuplicates!);
        Assert.Equal(original.TaskId, candidate.TargetId);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Active, candidate.LinkedObject.State);
        Assert.Equal("人工更新后的测试任务", candidate.LinkedObject.Title);
        Assert.Equal(originalTask.Due, candidate.LinkedObject.Due);

        var implicitCreate = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ConfirmAsync(recommendation.Id,
                new(Guid.NewGuid(), recommendation.Revision), default));
        Assert.Equal(40901, implicitCreate.ErrorCode);
        Assert.Contains("明确选择另建", implicitCreate.Message);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());

        var linked = await harness.Service.LinkExistingAsync(recommendation.Id,
            new(Guid.NewGuid(), recommendation.Revision, candidate.TargetId), default);

        Assert.Equal(original.TaskId, linked.TaskId);
        Assert.Equal("Linked", linked.Resolution);
        Assert.Empty(linked.PossibleDuplicates!);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task RepeatedSourceQuoteIsDisplayedButDoesNotCreateStableIdentity()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_ambiguous_source");
        harness.Source.ContentMarkdown = "明天先补测试。\n\n明天先补测试。";
        harness.Source.ContentSha256 = NoteTaskSuggestionService.Hash(harness.Source.ContentMarkdown);
        harness.Source.SourceReferenceCorpus = harness.Source.ContentMarkdown;

        var suggestion = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试");

        Assert.Equal("明天先补测试", suggestion.SourceReference);
        Assert.Null(suggestion.StableItemKey);
    }

    [SkippableFact]
    public async Task SameSourceAndKindKeepDifferentStructuredActionsAsSeparateStableItems()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_action_identity");
        const string sourceReference = "先补单元测试，再通知值班同事。";
        harness.Source.SourceReferenceCorpus = sourceReference;
        harness.Source.Recommendations =
        [
            new NoteDerivedTaskSuggestionDraft("Task", "补充单元测试", null, 5, null, null, null, null,
                sourceReference, "补单元测试"),
            new NoteDerivedTaskSuggestionDraft("Task", "通知值班同事", null, 5, null, null, null, null,
                sourceReference, "通知值班同事")
        ];
        var request = new ImportNoteDerivedRecommendationsRequest(
            Guid.NewGuid(), harness.Owner, harness.Source.NoteId, harness.Source.ArtifactId,
            harness.Source.ArtifactVersionId, harness.Source.ContentSha256);
        var extraction = await harness.Service.ImportDerivedRecommendationsAsync(request, default);

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);

        var suggestions = (await harness.Service.ListAsync(harness.Source.NoteId, null, default)).Items
            .OrderBy(item => item.Ordinal).ToArray();
        Assert.Equal(2, suggestions.Length);
        Assert.Equal(["补充单元测试", "通知值班同事"], suggestions.Select(item => item.Title));
        Assert.NotEqual(suggestions[0].StableItemKey, suggestions[1].StableItemKey);
        Assert.Equal([0, 1], suggestions.Select(item => item.Ordinal));
        Assert.Equal(0, harness.Wire.Calls);
    }

    [SkippableFact]
    public async Task MissingSourceReferenceStillCreatesAnUnkeyedSuggestion()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_missing_source_reference");
        var suggestion = await harness.ExtractSuggestionAsync("先写测试", null);

        Assert.Null(suggestion.SourceReference);
        Assert.Null(suggestion.StableItemKey);
        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, suggestion.Status);
    }

    [SkippableFact]
    public async Task RepeatedExtractionOfTheSameFixedVersionDoesNotDuplicateAStableSuggestion()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_same_version_dedup");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var first = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试。", actionReference: "先补测试");
        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = """
            {"suggestions":[{"kind":"Task","title":"措辞变化后的测试任务","description":null,
             "priority":5,"due":"2026-11-02T01:00:00Z","sourceReference":"明天先补测试。",
             "actionReference":"先补测试"}]}
            """;

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);
        var settled = await harness.Service.GetExtractionAsync(extraction.Id, default);
        var versionItems = (await harness.Service.ListAsync(harness.Source.NoteId, null, default))
            .Items.Where(x => x.VersionId == harness.Source.ArtifactVersionId).ToArray();

        Assert.Equal(0, settled.SuggestionCount);
        Assert.Single(versionItems);
        Assert.Equal(first.Id, versionItems[0].Id);
    }

    [SkippableFact]
    public async Task RepeatedExtractionOfSameVersionKeepsDismissedUnkeyedSuggestionHidden()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_same_version_dismissed_unkeyed");
        var first = await harness.ExtractSuggestionAsync("先写测试", null);
        Assert.Null(first.StableItemKey);
        await harness.Service.DismissAsync(first.Id, new(first.Revision), default);

        var extraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = """
            {"suggestions":[{"kind":"Task","title":"先写测试","description":"覆盖真实 PostgreSQL",
             "priority":9,"due":"2026-11-02T01:00:00Z","sourceReference":null}]}
            """;

        await harness.Job.RunAsync(harness.Owner, extraction.Id, default);
        var settled = await harness.Service.GetExtractionAsync(extraction.Id, default);
        var versionItems = (await harness.Service.ListAsync(harness.Source.NoteId, null, default))
            .Items.Where(x => x.VersionId == harness.Source.ArtifactVersionId).ToArray();

        Assert.Equal(0, settled.SuggestionCount);
        Assert.Single(versionItems);
        Assert.Equal(first.Id, versionItems[0].Id);
        Assert.Equal(NoteTaskSuggestionStatusDto.Dismissed, versionItems[0].Status);
    }

    [SkippableFact]
    public async Task OverlappingSourceQuoteDoesNotCreateStableIdentity()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_overlapping_source");
        harness.Source.SourceReferenceCorpus = "aaa";

        var suggestion = await harness.ExtractSuggestionAsync("核对重叠引用", "aa");

        Assert.Equal("aa", suggestion.SourceReference);
        Assert.Null(suggestion.StableItemKey);
    }

    [SkippableFact]
    public async Task AmbiguousSourceReferenceStillExtractsAndRequiresExplicitResolution()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_ambiguous_resolution");
        harness.Source.SourceReferenceCorpus = "明天先补测试。\n\n明天先补测试。";
        var first = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试。");
        Assert.Null(first.StableItemKey);
        var implicitCreate = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ConfirmAsync(first.Id, new(Guid.NewGuid(), first.Revision), default));
        Assert.Equal(40901, implicitCreate.ErrorCode);
        Assert.Contains("明确选择另建", implicitCreate.Message);
        Assert.Empty(await harness.AdminDb.Set<TaskEntity>().ToListAsync());

        var created = await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision, CreateSeparate: true), default);
        Assert.NotNull(created.TaskId);

        harness.AdvanceSourceVersion();
        var second = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试。");
        Assert.Null(second.StableItemKey);
        var candidate = Assert.Single(second.PossibleDuplicates!);
        Assert.Equal(created.TaskId, candidate.TargetId);

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.ConfirmAsync(second.Id, new(Guid.NewGuid(), second.Revision), default));
        Assert.Equal(40901, error.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConcurrentExtractionsOfSameVersionDeduplicateStableSuggestion()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_extraction_race");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var firstExtraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        var secondExtraction = await harness.Service.StartExtractionAsync(harness.Request(), default);
        harness.Wire.Reply = """
            {"suggestions":[{"kind":"Task","title":"先写测试","description":"测试说明",
             "priority":5,"due":"2026-11-02T01:00:00Z","sourceReference":"明天先补测试。"}]}
            """;
        await using var secondDb = harness.NewContext();
        var secondJob = harness.NewJob(secondDb);

        await Task.WhenAll(
            harness.Job.RunAsync(harness.Owner, firstExtraction.Id, default),
            secondJob.RunAsync(harness.Owner, secondExtraction.Id, default));

        Assert.Equal(2, await harness.AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
            .CountAsync(x => x.ArtifactVersionId == harness.Source.ArtifactVersionId));
        Assert.Single(await harness.AdminDb.Set<NoteTaskSuggestionEntity>()
            .Where(x => x.ArtifactVersionId == harness.Source.ArtifactVersionId).ToListAsync());
    }

    [SkippableFact]
    public async Task RecreatingDeletedLinkedObjectKeepsItsHistoricalAssociation()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_recreate");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var suggestion = await harness.CreateSuggestionAsync(
            sourceReference: "明天先补测试。", actionReference: "先补测试");
        var original = await harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), suggestion.Revision), default);
        await harness.DeleteTaskAsync(original.TaskId!.Value);

        var deleted = await harness.Service.GetAsync(suggestion.Id, default);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Deleted, deleted.LinkedObject?.State);
        var replacement = await harness.Service.CreateReplacementAsync(
            suggestion.Id, new RecreateNoteTaskSuggestionRequest(
                Guid.NewGuid(), deleted.Revision, original.TaskId.Value), default);

        Assert.NotEqual(original.TaskId, replacement.TaskId);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Active, replacement.LinkedObject?.State);
        Assert.Contains(replacement.LinkHistory!, x => !x.IsCurrent && x.TargetId == original.TaskId);
        Assert.Contains(replacement.LinkHistory!, x => x.IsCurrent && x.TargetId == replacement.TaskId);
        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, replacement.Status);
        Assert.Equal(2, await harness.AdminDb.Set<TaskEntity>().IgnoreQueryFilters().CountAsync());
    }

    [SkippableFact]
    public async Task NewVersionWithChangedFieldsCanExplicitlyRecreateItsDeletedDuplicateTarget()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_recreate_deleted_cross_version");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var first = await harness.ExtractSuggestionAsync("先写测试", "明天先补测试。");
        var original = await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        await harness.DeleteTaskAsync(original.TaskId!.Value);

        harness.AdvanceSourceVersion();
        var current = await harness.ExtractSuggestionAsync(
            "重新核对测试任务", "明天先补测试。",
            DateTimeOffset.Parse("2026-11-05T01:00:00Z"));
        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, current.Status);
        var deletedCandidate = Assert.Single(current.PossibleDuplicates!);
        Assert.Equal(original.TaskId, deletedCandidate.TargetId);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Deleted, deletedCandidate.LinkedObject.State);

        var request = new RecreateNoteTaskSuggestionRequest(
            Guid.NewGuid(), current.Revision, deletedCandidate.TargetId);
        var recreated = await harness.Service.CreateReplacementAsync(current.Id, request, default);
        var replay = await harness.Service.CreateReplacementAsync(current.Id, request, default);

        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, recreated.Status);
        Assert.NotEqual(original.TaskId, recreated.TaskId);
        Assert.Equal(recreated.TaskId, replay.TaskId);
        Assert.Equal(NoteTaskSuggestionObjectStateDto.Active, recreated.LinkedObject?.State);
        Assert.Contains(recreated.LinkHistory!, link =>
            !link.IsCurrent && link.TargetId == original.TaskId);
        Assert.Contains(recreated.LinkHistory!, link =>
            link.IsCurrent && link.TargetId == recreated.TaskId);
    }

    [SkippableFact]
    public async Task DeletedLinkedTargetsAreNotInheritedAsConfirmedAcrossVersions()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_deleted_target_not_inherited");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";

        var firstTask = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试。");
        var confirmedTask = await harness.Service.ConfirmAsync(
            firstTask.Id, new(Guid.NewGuid(), firstTask.Revision), default);
        await harness.DeleteTaskAsync(confirmedTask.TaskId!.Value);

        harness.AdvanceSourceVersion();
        var taskAfterDeletion = await harness.ExtractSuggestionAsync(
            "先写测试", "明天先补测试。");
        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, taskAfterDeletion.Status);
        Assert.Contains(taskAfterDeletion.PossibleDuplicates!, duplicate =>
            duplicate.TargetId == confirmedTask.TaskId &&
            duplicate.LinkedObject.State == NoteTaskSuggestionObjectStateDto.Deleted);

        harness.Source.SourceReferenceCorpus = "周五下午召开评审会。";
        var start = DateTimeOffset.Parse("2026-11-06T07:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-06T08:00:00Z");
        var firstEvent = await harness.ExtractSuggestionAsync(
            "召开评审会", "周五下午召开评审会。", kind: NoteTaskSuggestionKindDto.Event,
            start: start, end: end, timeZoneId: "UTC");
        var confirmedEvent = await harness.Service.ConfirmAsync(
            firstEvent.Id, new(Guid.NewGuid(), firstEvent.Revision), default);
        await harness.DeleteEventAsync(confirmedEvent.EventId!.Value);

        harness.AdvanceSourceVersion();
        var eventAfterDeletion = await harness.ExtractSuggestionAsync(
            "召开评审会", "周五下午召开评审会。", kind: NoteTaskSuggestionKindDto.Event,
            start: start, end: end, timeZoneId: "UTC");
        Assert.Equal(NoteTaskSuggestionStatusDto.Draft, eventAfterDeletion.Status);
        Assert.Contains(eventAfterDeletion.PossibleDuplicates!, duplicate =>
            duplicate.TargetId == confirmedEvent.EventId &&
            duplicate.LinkedObject.State == NoteTaskSuggestionObjectStateDto.Deleted);
    }

    [SkippableFact]
    public async Task ConfirmCreatesExistingTaskAndReplaysSameRequestIdempotently()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_confirm");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var suggestion = await harness.CreateSuggestionAsync(
            sourceReference: "明天先补测试。", actionReference: "先补测试");
        var confirm = new ConfirmNoteTaskSuggestionRequest(Guid.NewGuid(), suggestion.Revision);

        var first = await harness.Service.ConfirmAsync(suggestion.Id, confirm, default);
        var replay = await harness.Service.ConfirmAsync(suggestion.Id, confirm, default);

        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, first.Status);
        Assert.Equal(first.TaskId, replay.TaskId);
        Assert.NotNull(first.TaskId);
        var task = await harness.AdminDb.Set<TaskEntity>().SingleAsync();
        Assert.Equal(first.TaskId, task.Id);
        Assert.Equal("note-task-suggestion", task.Source);
        Assert.Equal("先写测试", task.Title);
        Assert.Equal(9, task.Priority);

        var conflict = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            suggestion.Id,
            confirm with { RequestId = Guid.NewGuid(), ExpectedRevision = first.Revision },
            default));
        Assert.Equal(40901, conflict.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConfirmEventCreatesOneCalendarEventAndReplaysSameRequest()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_event_confirm");
        var start = DateTimeOffset.Parse("2026-11-21T19:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-21T20:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月21日安排机器学习答疑。";
        var suggestion = await harness.CreateSuggestionAsync(
            "机器学习答疑", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月21日安排机器学习答疑。",
            actionReference: "安排机器学习答疑");
        var confirm = new ConfirmNoteTaskSuggestionRequest(Guid.NewGuid(), suggestion.Revision);

        Assert.Equal(NoteTaskSuggestionKindDto.Event, suggestion.Kind);
        Assert.Null(suggestion.Due);
        Assert.Null(suggestion.TaskId);
        var first = await harness.Service.ConfirmAsync(suggestion.Id, confirm, default);
        var replay = await harness.Service.ConfirmAsync(suggestion.Id, confirm, default);

        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, first.Status);
        Assert.Equal(first.EventId, replay.EventId);
        Assert.NotNull(first.EventId);
        Assert.Null(first.TaskId);
        var evt = await harness.AdminDb.Set<EventEntity>().SingleAsync();
        Assert.Equal(first.EventId, evt.Id);
        Assert.Equal("note-suggestion", evt.Source);
        Assert.Equal("机器学习答疑", evt.Title);
        Assert.Equal(start.ToUniversalTime(), evt.DtStart);
        Assert.Equal(end.ToUniversalTime(), evt.DtEnd);
        Assert.Equal(evt.CalendarId, first.CalendarId);
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());

        var conflict = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            suggestion.Id,
            confirm with { RequestId = Guid.NewGuid(), ExpectedRevision = first.Revision },
            default));
        Assert.Equal(40901, conflict.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task EventDraftRequiresCompleteRangeBeforeItCanBeConfirmed()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_event_range");
        harness.Source.SourceReferenceCorpus = "11月22日安排待补时间日程。";
        var suggestion = await harness.CreateSuggestionAsync(
            "待补时间日程", NoteTaskSuggestionKindDto.Event,
            sourceReference: "11月22日安排待补时间日程。",
            actionReference: "安排待补时间日程");

        var missing = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), suggestion.Revision), default));

        Assert.Equal(40001, missing.ErrorCode);
        harness.AdminDb.ChangeTracker.Clear();
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, (await harness.AdminDb
            .Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == suggestion.Id)).Status);
        Assert.Equal(0, await harness.AdminDb.Set<EventEntity>().CountAsync());
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());

        var start = DateTimeOffset.Parse("2026-11-22T09:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-22T10:00:00+08:00");
        var updated = await harness.Service.UpdateAsync(suggestion.Id,
            new(suggestion.Revision, "待补时间日程", null, 5, null, null, null,
                start, end, "Asia/Shanghai"), default);
        var confirmed = await harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), updated.Revision), default);

        Assert.Equal(NoteTaskSuggestionStatusDto.Confirmed, confirmed.Status);
        Assert.NotNull(confirmed.EventId);
        Assert.Equal(start.ToUniversalTime(), confirmed.Start);
        Assert.Equal(end.ToUniversalTime(), confirmed.End);
        Assert.Equal("Asia/Shanghai", confirmed.TimeZoneId);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task EventUpdateRejectsInvalidTimeZoneWithoutChangingTheDraft()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_timezone_update");
        var start = DateTimeOffset.Parse("2026-11-22T09:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-22T10:00:00+08:00");
        var suggestion = await harness.CreateSuggestionAsync(
            "校验时区日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai");

        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.UpdateAsync(
            suggestion.Id,
            new(suggestion.Revision, "被拒绝的修订", null, 5, null, null, null,
                start, end, "Mars/Olympus"),
            default));

        Assert.Equal(40001, error.ErrorCode);
        var unchanged = await harness.Service.GetAsync(suggestion.Id, default);
        Assert.Equal(suggestion.Revision, unchanged.Revision);
        Assert.Equal("校验时区日程", unchanged.Title);
        Assert.Equal("Asia/Shanghai", unchanged.TimeZoneId);

        var updated = await harness.Service.UpdateAsync(
            suggestion.Id,
            new(suggestion.Revision, "有效时区日程", null, 5, null, null, null,
                start, end, "America/New_York"),
            default);
        Assert.Equal("America/New_York", updated.TimeZoneId);
        Assert.Equal(start.ToUniversalTime(), updated.Start);
        Assert.Equal(end.ToUniversalTime(), updated.End);
    }

    [SkippableFact]
    public async Task EventUpdateConvertsWallClockTimesUsingTheDeclaredIanaTimeZone()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_wall_clock_update");
        var suggestion = await harness.CreateSuggestionAsync(
            "无偏移时间日程", NoteTaskSuggestionKindDto.Event);

        var updated = await harness.Service.UpdateAsync(
            suggestion.Id,
            new(suggestion.Revision, "无偏移时间日程", null, 5, null, null, null,
                Start: null, End: null, TimeZoneId: "Asia/Shanghai")
            {
                StartRaw = "2026-11-21T19:00:00",
                EndRaw = "2026-11-21T20:00:00"
            },
            default);

        Assert.Equal(DateTimeOffset.Parse("2026-11-21T11:00:00Z"), updated.Start);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T12:00:00Z"), updated.End);
        Assert.Equal("Asia/Shanghai", updated.TimeZoneId);
    }

    [SkippableFact]
    public async Task EventUpdateFailsClosedForMissingInvalidAndAmbiguousWallClockZones()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_wall_clock_fail_closed");
        var suggestion = await harness.CreateSuggestionAsync(
            "校验无偏移日程", NoteTaskSuggestionKindDto.Event);

        async Task<DomainException> RejectAsync(
            string startRaw, string endRaw, string? timeZoneId)
        {
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                harness.Service.UpdateAsync(
                    suggestion.Id,
                    new(suggestion.Revision, "校验无偏移日程", null, 5, null, null, null,
                        Start: null, End: null, TimeZoneId: timeZoneId)
                    {
                        StartRaw = startRaw,
                        EndRaw = endRaw
                    },
                    default));
            Assert.Equal(40001, error.ErrorCode);
            return error;
        }

        var missing = await RejectAsync(
            "2026-11-21T19:00:00", "2026-11-21T20:00:00", null);
        Assert.Contains("必须提供有效 timeZoneId", missing.Message);
        var invalid = await RejectAsync(
            "2026-11-21T19:00:00", "2026-11-21T20:00:00", "Mars/Olympus");
        Assert.Contains("有效的 IANA 时区", invalid.Message);
        var gap = await RejectAsync(
            "2026-03-08T02:30:00", "2026-03-08T02:45:00", "America/New_York");
        Assert.Contains("无效的夏令时本地时间", gap.Message);
        var ambiguous = await RejectAsync(
            "2026-11-01T01:30:00", "2026-11-01T01:45:00", "America/New_York");
        Assert.Contains("重复的夏令时本地时间", ambiguous.Message);

        var unchanged = await harness.Service.GetAsync(suggestion.Id, default);
        Assert.Equal(suggestion.Revision, unchanged.Revision);
        Assert.Null(unchanged.Start);
        Assert.Null(unchanged.End);
        Assert.Null(unchanged.TimeZoneId);
    }

    [SkippableFact]
    public async Task EventUpdateAcceptsExplicitOffsetWithAnIndependentlyValidTimeZone()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_offset_timezone");
        var suggestion = await harness.CreateSuggestionAsync(
            "显式偏移日程", NoteTaskSuggestionKindDto.Event);

        var updated = await harness.Service.UpdateAsync(
            suggestion.Id,
            new(suggestion.Revision, "显式偏移日程", null, 5, null, null, null,
                Start: null, End: null, TimeZoneId: "America/New_York")
            {
                StartRaw = "2026-11-21T19:00:00+08:00",
                EndRaw = "2026-11-21T20:00:00+08:00"
            },
            default);

        Assert.Equal(DateTimeOffset.Parse("2026-11-21T11:00:00Z"), updated.Start);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T12:00:00Z"), updated.End);
        Assert.Equal("America/New_York", updated.TimeZoneId);

        var invalidZone = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.UpdateAsync(
                suggestion.Id,
                new(updated.Revision, "显式偏移日程", null, 5, null, null, null,
                    Start: null, End: null, TimeZoneId: "Mars/Olympus")
                {
                    StartRaw = "2026-11-21T19:00:00+08:00",
                    EndRaw = "2026-11-21T20:00:00+08:00"
                },
                default));
        Assert.Equal(40001, invalidZone.ErrorCode);
        Assert.Contains("有效的 IANA 时区", invalidZone.Message);
    }

    [Theory]
    [InlineData(" 2026-11-21t19:00:00z ", true)]
    [InlineData(" 2026-11-21T19:00:00+08:00 ", true)]
    [InlineData("2026-11-21t19:00:00-05:00", true)]
    [InlineData("2026-11-21 19:00:00+08:00", true)]
    [InlineData("2026-11-21T19:00:00", false)]
    [InlineData("2026-11-21", false)]
    public void ExplicitOffsetDetectionTrimsAndAcceptsLowercaseSeparators(
        string value, bool expected)
    {
        Assert.Equal(expected, NoteTaskSuggestionTimeZone.HasExplicitOffset(value));
    }

    [Fact]
    public void IanaValidationRejectsWindowsIdsAndConvertsTrimmedLowercaseOffsets()
    {
        Assert.True(NoteTaskSuggestionTimeZone.IsIana("Asia/Shanghai"));
        Assert.True(NoteTaskSuggestionTimeZone.IsIana("UTC"));
        Assert.True(NoteTaskSuggestionTimeZone.IsIana("Etc/GMT+8"));
        Assert.False(NoteTaskSuggestionTimeZone.IsIana("China Standard Time"));
        Assert.False(NoteTaskSuggestionTimeZone.IsIana("Pacific Standard Time"));

        Assert.True(NoteTaskSuggestionTimeZone.TryConvertToUtc(
            " 2026-11-21t19:00:00z ", null, out var converted, out var error));
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T19:00:00Z"), converted);
        Assert.Equal("", error);
    }

    [SkippableFact]
    public async Task EventWithExplicitOffsetCanOmitTimeZoneAndConfirm()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_offset_without_zone");
        harness.Source.SourceReferenceCorpus = "11月21日安排显式偏移无时区日程。";
        var suggestion = await harness.CreateSuggestionAsync(
            "显式偏移无时区", NoteTaskSuggestionKindDto.Event,
            sourceReference: "11月21日安排显式偏移无时区日程。",
            actionReference: "安排显式偏移无时区日程");

        var updated = await harness.Service.UpdateAsync(
            suggestion.Id,
            new(suggestion.Revision, "显式偏移无时区", null, 5, null, null, null,
                Start: null, End: null, TimeZoneId: null)
            {
                StartRaw = " 2026-11-21t19:00:00z ",
                EndRaw = " 2026-11-21t20:00:00z "
            },
            default);

        Assert.Equal(DateTimeOffset.Parse("2026-11-21T19:00:00Z"), updated.Start);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T20:00:00Z"), updated.End);
        Assert.Null(updated.TimeZoneId);

        var confirmed = await harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), updated.Revision), default);

        Assert.NotNull(confirmed.EventId);
        Assert.Null(confirmed.TimeZoneId);
        var stored = await harness.AdminDb.Set<EventEntity>().SingleAsync();
        Assert.Equal(confirmed.EventId, stored.Id);
        Assert.Null(stored.TimeZoneId);
        Assert.Equal(updated.Start, stored.DtStart);
        Assert.Equal(updated.End, stored.DtEnd);
    }

    [SkippableFact]
    public async Task EventUpdateAndConfirmationRejectTaskBookAsTheTargetCalendar()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_task_book");
        var taskBook = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "任务本不是日程日历",
            Kind = "task",
            IsDefault = false
        };
        harness.AdminDb.Add(taskBook);
        await harness.AdminDb.SaveChangesAsync();

        var start = DateTimeOffset.Parse("2026-11-24T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-24T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "11月24日提醒不能写入任务本。";
        var suggestion = await harness.CreateSuggestionAsync(
            "不能写入任务本", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月24日提醒不能写入任务本。",
            actionReference: "不能写入任务本");

        var updateError = await Assert.ThrowsAsync<DomainException>(() =>
            harness.Service.UpdateAsync(
                suggestion.Id,
                new(suggestion.Revision, suggestion.Title, null, 5, null, null, taskBook.Id,
                    start, end, "UTC"),
                default));
        Assert.Equal(40001, updateError.ErrorCode);
        Assert.Contains("不是日程日历", updateError.Message);
        Assert.Null((await harness.Service.GetAsync(suggestion.Id, default)).CalendarId);

        harness.AdminDb.ChangeTracker.Clear();
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionEntity>()
            .SingleAsync(x => x.Id == suggestion.Id);
        stored.CalendarId = taskBook.Id;
        await harness.AdminDb.SaveChangesAsync();
        await using var confirmDb = harness.NewContext();
        var confirmService = harness.NewService(confirmDb);

        var confirmError = await Assert.ThrowsAsync<DomainException>(() =>
            confirmService.ConfirmAsync(
                suggestion.Id, new(Guid.NewGuid(), suggestion.Revision), default));
        Assert.Equal(40001, confirmError.ErrorCode);
        Assert.Contains("不是日程日历", confirmError.Message);
        Assert.Equal(0, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConfirmationRejectsStoredWindowsTimeZoneOrTaskTimeZone()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_confirm_timezone");
        var start = DateTimeOffset.Parse("2026-11-24T11:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-24T12:00:00Z");
        harness.Source.SourceReferenceCorpus = "11月24日安排确认时校验时区。任务不应携带时区。";
        var eventSuggestion = await harness.CreateSuggestionAsync(
            "确认时校验时区", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月24日安排确认时校验时区。",
            actionReference: "安排确认时校验时区");
        var taskSuggestion = await harness.CreateSuggestionAsync(
            "任务不能带时区", NoteTaskSuggestionKindDto.Task,
            sourceReference: "任务不应携带时区。",
            actionReference: "不应携带时区");

        harness.AdminDb.ChangeTracker.Clear();
        var storedEvent = await harness.AdminDb.Set<NoteTaskSuggestionEntity>()
            .SingleAsync(x => x.Id == eventSuggestion.Id);
        storedEvent.TimeZoneId = "China Standard Time";
        var storedTask = await harness.AdminDb.Set<NoteTaskSuggestionEntity>()
            .SingleAsync(x => x.Id == taskSuggestion.Id);
        storedTask.TimeZoneId = "Asia/Shanghai";
        await harness.AdminDb.SaveChangesAsync();
        await using var confirmDb = harness.NewContext();
        var confirmService = harness.NewService(confirmDb);

        var eventError = await Assert.ThrowsAsync<DomainException>(() =>
            confirmService.ConfirmAsync(
                eventSuggestion.Id, new(Guid.NewGuid(), eventSuggestion.Revision), default));
        Assert.Equal(40001, eventError.ErrorCode);
        Assert.Contains("有效的 IANA 时区", eventError.Message);

        var taskError = await Assert.ThrowsAsync<DomainException>(() =>
            confirmService.ConfirmAsync(
                taskSuggestion.Id, new(Guid.NewGuid(), taskSuggestion.Revision), default));
        Assert.Equal(40001, taskError.ErrorCode);
        Assert.Contains("任务建议不能携带时区", taskError.Message);

        Assert.Equal(0, await harness.AdminDb.Set<EventEntity>().CountAsync());
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task EventConfirmationRejectsOutlookBoundCalendarWithoutCreatingAnything()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_outlook");
        var calendar = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "Outlook 日历",
            Kind = "calendar",
            IsDefault = false
        };
        var connection = new OutlookConnectionEntity { UserId = harness.Owner };
        harness.AdminDb.AddRange(calendar, connection);
        await harness.AdminDb.SaveChangesAsync();
        harness.AdminDb.Add(new OutlookCalendarBindingEntity
        {
            ConnectionId = connection.Id,
            PimCalendarId = calendar.Id,
            GraphCalendarId = "synthetic-outlook-calendar",
            Name = "Outlook 日历",
            CanEdit = true
        });
        await harness.AdminDb.SaveChangesAsync();

        var start = DateTimeOffset.Parse("2026-11-23T09:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-23T10:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月23日不直接写入Outlook日历。";
        var suggestion = await harness.CreateSuggestionAsync(
            "Outlook 禁止直写", NoteTaskSuggestionKindDto.Event, null, start, end,
            sourceReference: "11月23日不直接写入Outlook日历。",
            actionReference: "不直接写入Outlook日历");
        var updated = await harness.Service.UpdateAsync(suggestion.Id,
            new(suggestion.Revision, suggestion.Title, null, 5, null, null, calendar.Id,
                start, end, null), default);

        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), updated.Revision), default));

        Assert.Equal(02009, error.ErrorCode);
        harness.AdminDb.ChangeTracker.Clear();
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, (await harness.AdminDb
            .Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == suggestion.Id)).Status);
        Assert.Equal(0, await harness.AdminDb.Set<EventEntity>().CountAsync());
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task CrossBatchTaskWithStableFingerprintConflictsWithoutCreatingAnotherTask()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_cross_batch_task");
        var due = DateTimeOffset.Parse("2026-11-20T09:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月20日安排跨批次任务A。";
        var first = await harness.CreateSuggestionAsync(
            "跨批次任务", NoteTaskSuggestionKindDto.Task, due,
            sourceReference: "11月20日安排跨批次任务A。",
            actionReference: "安排跨批次任务A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月20日安排跨批次任务B。";
        var second = await harness.CreateSuggestionAsync(
            "跨批次任务", NoteTaskSuggestionKindDto.Task, due,
            sourceReference: "11月20日安排跨批次任务B。",
            actionReference: "安排跨批次任务B");

        await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            second.Id, new(Guid.NewGuid(), second.Revision), default));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Contains("未重复创建", error.Message);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
        harness.AdminDb.ChangeTracker.Clear();
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, (await harness.AdminDb
            .Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == second.Id)).Status);
    }

    [SkippableFact]
    public async Task ConcurrentCrossBatchSameItemCreatesOnlyOneTask()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_cross_batch_task_race");
        var due = DateTimeOffset.Parse("2026-11-20T09:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月20日安排并发跨批次任务。";
        var first = await harness.CreateSuggestionAsync(
            "并发跨批次任务", NoteTaskSuggestionKindDto.Task, due,
            sourceReference: "11月20日安排并发跨批次任务。",
            actionReference: "安排并发跨批次任务");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月20日安排并发跨批次任务。";
        var second = await harness.CreateSuggestionAsync(
            "并发跨批次任务", NoteTaskSuggestionKindDto.Task, due,
            sourceReference: "11月20日安排并发跨批次任务。",
            actionReference: "安排并发跨批次任务");
        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);

        async Task<Exception?> ConfirmAsync(Func<Task<NoteTaskSuggestionDto>> call)
        {
            try
            {
                await call();
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        var outcomes = await Task.WhenAll(
            ConfirmAsync(() => harness.Service.ConfirmAsync(
                first.Id, new(Guid.NewGuid(), first.Revision), default)),
            ConfirmAsync(() => secondService.ConfirmAsync(
                second.Id, new(Guid.NewGuid(), second.Revision), default)));

        Assert.Single(outcomes, x => x is null);
        var conflict = Assert.Single(outcomes, x => x is not null);
        Assert.IsType<DomainException>(conflict);
        Assert.Equal(40901, ((DomainException)conflict!).ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task CrossBatchEventWithStableFingerprintConflictsWithoutCreatingAnotherEvent()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_cross_batch_event");
        var start = DateTimeOffset.Parse("2026-11-20T09:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-20T10:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月20日安排跨批次日程A。";
        var first = await harness.CreateSuggestionAsync(
            "跨批次日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月20日安排跨批次日程A。",
            actionReference: "安排跨批次日程A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月20日安排跨批次日程B。";
        var second = await harness.CreateSuggestionAsync(
            "跨批次日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月20日安排跨批次日程B。",
            actionReference: "安排跨批次日程B");

        await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            second.Id, new(Guid.NewGuid(), second.Revision), default));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Contains("未重复创建", error.Message);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
        harness.AdminDb.ChangeTracker.Clear();
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, (await harness.AdminDb
            .Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == second.Id)).Status);
    }

    [SkippableFact]
    public async Task ConcurrentCrossBatchSameEventCreatesOnlyOneEvent()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_cross_batch_event_race");
        var start = DateTimeOffset.Parse("2026-11-20T11:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-20T12:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月20日安排并发跨批次日程A。";
        var first = await harness.CreateSuggestionAsync(
            "并发跨批次日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月20日安排并发跨批次日程A。",
            actionReference: "安排并发跨批次日程A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月20日安排并发跨批次日程B。";
        var second = await harness.CreateSuggestionAsync(
            "并发跨批次日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月20日安排并发跨批次日程B。",
            actionReference: "安排并发跨批次日程B");
        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);

        async Task<Exception?> ConfirmAsync(Func<Task<NoteTaskSuggestionDto>> call)
        {
            try
            {
                await call();
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        var outcomes = await Task.WhenAll(
            ConfirmAsync(() => harness.Service.ConfirmAsync(
                first.Id, new(Guid.NewGuid(), first.Revision), default)),
            ConfirmAsync(() => secondService.ConfirmAsync(
                second.Id, new(Guid.NewGuid(), second.Revision), default)));

        Assert.Single(outcomes, x => x is null);
        var conflict = Assert.Single(outcomes, x => x is not null);
        Assert.IsType<DomainException>(conflict);
        Assert.Equal(40901, ((DomainException)conflict!).ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task DefaultCalendarIsCanonicalAcrossCrossBatchEventFingerprints()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_default_calendar_fingerprint");
        var defaultCalendar = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "默认日历",
            Kind = "calendar",
            IsDefault = true
        };
        harness.AdminDb.Add(defaultCalendar);
        await harness.AdminDb.SaveChangesAsync();

        var start = DateTimeOffset.Parse("2026-11-25T09:00:00+08:00");
        var end = DateTimeOffset.Parse("2026-11-25T10:00:00+08:00");
        harness.Source.SourceReferenceCorpus = "11月25日安排默认日历日程A。";
        var first = await harness.CreateSuggestionAsync(
            "默认日历日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月25日安排默认日历日程A。",
            actionReference: "安排默认日历日程A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月25日安排默认日历日程B。";
        var second = await harness.CreateSuggestionAsync(
            "默认日历日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月25日安排默认日历日程B。",
            actionReference: "安排默认日历日程B");
        second = await harness.Service.UpdateAsync(
            second.Id,
            new(second.Revision, second.Title, second.Description, second.Priority,
                null, null, defaultCalendar.Id, start, end, "Asia/Shanghai"),
            default);

        var confirmed = await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            second.Id, new(Guid.NewGuid(), second.Revision), default));

        Assert.Equal(defaultCalendar.Id, confirmed.CalendarId);
        Assert.Equal(40901, error.ErrorCode);
        Assert.Contains("未重复创建", error.Message);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task EventIdentityIgnoresDescriptionPriorityAndTimeZoneLabel()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_core_identity");
        var start = DateTimeOffset.Parse("2026-11-26T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-26T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "11月26日安排核心身份日程A。";
        var first = await harness.CreateSuggestionAsync(
            "核心身份日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月26日安排核心身份日程A。",
            actionReference: "安排核心身份日程A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月26日安排核心身份日程B。";
        var second = await harness.CreateSuggestionAsync(
            "核心身份日程", NoteTaskSuggestionKindDto.Event, null, start, end, "Asia/Shanghai",
            sourceReference: "11月26日安排核心身份日程B。",
            actionReference: "安排核心身份日程B");
        second = await harness.Service.UpdateAsync(
            second.Id,
            new(second.Revision, second.Title, "不同说明不应绕过幂等", 1, null, null, null,
                start, end, "Asia/Shanghai"),
            default);

        await harness.Service.ConfirmAsync(
            first.Id, new(Guid.NewGuid(), first.Revision), default);
        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            second.Id, new(Guid.NewGuid(), second.Revision), default));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task SameEventTimesInDifferentCalendarsRemainDistinct()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_event_calendar_identity");
        var defaultCalendar = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "默认日历",
            Kind = "calendar",
            IsDefault = true
        };
        var calendar = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "工作日历",
            Kind = "calendar",
            IsDefault = false
        };
        harness.AdminDb.AddRange(defaultCalendar, calendar);
        await harness.AdminDb.SaveChangesAsync();

        var start = DateTimeOffset.Parse("2026-11-27T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-27T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "11月27日安排不同日历日程A。";
        var defaultEvent = await harness.CreateSuggestionAsync(
            "不同日历日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月27日安排不同日历日程A。",
            actionReference: "安排不同日历日程A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月27日安排不同日历日程B。";
        var explicitEvent = await harness.CreateSuggestionAsync(
            "不同日历日程", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月27日安排不同日历日程B。",
            actionReference: "安排不同日历日程B");
        explicitEvent = await harness.Service.UpdateAsync(
            explicitEvent.Id,
            new(explicitEvent.Revision, explicitEvent.Title, null, 5, null, null, calendar.Id,
                start, end, "UTC"),
            default);

        await harness.Service.ConfirmAsync(
            defaultEvent.Id, new(Guid.NewGuid(), defaultEvent.Revision), default);
        var confirmed = await harness.Service.ConfirmAsync(
            explicitEvent.Id,
            new(Guid.NewGuid(), explicitEvent.Revision, CreateSeparate: true), default);

        Assert.Equal(calendar.Id, confirmed.CalendarId);
        Assert.Equal(2, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConcurrentDefaultAndExplicitDefaultCalendarStillCreateOneEvent()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_explicit_default_event_race");
        var defaultCalendar = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "默认日历",
            Kind = "calendar",
            IsDefault = true
        };
        harness.AdminDb.Add(defaultCalendar);
        await harness.AdminDb.SaveChangesAsync();

        var start = DateTimeOffset.Parse("2026-11-28T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-28T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "11月28日安排显式默认并发生成A。";
        var implicitDefault = await harness.CreateSuggestionAsync(
            "显式默认并发生成", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月28日安排显式默认并发生成A。",
            actionReference: "安排显式默认并发生成A");
        harness.AdvanceSourceVersion();
        harness.Source.SourceReferenceCorpus = "11月28日安排显式默认并发生成B。";
        var explicitDefault = await harness.CreateSuggestionAsync(
            "显式默认并发生成", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月28日安排显式默认并发生成B。",
            actionReference: "安排显式默认并发生成B");
        explicitDefault = await harness.Service.UpdateAsync(
            explicitDefault.Id,
            new(explicitDefault.Revision, explicitDefault.Title, null, 5, null, null,
                defaultCalendar.Id, start, end, "UTC"),
            default);
        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);

        async Task<Exception?> ConfirmAsync(Func<Task<NoteTaskSuggestionDto>> call)
        {
            try
            {
                await call();
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        var outcomes = await Task.WhenAll(
            ConfirmAsync(() => harness.Service.ConfirmAsync(
                implicitDefault.Id, new(Guid.NewGuid(), implicitDefault.Revision), default)),
            ConfirmAsync(() => secondService.ConfirmAsync(
                explicitDefault.Id, new(Guid.NewGuid(), explicitDefault.Revision), default)));

        Assert.Single(outcomes, x => x is null);
        var conflict = Assert.Single(outcomes, x => x is not null);
        Assert.IsType<DomainException>(conflict);
        Assert.Equal(40901, ((DomainException)conflict!).ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConcurrentEventConfirmationsForDifferentNotesCreateOneDefaultCalendar()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_default_calendar_race");
        var start = DateTimeOffset.Parse("2026-11-30T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "11月30日安排第一篇笔记的默认日程。";
        var first = await harness.CreateSuggestionAsync(
            "默认日历并发生成 A", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "11月30日安排第一篇笔记的默认日程。",
            actionReference: "安排第一篇笔记的默认日程");

        harness.Source.NoteId = Guid.NewGuid();
        harness.Source.SourceReferenceCorpus = "11月30日安排第二篇笔记的默认日程。";
        var second = await harness.CreateSuggestionAsync(
            "默认日历并发生成 B", NoteTaskSuggestionKindDto.Event, null,
            start.AddHours(1), end.AddHours(1), "UTC",
            sourceReference: "11月30日安排第二篇笔记的默认日程。",
            actionReference: "安排第二篇笔记的默认日程");
        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var confirmed = await Task.WhenAll(
                harness.Service.ConfirmAsync(
                    first.Id, new(Guid.NewGuid(), first.Revision), timeout.Token),
                secondService.ConfirmAsync(
                    second.Id, new(Guid.NewGuid(), second.Revision), timeout.Token))
            .WaitAsync(TimeSpan.FromSeconds(35));

        Assert.Equal(2, confirmed.Length);
        Assert.Equal(confirmed[0].CalendarId, confirmed[1].CalendarId);
        Assert.NotNull(confirmed[0].CalendarId);
        var calendars = await harness.AdminDb.Set<CalendarEntity>().AsNoTracking()
            .Where(x => x.UserId == harness.Owner && x.Kind == "calendar")
            .ToListAsync();
        var calendar = Assert.Single(calendars);
        Assert.True(calendar.IsDefault);
        Assert.Equal(2, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConcurrentDefaultCalendarCreationIsIsolatedPerUser()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_default_calendar_users");
        var secondUser = Guid.NewGuid();
        harness.AdminDb.Users.Add(new UserEntity
        {
            Id = secondUser,
            Username = $"task-suggestion-{secondUser:N}",
            Email = $"{secondUser:N}@synthetic.invalid",
            PasswordHash = "synthetic",
            IsActive = true
        });
        await harness.AdminDb.SaveChangesAsync();

        await using var ownerDb = harness.NewContext();
        await using var secondDb = harness.NewContextFor(secondUser);
        var ownerCalendar = harness.NewCalendarService(ownerDb, harness.Owner);
        var secondCalendar = harness.NewCalendarService(secondDb, secondUser);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var ids = await Task.WhenAll(
                ownerCalendar.GetOrCreateDefaultEventCalendarIdAsync(timeout.Token),
                secondCalendar.GetOrCreateDefaultEventCalendarIdAsync(timeout.Token))
            .WaitAsync(TimeSpan.FromSeconds(35));

        Assert.NotEqual(ids[0], ids[1]);
        var calendars = await harness.AdminDb.Set<CalendarEntity>().AsNoTracking()
            .Where(x => x.Kind == "calendar" && (x.UserId == harness.Owner || x.UserId == secondUser))
            .ToListAsync();
        Assert.Equal(2, calendars.Count);
        Assert.Single(calendars, x => x.UserId == harness.Owner && x.IsDefault);
        Assert.Single(calendars, x => x.UserId == secondUser && x.IsDefault);
    }

    [SkippableFact]
    public async Task SameTitleIsStillDistinctAcrossKindsAndEventTimes()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_distinct_items");
        var firstStart = DateTimeOffset.Parse("2026-11-24T09:00:00+08:00");
        var firstEnd = DateTimeOffset.Parse("2026-11-24T10:00:00+08:00");
        var secondStart = DateTimeOffset.Parse("2026-11-24T11:00:00+08:00");
        var secondEnd = DateTimeOffset.Parse("2026-11-24T12:00:00+08:00");
        var due = DateTimeOffset.Parse("2026-11-24T09:00:00+08:00");
        harness.Source.SourceReferenceCorpus =
            "先写同名任务。上午举行第一场同名日程。中午举行第二场同名日程。上午补开重叠时段同名日程。";
        var task = await harness.CreateSuggestionAsync(
            "同名事项", NoteTaskSuggestionKindDto.Task, due,
            sourceReference: "先写同名任务。", actionReference: "写同名任务");
        var firstEvent = await harness.CreateSuggestionAsync(
            "同名事项", NoteTaskSuggestionKindDto.Event, null, firstStart, firstEnd,
            sourceReference: "上午举行第一场同名日程。",
            actionReference: "举行第一场同名日程");
        var secondEvent = await harness.CreateSuggestionAsync(
            "同名事项", NoteTaskSuggestionKindDto.Event, null, secondStart, secondEnd,
            sourceReference: "中午举行第二场同名日程。",
            actionReference: "举行第二场同名日程");
        var overlappingEvent = await harness.CreateSuggestionAsync(
            "同名事项", NoteTaskSuggestionKindDto.Event, null,
            firstStart.AddMinutes(30), firstEnd.AddMinutes(30),
            sourceReference: "上午补开重叠时段同名日程。",
            actionReference: "补开重叠时段同名日程");

        await harness.Service.ConfirmAsync(task.Id, new(Guid.NewGuid(), task.Revision), default);
        await harness.Service.ConfirmAsync(
            firstEvent.Id, new(Guid.NewGuid(), firstEvent.Revision), default);
        await harness.Service.ConfirmAsync(
            secondEvent.Id, new(Guid.NewGuid(), secondEvent.Revision), default);
        var duplicate = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            overlappingEvent.Id, new(Guid.NewGuid(), overlappingEvent.Revision), default));

        Assert.Equal(40901, duplicate.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
        Assert.Equal(2, await harness.AdminDb.Set<EventEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConcurrentSameConfirmCreatesOneTask()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_confirm_race");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var suggestion = await harness.CreateSuggestionAsync(
            sourceReference: "明天先补测试。", actionReference: "先补测试");
        var request = new ConfirmNoteTaskSuggestionRequest(Guid.NewGuid(), suggestion.Revision);

        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);
        var results = await Task.WhenAll(
            harness.Service.ConfirmAsync(suggestion.Id, request, default),
            secondService.ConfirmAsync(suggestion.Id, request, default));

        Assert.Equal(results[0].TaskId, results[1].TaskId);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == suggestion.Id);
        Assert.Equal(NoteTaskSuggestionStatuses.Confirmed, stored.Status);
        Assert.Equal(results[0].TaskId, stored.TaskId);
    }

    [SkippableFact]
    public async Task SameConfirmRequestCannotLinkTwoSuggestions()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_confirm_link");
        harness.Source.SourceReferenceCorpus = "先完成第一条。再完成第二条。";
        var first = await harness.CreateSuggestionAsync(
            "第一条", sourceReference: "先完成第一条。", actionReference: "完成第一条");
        var second = await harness.CreateSuggestionAsync(
            "第二条", sourceReference: "再完成第二条。", actionReference: "完成第二条");
        var requestId = Guid.NewGuid();

        await harness.Service.ConfirmAsync(first.Id,
            new(requestId, first.Revision), default);
        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            second.Id, new(requestId, second.Revision), default));

        Assert.Equal(40901, error.ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
        harness.AdminDb.ChangeTracker.Clear();
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, (await harness.AdminDb
            .Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == second.Id)).Status);
    }

    [SkippableFact]
    public async Task ConcurrentSameConfirmRequestAcrossSuggestionsCreatesOneTask()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_confirm_link_race");
        harness.Source.SourceReferenceCorpus = "先并发创建第一条。再并发创建第二条。";
        var first = await harness.CreateSuggestionAsync(
            "并发第一条", sourceReference: "先并发创建第一条。",
            actionReference: "并发创建第一条");
        var second = await harness.CreateSuggestionAsync(
            "并发第二条", sourceReference: "再并发创建第二条。",
            actionReference: "并发创建第二条");
        var requestId = Guid.NewGuid();
        await using var secondDb = harness.NewContext();
        var secondService = harness.NewService(secondDb);

        async Task<Exception?> ConfirmAsync(Func<Task<NoteTaskSuggestionDto>> call)
        {
            try
            {
                await call();
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        var outcomes = await Task.WhenAll(
            ConfirmAsync(() => harness.Service.ConfirmAsync(
                first.Id, new(requestId, first.Revision), default)),
            ConfirmAsync(() => secondService.ConfirmAsync(
                second.Id, new(requestId, second.Revision), default)));

        Assert.Single(outcomes, x => x is null);
        var conflict = Assert.Single(outcomes, x => x is not null);
        Assert.IsType<DomainException>(conflict);
        Assert.Equal(40901, ((DomainException)conflict!).ErrorCode);
        Assert.Equal(1, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConfirmFailureRollsBackTaskAndSuggestionState()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_confirm_rollback");
        harness.Source.SourceReferenceCorpus = "明天先补测试。";
        var suggestion = await harness.CreateSuggestionAsync(
            sourceReference: "明天先补测试。", actionReference: "先补测试");
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().SingleAsync(x => x.Id == suggestion.Id);
        stored.TaskBookId = Guid.NewGuid();
        await harness.AdminDb.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainException>(() => harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), suggestion.Revision), default));

        Assert.Equal(02003, error.ErrorCode);
        harness.AdminDb.ChangeTracker.Clear();
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, (await harness.AdminDb
            .Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == suggestion.Id)).Status);
        Assert.Equal(0, await harness.AdminDb.Set<TaskEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task ConfirmationFailureAfterEventInsertRollsBackTheInsertedObject()
    {
        await using var harness = await Harness.CreateAsync(
            "test_note_task_suggestion_confirm_event_rollback");
        var calendar = new CalendarEntity
        {
            UserId = harness.Owner,
            Name = "回滚日程日历",
            Kind = "calendar",
            IsDefault = false
        };
        harness.AdminDb.Add(calendar);
        await harness.AdminDb.SaveChangesAsync();
        var start = DateTimeOffset.Parse("2026-12-06T09:00:00Z");
        var end = DateTimeOffset.Parse("2026-12-06T10:00:00Z");
        harness.Source.SourceReferenceCorpus = "12月6日安排入库后失败回滚日程。";
        var suggestion = await harness.CreateSuggestionAsync(
            "入库后失败回滚", NoteTaskSuggestionKindDto.Event, null, start, end, "UTC",
            sourceReference: "12月6日安排入库后失败回滚日程。",
            actionReference: "安排入库后失败回滚日程");
        suggestion = await harness.Service.UpdateAsync(
            suggestion.Id,
            new(suggestion.Revision, suggestion.Title, null, 5, null, null, calendar.Id,
                start, end, "UTC"),
            default);
        await harness.AdminDb.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_note_suggestion_confirmation() RETURNS trigger AS $$
            BEGIN
              IF NEW.status = 'Confirmed' AND OLD.status = 'Draft' THEN
                RAISE EXCEPTION 'synthetic confirmation failure after object insert';
              END IF;
              RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            """);
        await harness.AdminDb.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_note_suggestion_confirmation
            BEFORE UPDATE ON note_task_suggestions
            FOR EACH ROW EXECUTE FUNCTION reject_note_suggestion_confirmation();
            """);

        await Assert.ThrowsAsync<DbUpdateException>(() => harness.Service.ConfirmAsync(
            suggestion.Id, new(Guid.NewGuid(), suggestion.Revision), default));

        harness.AdminDb.ChangeTracker.Clear();
        var stored = await harness.AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
            .SingleAsync(x => x.Id == suggestion.Id);
        Assert.Equal(NoteTaskSuggestionStatuses.Draft, stored.Status);
        Assert.Null(stored.ConfirmRequestId);
        Assert.Null(stored.EventId);
        Assert.Equal(0, await harness.AdminDb.Set<EventEntity>().CountAsync());
        Assert.Equal(1, await harness.AdminDb.Set<CalendarEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task OtherOwnerCannotReadOrMutatePersistedSuggestion()
    {
        await using var harness = await Harness.CreateAsync("test_note_task_suggestion_owner");
        var otherOwner = Guid.NewGuid();
        var extraction = new NoteTaskSuggestionExtractionEntity
        {
            UserId = otherOwner,
            RequestId = Guid.NewGuid(),
            RequestFingerprint = NoteTaskSuggestionService.Hash("other-owner"),
            NoteId = Guid.NewGuid(),
            ArtifactId = Guid.NewGuid(),
            ArtifactVersionId = Guid.NewGuid(),
            SourceContentSha256 = NoteTaskSuggestionService.Hash("content"),
            SourceInputSha256 = NoteTaskSuggestionService.Hash("input"),
            SourceManifestSha256 = NoteTaskSuggestionService.Hash("manifest"),
            SourceContentMarkdown = "other owner",
            ModelProfileId = harness.Profile.Id,
            ModelRevision = harness.Profile.Revision,
            ModelEndpoint = harness.Profile.BaseUrl,
            PromptVersion = NoteTaskSuggestionPrompt.Version
        };
        var suggestion = new NoteTaskSuggestionEntity
        {
            UserId = otherOwner,
            ExtractionId = extraction.Id,
            Ordinal = 0,
            NoteId = extraction.NoteId,
            ArtifactId = extraction.ArtifactId,
            ArtifactVersionId = extraction.ArtifactVersionId,
            SourceContentSha256 = extraction.SourceContentSha256,
            SourceInputSha256 = extraction.SourceInputSha256,
            SourceManifestSha256 = extraction.SourceManifestSha256,
            Title = "不可见建议",
            Priority = 5
        };
        harness.AdminDb.AddRange(extraction, suggestion);
        await harness.AdminDb.SaveChangesAsync();

        Assert.Empty((await harness.Service.ListAsync(null, null, default)).Items);
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.GetExtractionAsync(extraction.Id, default))).ErrorCode);
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.GetAsync(suggestion.Id, default))).ErrorCode);
        Assert.Equal(40401, (await Assert.ThrowsAsync<DomainException>(
            () => harness.Service.UpdateAsync(suggestion.Id,
                new(suggestion.Revision, "越权修改", null, 5, null, null, null), default))).ErrorCode);
    }

    [Theory]
    [InlineData("""{"suggestions":[]}""", 0)]
    [InlineData("""```json\n{"suggestions":[{"title":"A","description":null,"priority":5,"due":null}]}\n```""", 1)]
    public void PromptParserAcceptsOnlyTheDeclaredShape(string json, int count)
    {
        Assert.Equal(count, NoteTaskSuggestionPrompt.Parse(json.Replace("\\n", "\n")).Count);
    }

    [Theory]
    [InlineData("""{"suggestions":[{"title":"A","priority":2}]}""")]
    [InlineData("""{"suggestions":[{"description":"missing title","priority":5}]}""")]
    [InlineData("""{"suggestions":[{"title":"A","priority":5,"due":"not-a-date"}]}""")]
    [InlineData("""{"items":[]}""")]
    public void PromptParserRejectsInvalidModelOutput(string json)
    {
        Assert.Throws<InvalidDataException>(() => NoteTaskSuggestionPrompt.Parse(json));
    }

    [Fact]
    public void PromptParserKeepsSourceReferenceForServerSideExactMatching()
    {
        var draft = Assert.Single(NoteTaskSuggestionPrompt.Parse("""
            {"suggestions":[{"title":"写测试","description":null,"priority":5,
             "due":null,"sourceReference":"  原文中的行动短句。  "}]}
            """));

        Assert.Equal("原文中的行动短句。", draft.SourceReference);
        Assert.Contains("<untrusted-note-source>",
            NoteTaskSuggestionPrompt.BuildUserPrompt("总结正文"));
    }

    [Fact]
    public void PromptParserKeepsTaskAndEventKindsSeparate()
    {
        var drafts = NoteTaskSuggestionPrompt.Parse("""
            {"suggestions":[
            {"kind":"Task","title":"写测试","description":null,"priority":9,"due":"2026-11-20T09:00:00+08:00"},
              {"kind":"Event","title":"答疑","description":null,"priority":5,"due":null,
               "start":"2026-11-21T19:00:00+08:00","end":"2026-11-21T20:00:00+08:00",
               "timeZoneId":"Asia/Shanghai"}
            ]}
            """);

        Assert.Equal(NoteTaskSuggestionKindDto.Task, drafts[0].Kind);
        Assert.NotNull(drafts[0].Due);
        Assert.Null(drafts[0].Start);
        Assert.Null(drafts[0].End);
        Assert.Equal(NoteTaskSuggestionKindDto.Event, drafts[1].Kind);
        Assert.Null(drafts[1].Due);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T11:00:00Z"), drafts[1].Start);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T12:00:00Z"), drafts[1].End);
        Assert.Equal("Asia/Shanghai", drafts[1].TimeZoneId);
    }

    [Fact]
    public void PromptParserConvertsWallClockEventTimesUsingTheDeclaredTimeZone()
    {
        var draft = Assert.Single(NoteTaskSuggestionPrompt.Parse("""
            {"suggestions":[{"kind":"Event","title":"无偏移时间","description":null,"priority":5,
             "due":null,"start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00",
             "timeZoneId":"Asia/Shanghai"}]}
            """));

        Assert.Equal(DateTimeOffset.Parse("2026-11-21T11:00:00Z"), draft.Start);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T12:00:00Z"), draft.End);
    }

    [Fact]
    public void PromptParserTreatsLegacyTaskOutputWithoutKindAsTask()
    {
        var draft = Assert.Single(NoteTaskSuggestionPrompt.Parse("""
            {"suggestions":[{"title":"旧格式","description":null,"priority":5,"due":null}]}
            """));

        Assert.Equal(NoteTaskSuggestionKindDto.Task, draft.Kind);
        Assert.Null(draft.Start);
        Assert.Null(draft.End);
    }

    [Theory]
    [InlineData("""
        {"suggestions":[{"kind":"Event","title":"倒序","priority":5,"due":null,
         "start":"2026-11-21T20:00:00+08:00","end":"2026-11-21T19:00:00+08:00"}]}
        """)]
    [InlineData("""
        {"suggestions":[{"kind":"Event","title":"只写截止","priority":5,
         "due":"2026-11-21T19:00:00+08:00","start":null,"end":null}]}
        """)]
    [InlineData("""
        {"suggestions":[{"kind":"Event","title":"半段时间","priority":5,"due":null,
         "start":"2026-11-21T19:00:00+08:00","end":null}]}
        """)]
    public void PromptParserRejectsInvalidEventTiming(string json)
    {
        Assert.Throws<InvalidDataException>(() => NoteTaskSuggestionPrompt.Parse(json));
    }

    [Theory]
    [InlineData("""
        {"suggestions":[{"kind":"Event","title":"缺少时区","priority":5,
         "start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00"}]}
        """)]
    [InlineData("""
        {"suggestions":[{"kind":"Event","title":"错误时区","priority":5,
         "start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00",
         "timeZoneId":"Mars/Olympus"}]}
        """)]
    [InlineData("""
        {"suggestions":[{"kind":"Event","title":"Windows 时区","priority":5,
         "start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00",
         "timeZoneId":"China Standard Time"}]}
        """)]
    public void PromptParserRejectsWallClockTimesWithoutAValidTimeZone(string json)
    {
        Assert.Throws<InvalidDataException>(() => NoteTaskSuggestionPrompt.Parse(json));
    }

    [Fact]
    public void PromptParserAcceptsExplicitOffsetEventWithoutTimeZone()
    {
        var draft = Assert.Single(NoteTaskSuggestionPrompt.Parse("""
            {"suggestions":[{"kind":"Event","title":"显式偏移无时区","priority":5,
             "start":"2026-11-21T19:00:00+08:00","end":"2026-11-21T20:00:00+08:00",
             "timeZoneId":null}]}
            """));

        Assert.Null(draft.TimeZoneId);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T11:00:00Z"), draft.Start);
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T12:00:00Z"), draft.End);
    }

    [Fact]
    public void PromptParserRejectsTimeZoneOnTask()
    {
        Assert.Throws<InvalidDataException>(() => NoteTaskSuggestionPrompt.Parse("""
            {"suggestions":[{"kind":"Task","title":"任务不应带时区","priority":5,
             "due":"2026-11-21T19:00:00+08:00","timeZoneId":"Asia/Shanghai"}]}
            """));
    }

    [Theory]
    [InlineData("2026-03-08T02:30:00", "America/New_York")]
    [InlineData("2026-11-01T01:30:00", "America/New_York")]
    public void PromptParserFailsClosedOnDstGapsAndAmbiguousWallClockTimes(
        string localStart, string timeZoneId)
    {
        var json = $$"""
            {"suggestions":[{"kind":"Event","title":"夏令时边界","priority":5,
             "start":"{{localStart}}","end":"{{localStart.Replace(":30:00", ":45:00")}}",
             "timeZoneId":"{{timeZoneId}}"}]}
            """;

        Assert.Throws<InvalidDataException>(() => NoteTaskSuggestionPrompt.Parse(json));
    }

    [Theory]
    [InlineData("""{"expectedRevision":"11111111-1111-4111-8111-111111111111","title":"无偏移","priority":5,"start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00","timeZoneId":"Asia/Shanghai"}""", "2026-11-21T19:00:00", "2026-11-21T20:00:00", null)]
    [InlineData("""{"expectedRevision":"11111111-1111-4111-8111-111111111111","title":"显式偏移","priority":5,"start":"2026-11-21T19:00:00+08:00","end":"2026-11-21T20:00:00+08:00","timeZoneId":"America/New_York"}""", "2026-11-21T19:00:00+08:00", "2026-11-21T20:00:00+08:00", "2026-11-21T11:00:00Z")]
    public void UpdateRequestJsonPreservesWallClockAndExplicitOffsetSemantics(
        string json, string expectedStartRaw, string expectedEndRaw, string? expectedStart)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = JsonSerializer.Deserialize<UpdateNoteTaskSuggestionRequest>(json, options)!;

        Assert.Equal(expectedStartRaw, request.StartRaw);
        Assert.Equal(expectedEndRaw, request.EndRaw);
        Assert.Equal(
            expectedStart is null ? null : DateTimeOffset.Parse(expectedStart),
            request.Start);
        Assert.Equal(
            expectedStart is null ? null : DateTimeOffset.Parse(expectedStart).AddHours(1),
            request.End);
    }

    [Fact]
    public void UpdateRequestJsonSerializesTheContractedDateTimeShape()
    {
        var request = new UpdateNoteTaskSuggestionRequest(
            Guid.Parse("11111111-1111-4111-8111-111111111111"),
            "往返", null, 5, null, null, null,
            DateTimeOffset.Parse("2026-11-21T11:00:00Z"),
            DateTimeOffset.Parse("2026-11-21T12:00:00Z"),
            "Asia/Shanghai");

        var json = JsonSerializer.Serialize(
            request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("2026-11-21T11:00:00+00:00", root.GetProperty("start").GetString());
        Assert.Equal("2026-11-21T12:00:00+00:00", root.GetProperty("end").GetString());
        Assert.False(root.TryGetProperty("startRaw", out _));
        Assert.False(root.TryGetProperty("endRaw", out _));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly TempMigrationDatabase _database;
        private readonly ISecretProtector _secrets;
        private readonly DbContextOptions<PimDbContext> _options;
        private readonly FakeUser _currentUser;
        private readonly string _storageRoot = Path.Combine(Path.GetTempPath(),
            "pim-task-suggestion-materials", Guid.NewGuid().ToString("N"));

        private Harness(
            TempMigrationDatabase database,
            Guid owner,
            DbContextOptions<PimDbContext> options,
            FakeUser currentUser,
            ISecretProtector secrets,
            PimDbContext db,
            FakeSourceReader source,
            Wire wire,
            AiModelProfileEntity profile,
            IBackgroundJobClient? jobs)
        {
            _database = database;
            Owner = owner;
            _options = options;
            _currentUser = currentUser;
            _secrets = secrets;
            Db = db;
            Source = source;
            Wire = wire;
            Profile = profile;
            Materials = new NoteMaterialUploadStore(Options.Create(new NoteMaterialUploadOptions
            {
                StorageRoot = _storageRoot
            }));
            Service = new NoteTaskSuggestionService(db, currentUser, source, CreateCalendarService(db),
                TimeProvider.System, NullLogger<NoteTaskSuggestionService>.Instance, Materials, jobs);
            Job = NewJob(db);
        }

        public Guid Owner { get; }
        public Guid NoteId { get; } = Guid.NewGuid();
        public Guid ArtifactId { get; } = Guid.NewGuid();
        public Guid ArtifactVersionId { get; } = Guid.NewGuid();
        public PimDbContext Db { get; }
        public PimDbContext AdminDb => _database.Db;
        public FakeSourceReader Source { get; }
        public NoteMaterialUploadStore Materials { get; }
        public Wire Wire { get; }
        public AiModelProfileEntity Profile { get; }
        public NoteTaskSuggestionService Service { get; }
        public NoteTaskSuggestionExtractionJob Job { get; }

        public static async Task<Harness> CreateAsync(
            string prefix, bool dispatchAvailable = true)
        {
            PimDbContext.RegisterModuleAssembly(typeof(NoteTaskSuggestionsModule).Assembly);
            PimDbContext.RegisterModuleAssembly(typeof(TaskEntity).Assembly);
            var database = await TempMigrationDatabase.CreateAsync(prefix);
            await database.MigrateAsync();
            var owner = Guid.NewGuid();
            var currentUser = new FakeUser(owner);
            var secrets = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
            var profile = new AiModelProfileEntity
            {
                Id = Guid.NewGuid(),
                Revision = Guid.NewGuid(),
                Name = "synthetic-task-text",
                NormalizedName = "synthetic-task-text",
                BaseUrl = "https://synthetic-task-suggestion.invalid/v1",
                Model = "synthetic-task-text-model",
                Enabled = true,
                Capabilities = AiModelCapabilityFlags.Text,
                ApiKeySecret = secrets.Protect("synthetic-task-suggestion-key"),
                TimeoutSeconds = 30,
                MaxOutputTokens = 512
            };
            database.Db.Users.Add(new UserEntity
            {
                Id = owner,
                Username = $"task-suggestion-{owner:N}",
                Email = $"{owner:N}@synthetic.invalid",
                PasswordHash = "synthetic",
                IsActive = true
            });
            database.Db.AiModelProfiles.Add(profile);
            database.Db.AiModelRuntime.Add(new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId,
                Revision = Guid.NewGuid(),
                Enabled = true,
                TextModelId = profile.Id
            });
            await database.Db.SaveChangesAsync();

            var options = new DbContextOptionsBuilder<PimDbContext>()
                .UseNpgsql(database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3))
                .AddInterceptors(new UtcDateTimeOffsetParameterInterceptor())
                .Options;
            var db = new PimDbContext(options, currentUser);
            var source = new FakeSourceReader
            {
                NoteId = Guid.NewGuid(),
                ArtifactId = Guid.NewGuid(),
                ArtifactVersionId = Guid.NewGuid(),
                ContentMarkdown = "# 固定笔记\n\n明天先补测试，再完成实现。周五下午召开评审会。周六下午参加复盘会。",
                InputSha256 = NoteTaskSuggestionService.Hash("synthetic-input"),
                ManifestSha256 = NoteTaskSuggestionService.Hash("synthetic-manifest"),
                GenerationTaskId = Guid.NewGuid()
            };
            source.ContentSha256 = NoteTaskSuggestionService.Hash(source.ContentMarkdown);
            var wire = new Wire();
            return new Harness(database, owner, options, currentUser, secrets, db, source, wire, profile,
                dispatchAvailable ? new RecordingJobs() : null);
        }

        public StartNoteTaskSuggestionExtractionRequest Request() => new(
            Guid.NewGuid(),
            Owner,
            Source.NoteId,
            Source.ArtifactId,
            Source.ArtifactVersionId,
            Source.ContentSha256,
            new(Profile.Id, Profile.Revision, Profile.BaseUrl, true),
            true);

        public void AdvanceSourceVersion()
        {
            Source.ArtifactVersionId = Guid.NewGuid();
            Source.GenerationTaskId = Guid.NewGuid();
            Source.ContentMarkdown += "\n\n重新整理后的同一事项仍应沿用原关联。";
            Source.ContentSha256 = NoteTaskSuggestionService.Hash(Source.ContentMarkdown);
            Source.InputSha256 = NoteTaskSuggestionService.Hash($"synthetic-input-{Source.ArtifactVersionId:N}");
            Source.ManifestSha256 = NoteTaskSuggestionService.Hash($"synthetic-manifest-{Source.ArtifactVersionId:N}");
        }

        public PimDbContext NewContext() => new(_options, _currentUser);

        public PimDbContext NewContext(IInterceptor interceptor) => new(
            new DbContextOptionsBuilder<PimDbContext>(_options).AddInterceptors(interceptor).Options,
            _currentUser);

        public PimDbContext NewContextFor(Guid owner) => new(_options, new FakeUser(owner));

        public async Task<Guid> UploadNoteAsync()
        {
            var material = NoteDerivedFixture.CreateMaterial(withAudio: false, withVisuals: false);
            await NoteDerivedFixture.UploadAsync(Materials, Owner, material);
            Source.NoteId = material.NoteId;
            Source.ArtifactId = Guid.NewGuid();
            Source.ArtifactVersionId = Guid.NewGuid();
            return material.NoteId;
        }

        public NativeNoteRecycleService NewRecycleService(PimDbContext db)
        {
            var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = _storageRoot });
            return new NativeNoteRecycleService(db, Materials,
                new NoteDerivedStore(options, materials: Materials), new NoteAsrTaskStore(options, Materials),
                new AuditLogService(db), purgeContributors: [new NoteTaskSuggestionPurgeContributor(db, Materials)]);
        }

        public CalendarService NewCalendarService(PimDbContext db, Guid owner) => new(
            db,
            new FakeUser(owner),
            new RecurrenceService(NullLogger<RecurrenceService>.Instance),
            new EventAttachmentService(db),
            TimeProvider.System);

        public NoteTaskSuggestionService NewService(
            PimDbContext db, bool dispatchAvailable = true, Guid? owner = null)
        {
            var serviceOwner = owner ?? Owner;
            return new(
                db,
                owner is null ? _currentUser : new FakeUser(serviceOwner),
                Source,
                NewCalendarService(db, serviceOwner),
                TimeProvider.System,
                NullLogger<NoteTaskSuggestionService>.Instance,
                Materials,
                dispatchAvailable ? new RecordingJobs() : null);
        }

        public async Task<NoteTaskSuggestionDto> CreateSuggestionAsync(
            string title = "先写测试",
            NoteTaskSuggestionKindDto kind = NoteTaskSuggestionKindDto.Task,
            DateTimeOffset? due = null,
            DateTimeOffset? start = null,
            DateTimeOffset? end = null,
            string? timeZoneId = null,
            string? sourceReference = null,
            string? actionReference = null,
            bool useDefaultSourceIdentity = true)
        {
            if (useDefaultSourceIdentity && sourceReference is null && actionReference is null)
            {
                (sourceReference, actionReference) = kind == NoteTaskSuggestionKindDto.Task
                    ? ("明天先补测试", "先补测试")
                    : ("周五下午召开评审会", "召开评审会");
            }
            else
            {
                actionReference ??= sourceReference;
            }

            var extraction = await Service.StartExtractionAsync(Request(), default);
            var payload = new Dictionary<string, object?>
            {
                ["kind"] = kind.ToString(),
                ["title"] = title,
                ["description"] = "覆盖真实 PostgreSQL",
                ["priority"] = 9,
                ["due"] = kind == NoteTaskSuggestionKindDto.Task
                    ? due ?? DateTimeOffset.Parse("2026-11-02T01:00:00Z")
                    : null,
                ["start"] = kind == NoteTaskSuggestionKindDto.Event ? start : null,
                ["end"] = kind == NoteTaskSuggestionKindDto.Event ? end : null,
                ["timeZoneId"] = kind == NoteTaskSuggestionKindDto.Event ? timeZoneId : null,
                ["sourceReference"] = sourceReference,
                ["actionReference"] = actionReference
            };
            Wire.Reply = JsonSerializer.Serialize(new
            {
                suggestions = new[] { payload }
            });
            await Job.RunAsync(Owner, extraction.Id, default);
            Db.ChangeTracker.Clear();
            var stored = await AdminDb.Set<NoteTaskSuggestionEntity>().AsNoTracking()
                .SingleAsync(x => x.ExtractionId == extraction.Id);
            return await Service.GetAsync(stored.Id, default);
        }

        public async Task<NoteTaskSuggestionDto> ExtractSuggestionAsync(
            string title,
            string? sourceReference,
            DateTimeOffset? due = null,
            NoteTaskSuggestionKindDto kind = NoteTaskSuggestionKindDto.Task,
            DateTimeOffset? start = null,
            DateTimeOffset? end = null,
            string? timeZoneId = null,
            string? actionReference = null)
        {
            return await CreateSuggestionAsync(
                title,
                kind,
                due ?? DateTimeOffset.Parse("2026-11-02T01:00:00Z"),
                start,
                end,
                timeZoneId,
                sourceReference,
                actionReference,
                useDefaultSourceIdentity: false);
        }

        public async Task WaitForJobClaimAsync(Guid extractionId, CancellationToken ct)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                AdminDb.ChangeTracker.Clear();
                var status = await AdminDb.Set<NoteTaskSuggestionExtractionEntity>()
                    .AsNoTracking()
                    .Where(x => x.Id == extractionId)
                    .Select(x => x.Status)
                    .SingleAsync(ct);
                if (status == NoteTaskSuggestionExtractionStatuses.Running)
                    return;
                await Task.Delay(25, ct);
            }
            throw new TimeoutException("Extraction job did not claim before the test deadline");
        }

        public async Task RunPausedAsync(Guid extractionId, Func<CancellationToken, Task> whilePaused,
            bool beforeDispatch = false)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Pause()
            {
                paused.TrySetResult();
                return resume.Task.WaitAsync(timeout.Token);
            }

            if (beforeDispatch) Wire.BeforeDispatch = Pause;
            else Wire.BeforeReply = Pause;
            var run = Job.RunAsync(Owner, extractionId, timeout.Token);
            try
            {
                await paused.Task.WaitAsync(timeout.Token);
                await whilePaused(timeout.Token);
            }
            finally
            {
                Wire.BeforeDispatch = null;
                Wire.BeforeReply = null;
                resume.TrySetResult();
                await run;
            }
        }

        public NoteTaskSuggestionExtractionJob NewJob(PimDbContext db)
        {
            var calls = new AiTextCallService(db, _secrets, new AiProfileChatClientFactory(Wire),
                _currentUser, new AiTextCallGate());
            return new NoteTaskSuggestionExtractionJob(db, CreateCalendarService(db),
                new AiTextNoteTaskSuggestionModelClient(calls, db, Materials),
                Source,
                TimeProvider.System,
                NullLogger<NoteTaskSuggestionExtractionJob>.Instance, Materials);
        }

        public async Task DeleteTaskAsync(Guid id)
        {
            await CreateCalendarService(Db).DeleteTaskAsync(id, default);
            Db.ChangeTracker.Clear();
        }

        public async Task DeleteEventAsync(Guid id)
        {
            await CreateCalendarService(Db).DeleteEventAsync(id, default);
            Db.ChangeTracker.Clear();
        }

        private CalendarService CreateCalendarService(PimDbContext db) => NewCalendarService(db, Owner);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _database.DisposeAsync();
            if (Directory.Exists(_storageRoot)) Directory.Delete(_storageRoot, recursive: true);
        }
    }

    private sealed class PauseEnqueueCommit : DbTransactionInterceptor
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Ready.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class CancelDraftWrite(CancellationTokenSource stopWorker) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<NoteTaskSuggestionEntity>()
                .Any(entry => entry.State == EntityState.Added))
            {
                stopWorker.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RecordingJobs : IBackgroundJobClient
    {
        public string Create(Hangfire.Common.Job job, Hangfire.States.IState state) =>
            Guid.NewGuid().ToString("N");

        public bool ChangeState(
            string jobId, Hangfire.States.IState state, string expectedState) => true;
    }

    private sealed class FakeUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId { get; } = id;
        public string? Role => "user";
    }

    private sealed class FakeSourceReader : INoteTaskSuggestionSourceReader
    {
        public Guid NoteId { get; set; }
        public Guid ArtifactId { get; set; }
        public Guid ArtifactVersionId { get; set; }
        public string ContentMarkdown { get; set; } = "";
        public string ContentSha256 { get; set; } = "";
        public string InputSha256 { get; set; } = "";
        public string ManifestSha256 { get; set; } = "";
        public Guid? GenerationTaskId { get; set; }
        public string SourceReferenceCorpus { get; set; } =
            "明天先补测试，再完成实现。周五下午召开评审会。周六下午参加复盘会。";
        public IReadOnlyList<NoteDerivedTaskSuggestionDraft>? Recommendations { get; set; }
        public int ReadCount { get; private set; }
        public Func<Task>? BeforeReturn { get; set; }

        public async Task<NoteTaskSuggestionSource> ReadAsync(Guid artifactId, Guid versionId, CancellationToken ct)
        {
            ReadCount++;
            if (BeforeReturn is { } beforeReturn) await beforeReturn();
            return new NoteTaskSuggestionSource(
                NoteId,
                ArtifactId,
                ArtifactVersionId,
                ContentMarkdown,
                ContentSha256,
                InputSha256,
                ManifestSha256,
                GenerationTaskId)
            {
                SourceReferenceCorpus = SourceReferenceCorpus,
                Recommendations = Recommendations
            };
        }
    }

    private sealed class Wire : IHttpClientFactory
    {
        public string Reply { get; set; } = """{"suggestions":[]}""";
        public TimeSpan Delay { get; set; }
        public Func<Task>? BeforeDispatch { get; set; }
        public Func<Task>? BeforeReply { get; set; }
        public int Calls => Volatile.Read(ref _calls);
        public string? LastRequestBody { get; private set; }

        public HttpClient CreateClient(string name)
        {
            var transport = new AiTextResponseLimitHandler { InnerHandler = new Handler(this) };
            return BeforeDispatch is { } pause
                ? new HttpClient(new BeforeDispatchHandler(pause) { InnerHandler = transport })
                : new HttpClient(transport);
        }

        private sealed class BeforeDispatchHandler(Func<Task> pause) : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken ct)
            {
                await pause();
                return await base.SendAsync(request, ct);
            }
        }

        private sealed class Handler(Wire owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner._calls);
                if (owner.BeforeReply is { } beforeReply) await beforeReply();
                if (owner.Delay > TimeSpan.Zero)
                    await Task.Delay(owner.Delay, ct);
                owner.LastRequestBody = await request.Content!.ReadAsStringAsync(ct);
                var body = JsonSerializer.Serialize(new
                {
                    id = "synthetic-task-suggestion",
                    created = 1793500000,
                    model = "synthetic-task-text-model",
                    @object = "chat.completion",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            finish_reason = "stop",
                            message = new { role = "assistant", content = owner.Reply }
                        }
                    },
                    usage = new { prompt_tokens = 12, completion_tokens = 8, total_tokens = 20 }
                });
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
        }

        private int _calls;
    }
}
