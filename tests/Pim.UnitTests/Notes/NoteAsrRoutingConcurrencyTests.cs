using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Text.Json;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notes;

/// <summary>
/// Real relational concurrency proof for #516 phase 1. Prefers a disposable synthetic
/// PostgreSQL cluster via PIM_ASR516_PG; otherwise uses the CI-owned PIM_TEST_CONN database.
/// Never points at production.
/// </summary>
[Collection("NoteAsrRoutingConcurrencyPg")]
public sealed class NoteAsrRoutingConcurrencyTests
{
    private static readonly string StorageRoot = Path.Combine(Path.GetTempPath(), "pim-asr516-tests");
    private static string? ConnectionString =>
        Environment.GetEnvironmentVariable("PIM_ASR516_PG") ??
        Environment.GetEnvironmentVariable("PIM_TEST_CONN");

    [SkippableFact]
    public async Task Local_evidence_without_matching_receipt_never_counts_as_success()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "No test PostgreSQL connection is configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        await using var db = NewDb(owner);
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        var state = await new NoteAsrTaskStore(Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = StorageRoot
        })).ReadAsync(owner, attempt.TaskId, CancellationToken.None);
        // A forged local row that has no matching success receipt must not hide work or complete.
        db.NoteAsrSegmentEvidence.Add(new NoteAsrSegmentEvidenceEntity
        {
            OwnerId = owner, AttemptId = attemptId, TaskId = attempt.TaskId, VersionId = attempt.VersionId,
            Route = NoteAsrRoute.Local, FencingToken = 1, SegmentIndex = 0,
            RecordingId = state.Steps[0].RecordingId, RecordingSegment = state.Steps[0].RecordingSegment,
            ChunkIndex = state.Steps[0].ChunkIndex, SourceFileIndex = state.Steps[0].FileIndex,
            SourceSha256 = state.Steps[0].Sha256, SourceOffsetSamples = state.Steps[0].SourceOffset,
            Samples = state.Steps[0].Samples, ReceiptKind = "local",
            ProviderHandle = "forged-handle", ResultText = "伪造结果",
            ResultSha256 = NoteDerivedFixture.Digest(System.Text.Encoding.UTF8.GetBytes("伪造结果"))
        });
        await db.SaveChangesAsync();
        await using (var claimDb = NewDb(owner))
        {
            var claim = await NewService(claimDb, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "forged-claim"),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            Assert.Equal(new[] { 0, 1, 2 }, claim.Execution!.Segments.Select(x => x.Index).ToArray());
            var error = await Assert.ThrowsAsync<DomainException>(() => NewService(claimDb, owner).AcknowledgeAsync(
                attemptId, new NoteAsrAckRequest(claim.Lease!.LeaseId, claim.Lease.LeaseToken,
                    claim.Lease.FencingToken, "complete", "Succeeded", 0, null, null, null),
                CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
        }
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        await using (var viewDb = NewDb(owner))
        {
            var service = NewNoteService(viewDb, owner, new NoteMaterialUploadStore(options),
                new NoteAsrTaskStore(options));
            var segments = await service.SegmentsAsync(attempt.TaskId, 0, 20, CancellationToken.None);
            Assert.NotEqual("Succeeded", segments.Items[0].Status);
            Assert.Equal("Queued", segments.Items[0].Status);
            Assert.Null(segments.Items[0].Transcript);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Stale_fail_receipt_does_not_stop_a_segment_after_no_content_restore_advances_its_epoch()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "No test PostgreSQL connection is configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var tasks = new NoteAsrTaskStore(options);
        NoteAsrAttemptEntity attempt;
        await using (var lookup = NewDb(owner))
        {
            attempt = await lookup.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        }
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "stale-fail-after-restore"), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);

        var restored = await tasks.ReadAsync(owner, attempt.TaskId, CancellationToken.None);
        var priorEpoch = restored.Steps[0].ExecutionEpoch;
        var step = restored.Steps[0];
        step.Current.Status = "Succeeded";
        step.AdoptTranscript("保留的转写");
        step.NoContentPreviousTranscript = step.DisplayedTranscript;
        step.NoContentPreviousStatus = step.Current.Status;
        step.NoContentMarked = true;
        step.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
        step.ExecutionEpoch = Guid.NewGuid();
        step.NoContentMarked = false;
        step.DisplayedTranscript = step.NoContentPreviousTranscript;
        step.AwaitingExplicitRetranscription = false;
        step.Attempts.Add(new NoteAsrAttempt { Status = "Succeeded" });
        step.ExecutionEpoch = Guid.NewGuid();
        restored.CompletionAcknowledged = false;
        await WriteTaskStateAsync(restored);
        Assert.NotEqual(priorEpoch, restored.Steps[0].ExecutionEpoch);

        await using (var db = NewDb(owner))
            await NewService(db, owner).AcknowledgeAsync(attemptId,
                TerminalAck(claim, "fail", "Failed"), CancellationToken.None);

        var current = await tasks.ReadAsync(owner, attempt.TaskId, CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var repaired = await NewService(db, owner).RepairAcknowledgedTaskAsync(
                owner, current, CancellationToken.None);
            Assert.False(repaired.StopRequested);
            Assert.Equal("Succeeded", repaired.Steps[0].Current.Status);
            Assert.Equal("保留的转写", repaired.Steps[0].DisplayedTranscript);
            Assert.Equal(current.Revision, repaired.Revision);
        }
        await using (var db = NewDb(owner))
        {
            var persisted = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
            Assert.Equal("Failed", persisted.State);
            Assert.True(await db.NoteAsrAckReceipts.AnyAsync(x => x.AttemptId == attemptId && x.Kind == "fail"));
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Fail_receipt_does_not_stop_a_task_when_every_segment_is_marked_no_content()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "No test PostgreSQL connection is configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        var tasks = new NoteAsrTaskStore(Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot }));
        NoteAsrAttemptEntity attempt;
        await using (var lookup = NewDb(owner))
            attempt = await lookup.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        var state = await tasks.ReadAsync(owner, attempt.TaskId, CancellationToken.None);
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "fail-after-all-no-content"), CancellationToken.None);
        foreach (var step in state.Steps)
        {
            step.NoContentMarked = true;
            step.Current.Status = "NoContent";
            step.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
            step.ExecutionEpoch = Guid.NewGuid();
        }
        state.CompletionAcknowledged = true;
        await WriteTaskStateAsync(state);

        await using (var db = NewDb(owner))
            await NewService(db, owner).AcknowledgeAsync(attemptId,
                TerminalAck(claim, "fail", "Failed"), CancellationToken.None);

        var current = await tasks.ReadAsync(owner, state.Request.TaskId, CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var repaired = await NewService(db, owner).RepairAcknowledgedTaskAsync(
                owner, current, CancellationToken.None);
            Assert.False(repaired.StopRequested);
            Assert.True(repaired.CompletionAcknowledged);
            Assert.All(repaired.Steps, step => Assert.True(step.NoContentMarked));
            Assert.Equal(current.Revision, repaired.Revision);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Local_partial_retry_reissues_only_missing_segments_and_keeps_cross_fence_proof()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "No test PostgreSQL connection is configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var taskId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var routeRevision = Guid.NewGuid();
        var inputSha = NoteMaterialManifestValidator.Hash(material.Request.InputJson);
        var now = DateTimeOffset.UtcNow;
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            await db.NoteAsrNodes.AddAsync(Node(owner, nodeA, "node-a", now));
            db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
            {
                Id = attemptId, OwnerId = owner, TaskId = taskId, NoteId = material.NoteId,
                VersionId = material.Request.VersionId, InputSha256 = inputSha, Route = NoteAsrRoute.Local,
                State = "Queued", Language = "zh", ExpectedSegments = 3, LocalModelId = "local-model",
                LocalModelRevision = "r1", ConfigRevision = routeRevision,
                ConsentVersion = "consent-local", ExecutionMode = NoteAsrExecutionMode.Realtime
            });
            await db.SaveChangesAsync();
        }
        await WriteTaskStateAsync(new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId, null, "zh"),
            Fingerprint = new string('b', 64), NoteId = material.NoteId, InputSha256 = inputSha,
            ManifestSha256 = new string('c', 64), AttemptId = attemptId, Route = NoteAsrRoute.Local,
            RouteConfigRevision = routeRevision, RouteConsentVersion = "consent-local",
            ExecutionMode = NoteAsrExecutionMode.Realtime,
            Steps = Enumerable.Range(0, 3).Select(i => new NoteAsrStep
            {
                Index = i, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = i,
                FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c{i:D6}.wav",
                Sha256 = NoteDerivedFixture.Digest(material.Content[5]), SourceOffset = 0,
                RecordingOffset = i, TimelineOffset = i, Samples = 1_000, Attempts = [new()]
            }).ToList()
        });
        NoteAsrClaimDto first;
        await using (var db = NewDb(owner))
        {
            first = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "partial-1"), CancellationToken.None);
            Assert.Equal("claimed", first.Status);
            Assert.Equal(new[] { 0, 1, 2 }, first.Execution!.Segments.Select(x => x.Index).ToArray());
        }
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            var lease = first.Lease!;
            await service.AcknowledgeAsync(attemptId, new NoteAsrAckRequest(lease.LeaseId, lease.LeaseToken,
                lease.FencingToken, "segment", "Succeeded", 0, "local-handle-0", null, null, "第一段"),
                CancellationToken.None);
            await service.AcknowledgeAsync(attemptId, new NoteAsrAckRequest(lease.LeaseId, lease.LeaseToken,
                lease.FencingToken, "segment", "Succeeded", 1, "local-handle-1-old", null, null, "旧第二段"),
                CancellationToken.None);
            await service.AcknowledgeAsync(attemptId, new NoteAsrAckRequest(lease.LeaseId, lease.LeaseToken,
                lease.FencingToken, "fail", "Failed", 0, null, "engine_failed", "synthetic failure"),
                CancellationToken.None);
        }
        NoteAsrTaskDto afterFailure;
        Guid staleRevision;
        await using (var db = NewDb(owner))
        {
            var service = NewNoteService(db, owner, materials, tasks);
            afterFailure = await service.GetAsync(taskId, CancellationToken.None);
            staleRevision = afterFailure.Revision;
            Assert.True(afterFailure.StopRequested);
            var failedView = await service.SegmentsAsync(taskId, 0, 20, CancellationToken.None);
            Assert.Equal("第一段", failedView.Items[0].Transcript);
            Assert.Equal("Succeeded", failedView.Items[0].Status);
            Assert.Equal("旧第二段", failedView.Items[1].Transcript);
            Assert.Equal("Succeeded", failedView.Items[1].Status);
        }
        // A repeated unchanged GET must not rotate Revision, otherwise Retry's ExpectedRevision is stale.
        await using (var db = NewDb(owner))
        {
            var service = NewNoteService(db, owner, materials, tasks);
            var again = await service.GetAsync(taskId, CancellationToken.None);
            Assert.Equal(staleRevision, again.Revision);
            // Illegal retries must not touch the task file or the attempt row.
            var beforeReject = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            var outOfRange = await Assert.ThrowsAsync<DomainException>(() => service.RetryAsync(taskId,
                new RetryNoteAsrRequest(Guid.NewGuid(), owner, staleRevision, [9], null, false),
                CancellationToken.None));
            Assert.Equal(40901, outOfRange.ErrorCode);
            var staleRev = await Assert.ThrowsAsync<DomainException>(() => service.RetryAsync(taskId,
                new RetryNoteAsrRequest(Guid.NewGuid(), owner, Guid.NewGuid(), [1], null, false),
                CancellationToken.None));
            Assert.Equal(40901, staleRev.ErrorCode);
            var afterReject = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            Assert.Equal(beforeReject.Revision, afterReject.Revision);
            Assert.Empty(afterReject.Retries);
            var row = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
            Assert.Equal("Failed", row.State);
        }
        NoteAsrClaimDto second;
        await using (var db = NewDb(owner))
        {
            var service = NewNoteService(db, owner, materials, tasks);
            await service.RetryAsync(taskId, new RetryNoteAsrRequest(Guid.NewGuid(), owner,
                staleRevision, [1, 2], null, false), CancellationToken.None);
        }
        await using (var db = NewDb(owner))
        {
            second = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "partial-2"), CancellationToken.None);
            Assert.Equal("claimed", second.Status);
            Assert.Equal(new[] { 1, 2 }, second.Execution!.Segments.Select(x => x.Index).ToArray());
            Assert.Equal(3, second.Execution.ExpectedSegments);
        }
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            var stale = first.Lease!;
            var error = await Assert.ThrowsAsync<DomainException>(() => service.AcknowledgeAsync(attemptId,
                new NoteAsrAckRequest(stale.LeaseId, stale.LeaseToken, stale.FencingToken,
                    "segment", "Succeeded", 0, "local-handle-0", null, null, "第一段"), CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
            var lease = second.Lease!;
            await service.AcknowledgeAsync(attemptId, new NoteAsrAckRequest(lease.LeaseId, lease.LeaseToken,
                lease.FencingToken, "segment", "Succeeded", 1, "local-handle-1", null, null, "新第二段"),
                CancellationToken.None);
            await service.AcknowledgeAsync(attemptId, new NoteAsrAckRequest(lease.LeaseId, lease.LeaseToken,
                lease.FencingToken, "segment", "Succeeded", 2, "local-handle-2", null, null, "第三段"),
                CancellationToken.None);
            var completed = await service.AcknowledgeAsync(attemptId, new NoteAsrAckRequest(lease.LeaseId,
                lease.LeaseToken, lease.FencingToken, "complete", "Succeeded", 0, null, null, null),
                CancellationToken.None);
            Assert.Equal("accepted", completed.Status);
        }
        await using (var db = NewDb(owner))
        {
            var service = NewNoteService(db, owner, materials, tasks);
            var done = await service.GetAsync(taskId, CancellationToken.None);
            Assert.Equal("Succeeded", done.Phase);
            Assert.False(done.StopRequested);
            var segments = await service.SegmentsAsync(taskId, 0, 20, CancellationToken.None);
            Assert.Equal(new[] { "第一段", "新第二段", "第三段" }, segments.Items.Select(x => x.Transcript).ToArray());
            Assert.All(segments.Items, x => Assert.Equal("Succeeded", x.Status));
            var again = await service.GetAsync(taskId, CancellationToken.None);
            Assert.Equal("Succeeded", again.Phase);
            Assert.Equal(done.Revision, again.Revision);
        }
        await using (var check = NewDb(owner))
        {
            var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
            Assert.Equal("Succeeded", attempt.State);
            Assert.Equal(2L, attempt.FencingToken);
            Assert.Equal(4, await check.NoteAsrSegmentEvidence.CountAsync(x => x.OwnerId == owner && x.AttemptId == attemptId));
        }
        await CleanupAsync(owner);
    }
    [SkippableFact]
    public async Task Two_nodes_claiming_same_attempt_produce_exactly_one_active_lease()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var nodeB = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, nodeB);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dbA = NewDb(owner);
        await using var dbB = NewDb(owner);
        var serviceA = NewService(dbA, owner);
        var serviceB = NewService(dbB, owner);
        var claimA = Task.Run(async () => { await gate.Task; return await serviceA.ClaimAsync(
            new ClaimNoteAsrTaskRequest(nodeA, "claim-a"), CancellationToken.None); });
        var claimB = Task.Run(async () => { await gate.Task; return await serviceB.ClaimAsync(
            new ClaimNoteAsrTaskRequest(nodeB, "claim-b"), CancellationToken.None); });
        gate.SetResult();
        var results = await Task.WhenAll(claimA, claimB);

        Assert.Equal(1, results.Count(x => x.Status == "claimed"));
        Assert.Equal(1, results.Count(x => x.Status == "contended"));
        await using var check = NewDb(owner);
        Assert.Equal(1, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner && x.Status == "Active"));
        Assert.Equal(1, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner && x.AttemptId == attemptId));
        Assert.Equal(1, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner && x.Kind == "claim"));
        Assert.Equal(1L, await check.NoteAsrAttempts.Where(x => x.Id == attemptId).Select(x => x.FencingToken).SingleAsync());
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Replaying_same_idempotency_key_returns_same_lease_without_extra_fence()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dbA = NewDb(owner);
        await using var dbB = NewDb(owner);
        var claimA = Task.Run(async () => { await gate.Task; return await NewService(dbA, owner).ClaimAsync(
            new ClaimNoteAsrTaskRequest(nodeA, "same-key"), CancellationToken.None); });
        var claimB = Task.Run(async () => { await gate.Task; return await NewService(dbB, owner).ClaimAsync(
            new ClaimNoteAsrTaskRequest(nodeA, "same-key"), CancellationToken.None); });
        gate.SetResult();
        var results = await Task.WhenAll(claimA, claimB);

        Assert.All(results, x => Assert.Equal("claimed", x.Status));
        Assert.Single(results.Select(x => x.Lease!.LeaseId).Distinct());
        Assert.All(results, x => Assert.Equal(1L, x.Lease!.FencingToken));
        await using var check = NewDb(owner);
        Assert.Equal(1, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(1, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner && x.Kind == "claim"));
        Assert.Equal(1L, await check.NoteAsrAttempts.Where(x => x.Id == attemptId).Select(x => x.FencingToken).SingleAsync());
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Claim_replay_after_heartbeat_expiry_returns_original_live_lease_only()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var nodeB = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, nodeB);
        NoteAsrClaimDto first;
        await using (var db = NewDb(owner))
            first = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "heartbeat-expiry-replay"), CancellationToken.None);
        Assert.Equal("claimed", first.Status);
        Assert.NotNull(first.Lease);

        await using (var db = NewDb(owner))
        {
            var stale = DateTimeOffset.UtcNow.AddMinutes(-10);
            await db.NoteAsrNodes.Where(x => x.Id == nodeA)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastHeartbeatAt, stale));
        }

        await using (var db = NewDb(owner))
        {
            var replay = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "heartbeat-expiry-replay"), CancellationToken.None);
            Assert.Equal("claimed", replay.Status);
            Assert.Equal(first.Lease!.LeaseId, replay.Lease!.LeaseId);
            Assert.Equal(first.Lease.LeaseToken, replay.Lease.LeaseToken);
            Assert.Equal(first.Lease.FencingToken, replay.Lease.FencingToken);
        }

        await using (var db = NewDb(owner))
        {
            var newClaim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "new-key-after-expiry"), CancellationToken.None);
            Assert.Equal("unavailable", newClaim.Status);
            Assert.Null(newClaim.Lease);
        }

        await using (var db = NewDb(owner))
        {
            var otherNodeReplay = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeB, "heartbeat-expiry-replay"), CancellationToken.None);
            Assert.Equal("replayed", otherNodeReplay.Status);
            Assert.Null(otherNodeReplay.Lease);
        }

        await using (var check = NewDb(owner))
        {
            Assert.Equal(1, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, await check.NoteAsrAckReceipts.CountAsync(x =>
                x.OwnerId == owner && x.Kind == "claim" && x.ProviderHandle == "heartbeat-expiry-replay"));
            Assert.Equal(1L, await check.NoteAsrAttempts.Where(x => x.Id == attemptId)
                .Select(x => x.FencingToken).SingleAsync());
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Stale_ack_after_newer_fence_cannot_mutate_attempt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "stale-claim"), CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var attempt = await db.NoteAsrAttempts.SingleAsync(x => x.Id == attemptId);
            attempt.FencingToken = 99; attempt.State = "Leased";
            var oldLease = await db.NoteAsrLeases.SingleAsync(x => x.Id == claim.LeaseId);
            oldLease.Status = "Expired"; oldLease.EndedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        await using var staleDb = NewDb(owner);
        var error = await Assert.ThrowsAsync<DomainException>(() => NewService(staleDb, owner).AcknowledgeAsync(attemptId,
            new NoteAsrAckRequest(claim.LeaseId!.Value, claim.Lease.LeaseToken, claim.Lease.FencingToken,
                "complete", "Succeeded", 0, "provider-1", null, null), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        await using var check = NewDb(owner);
        var row = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal(99L, row.FencingToken);
        Assert.Equal(0, row.CompletedSegments);
        Assert.Equal("Leased", row.State);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Complete_requires_all_segments_and_is_idempotent_without_double_counting()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "ack-claim"), CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            for (var i = 0; i < 3; i++)
                await service.AcknowledgeAsync(attemptId, SegmentAck(claim, i, "Succeeded"), CancellationToken.None);
        }
        var ack = new NoteAsrAckRequest(claim.LeaseId!.Value, claim.Lease.LeaseToken, claim.Lease.FencingToken,
            "complete", "Succeeded", 0, "provider-1", null, null);
        await using (var db = NewDb(owner))
        {
            var first = await NewService(db, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None);
            Assert.Equal("accepted", first.Status);
        }
        await using (var db = NewDb(owner))
            await db.NoteAsrLeases.Where(x => x.Id == claim.LeaseId).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        await using (var db = NewDb(owner))
        {
            var second = await NewService(db, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None);
            Assert.True(second.Duplicate);
        }
        await using var check = NewDb(owner);
        var row = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Succeeded", row.State);
        Assert.Equal(3, row.CompletedSegments);
        Assert.Equal(3, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner && x.AttemptId == attemptId && x.Kind == "segment"));
        Assert.Equal(1, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner && x.AttemptId == attemptId && x.Kind == "complete"));
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Complete_with_missing_segment_is_rejected_and_partial_results_remain()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "missing-claim"), CancellationToken.None);
        await using var db2 = NewDb(owner);
        var service = NewService(db2, owner);
        await service.AcknowledgeAsync(attemptId, SegmentAck(claim, 0, "Succeeded"), CancellationToken.None);
        var error = await Assert.ThrowsAsync<DomainException>(() => service.AcknowledgeAsync(attemptId,
            TerminalAck(claim, "complete", "Succeeded"), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        Assert.Contains("1", error.Message);
        var row = await db2.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Leased", row.State);
        Assert.Equal(1, row.CompletedSegments);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Complete_with_failed_segment_is_rejected_and_keeps_partial_results()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "failed-segment"), CancellationToken.None);
        await using var work = NewDb(owner);
        var service = NewService(work, owner);
        await service.AcknowledgeAsync(attemptId, SegmentAck(claim, 0, "Succeeded"), CancellationToken.None);
        await service.AcknowledgeAsync(attemptId, SegmentAck(claim, 1, "Failed"), CancellationToken.None);
        await service.AcknowledgeAsync(attemptId, SegmentAck(claim, 2, "Succeeded"), CancellationToken.None);
        var error = await Assert.ThrowsAsync<DomainException>(() => service.AcknowledgeAsync(attemptId,
            TerminalAck(claim, "complete", "Succeeded"), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        var row = await work.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Leased", row.State);
        Assert.Equal(2, row.CompletedSegments);
        Assert.Equal(1, row.FailedSegments);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Complete_after_lease_expiry_is_rejected_without_terminal_receipt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "expired-terminal"), CancellationToken.None);
        await using var work = NewDb(owner);
        var service = NewService(work, owner);
        for (var i = 0; i < 3; i++)
            await service.AcknowledgeAsync(attemptId, SegmentAck(claim, i, "Succeeded"), CancellationToken.None);
        await work.NoteAsrLeases.Where(x => x.Id == claim.LeaseId).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));

        var error = await Assert.ThrowsAsync<DomainException>(() => service.AcknowledgeAsync(attemptId,
            TerminalAck(claim, "complete", "Succeeded"), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        var row = await work.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Leased", row.State);
        Assert.Equal(3, row.CompletedSegments);
        Assert.Equal(0, await work.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner &&
            x.AttemptId == attemptId && x.Kind == "complete"));
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Exact_terminal_replay_with_wrong_token_is_rejected_before_duplicate_path()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "identity-first"), CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            for (var i = 0; i < 3; i++)
                await service.AcknowledgeAsync(attemptId, SegmentAck(claim, i, "Succeeded"), CancellationToken.None);
            var terminal = TerminalAck(claim, "complete", "Succeeded");
            Assert.Equal("accepted", (await service.AcknowledgeAsync(attemptId, terminal, CancellationToken.None)).Status);
            var forged = terminal with { LeaseToken = Guid.NewGuid() };
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                service.AcknowledgeAsync(attemptId, forged, CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
        }
        await using var check = NewDb(owner);
        var row = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Succeeded", row.State);
        Assert.Equal(3, row.CompletedSegments);
        Assert.Equal(1, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner &&
            x.AttemptId == attemptId && x.Kind == "complete"));
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Concurrent_identical_terminal_acks_are_idempotent()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "terminal-claim"), CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            for (var i = 0; i < 3; i++)
                await service.AcknowledgeAsync(attemptId, SegmentAck(claim, i, "Succeeded"), CancellationToken.None);
        }
        var ack = TerminalAck(claim, "complete", "Succeeded");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dbA = NewDb(owner);
        await using var dbB = NewDb(owner);
        var one = Task.Run(async () => { await gate.Task; return await NewService(dbA, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None); });
        var two = Task.Run(async () => { await gate.Task; return await NewService(dbB, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None); });
        gate.SetResult();
        var results = await Task.WhenAll(one, two);
        Assert.Equal(1, results.Count(x => x.Status == "accepted"));
        Assert.Equal(1, results.Count(x => x.Duplicate));
        await using var check = NewDb(owner);
        var row = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Succeeded", row.State);
        Assert.Equal(3, row.CompletedSegments);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Renew_and_withdraw_race_cannot_resurrect_lease_or_attempt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var seed = NewDb(owner))
            claim = await NewService(seed, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "renew-withdraw"), CancellationToken.None);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var renewDb = NewDb(owner);
        await using var withdrawDb = NewDb(owner);
        var renew = Task.Run(async () =>
        {
            await gate.Task;
            return await Capture(() => NewService(renewDb, owner).RenewLeaseAsync(claim.LeaseId!.Value,
                new NoteAsrLeaseHeartbeatRequest(claim.LeaseId.Value, claim.Lease.LeaseToken,
                    claim.Lease.FencingToken), CancellationToken.None));
        });
        var withdraw = Task.Run(async () =>
        {
            await gate.Task;
            return await Capture(() => NewService(withdrawDb, owner).WithdrawNodeAsync(nodeA, CancellationToken.None));
        });
        gate.SetResult();
        var outcomes = await Task.WhenAll(renew, withdraw);
        Assert.Null(outcomes[1]);
        Assert.True(outcomes[0] is null or DomainException { ErrorCode: 40901 });

        await using var check = NewDb(owner);
        Assert.Equal("Expired", await check.NoteAsrLeases.Where(x => x.Id == claim.LeaseId)
            .Select(x => x.Status).SingleAsync());
        var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal("Unknown", attempt.State);
        Assert.Equal("node_withdrawn", attempt.LastErrorCode);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Concurrent_complete_and_withdraw_never_overwrite_succeeded_attempt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "complete-withdraw"), CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            for (var i = 0; i < 3; i++)
                await service.AcknowledgeAsync(attemptId, SegmentAck(claim, i, "Succeeded"), CancellationToken.None);
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var completeDb = NewDb(owner);
        await using var withdrawDb = NewDb(owner);
        var terminal = TerminalAck(claim, "complete", "Succeeded");
        var complete = Task.Run(async () =>
        {
            await gate.Task;
            return await Capture(() => NewService(completeDb, owner)
                .AcknowledgeAsync(attemptId, terminal, CancellationToken.None));
        });
        var withdraw = Task.Run(async () =>
        {
            await gate.Task;
            return await Capture(() => NewService(withdrawDb, owner).WithdrawNodeAsync(nodeA, CancellationToken.None));
        });
        gate.SetResult();
        var outcomes = await Task.WhenAll(complete, withdraw);
        Assert.Null(outcomes[1]);
        Assert.True(outcomes[0] is null or DomainException { ErrorCode: 40901 });

        await using var check = NewDb(owner);
        var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        var lease = await check.NoteAsrLeases.AsNoTracking().SingleAsync(x => x.Id == claim.LeaseId);
        if (outcomes[0] is null)
        {
            Assert.Equal("Succeeded", attempt.State);
            Assert.Equal("Completed", lease.Status);
        }
        else
        {
            Assert.Equal("Unknown", attempt.State);
            Assert.Equal("Expired", lease.Status);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Conflicting_payload_for_same_segment_is_rejected_not_treated_as_duplicate()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(new ClaimNoteAsrTaskRequest(nodeA, "conflict-claim"), CancellationToken.None);
        await using var db2 = NewDb(owner);
        var service = NewService(db2, owner);
        await service.AcknowledgeAsync(attemptId, SegmentAck(claim, 0, "Succeeded"), CancellationToken.None);
        var error = await Assert.ThrowsAsync<DomainException>(() => service.AcknowledgeAsync(attemptId,
            SegmentAck(claim, 0, "Failed"), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        var row = await db2.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
        Assert.Equal(1, row.CompletedSegments);
        Assert.Equal(0, row.FailedSegments);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Claim_expires_this_nodes_stale_active_lease_before_claiming_new_attempt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeA = Guid.NewGuid();
        var oldAttemptId = await SeedAsync(owner, nodeA, Guid.NewGuid());
        NoteAsrClaimDto oldClaim;
        await using (var db = NewDb(owner))
            oldClaim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "stale-node-lease"), CancellationToken.None);

        Guid newAttemptId;
        await using (var db = NewDb(owner))
        {
            var oldAttempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == oldAttemptId);
            await db.NoteAsrLeases.Where(x => x.Id == oldClaim.LeaseId).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            var taskId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            newAttemptId = Guid.NewGuid();
            db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
            {
                Id = newAttemptId, OwnerId = owner, TaskId = taskId, NoteId = oldAttempt.NoteId,
                VersionId = versionId, InputSha256 = oldAttempt.InputSha256,
                Route = NoteAsrRoute.Local, State = "Queued", Language = oldAttempt.Language,
                ExpectedSegments = oldAttempt.ExpectedSegments, LocalModelId = oldAttempt.LocalModelId,
                LocalModelRevision = oldAttempt.LocalModelRevision, ConfigRevision = oldAttempt.ConfigRevision,
                ConsentVersion = oldAttempt.ConsentVersion, CreatedAt = oldAttempt.CreatedAt.AddSeconds(1)
            });
            await db.SaveChangesAsync();
            await WriteTaskStateAsync(owner, taskId, versionId, oldAttempt.NoteId,
                oldAttempt.InputSha256, newAttemptId);
        }

        NoteAsrClaimDto next;
        await using (var db = NewDb(owner))
            next = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeA, "new-independent-attempt"), CancellationToken.None);
        Assert.Equal("claimed", next.Status);
        Assert.Equal(newAttemptId, next.Lease!.AttemptId);
        Assert.Equal(1L, next.Lease.FencingToken);

        await using var check = NewDb(owner);
        var oldRow = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == oldAttemptId);
        Assert.Equal("Unknown", oldRow.State);
        Assert.Equal("lease_expired", oldRow.LastErrorCode);
        Assert.Equal("Expired", await check.NoteAsrLeases.Where(x => x.Id == oldClaim.LeaseId)
            .Select(x => x.Status).SingleAsync());
        Assert.Equal("Leased", (await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == newAttemptId)).State);
        Assert.Equal("Active", await check.NoteAsrLeases.Where(x => x.AttemptId == newAttemptId)
            .Select(x => x.Status).SingleAsync());
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Default_npgsql_retry_strategy_supports_config_claim_renew_and_ack()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeId, Guid.NewGuid());
        await using var db = NewDb(owner, retryOnFailure: true);
        var service = NewService(db, owner);

        var config = await service.UpdateConfigAsync(new UpdateNoteAsrRouteConfigRequest(
            Guid.Empty, NoteAsrRoute.Local, "local-model", "r1", null, "consent-retry"),
            CancellationToken.None);
        Assert.NotEqual(Guid.Empty, config.Revision);
        var claim = await service.ClaimAsync(
            new ClaimNoteAsrTaskRequest(nodeId, "retry-strategy-smoke"), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(attemptId, claim.Lease!.AttemptId);
        var renewed = await service.RenewLeaseAsync(claim.LeaseId!.Value,
            new NoteAsrLeaseHeartbeatRequest(claim.LeaseId.Value, claim.Lease.LeaseToken,
                claim.Lease.FencingToken), CancellationToken.None);
        Assert.Equal(claim.Lease.FencingToken, renewed.FencingToken);
        var ack = await service.AcknowledgeAsync(attemptId, SegmentAck(claim, 1, "Succeeded"),
            CancellationToken.None);
        Assert.Equal("accepted", ack.Status);

        await using var check = NewDb(owner);
        Assert.Equal(1, await check.NoteAsrSegmentEvidence.CountAsync(x =>
            x.OwnerId == owner && x.AttemptId == attemptId && x.SegmentIndex == 1));
        Assert.Equal(1, await check.NoteAsrAttempts.Where(x => x.Id == attemptId)
            .Select(x => x.CompletedSegments).SingleAsync());
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Account_cloud_route_without_override_follows_changed_global_transcription_default()
    {
        await using var isolated = await IsolatedPostgresDatabase.CreateAsync();
        var storageRoot = Path.Combine(Path.GetTempPath(), "pim-asr516-tests-" + Guid.NewGuid().ToString("N"));
        var owner = Guid.NewGuid();
        var asrId = Guid.NewGuid();
        var multimodalId = Guid.NewGuid();
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = storageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        try
        {
            await using (var db = NewDbWithConnection(owner, isolated.ConnectionString))
            {
                await db.Users.AddAsync(NewUser(owner));
                db.AiModelProfiles.AddRange(
                    new AiModelProfileEntity
                    {
                        Id = asrId, Name = $"asr-{owner:N}", NormalizedName = $"asr-{owner:N}",
                        BaseUrl = "https://asr.example.invalid/v1/", Model = "mimo-v2.5-asr",
                        Enabled = true, Capabilities = AiModelCapabilityFlags.Transcription,
                        AsrPresetId = "mimo-asr", ApiKeySecret = "synthetic"
                    },
                    new AiModelProfileEntity
                    {
                        Id = multimodalId, Name = $"multimodal-{owner:N}",
                        NormalizedName = $"multimodal-{owner:N}",
                        BaseUrl = "https://multimodal.example.invalid/v1/", Model = "mimo-v2.6-flash",
                        Enabled = true, Capabilities = AiModelCapabilityFlags.Transcription,
                        AsrPresetId = MimoMultimodalPreset.PresetId, ApiKeySecret = "synthetic"
                    });
                await db.SaveChangesAsync();
                await UpsertRuntimeAsync(db, asrId);
                var initial = await NewService(db, owner, storageRoot: storageRoot).UpdateConfigAsync(
                    new UpdateNoteAsrRouteConfigRequest(Guid.Empty, NoteAsrRoute.CloudAsr,
                        "local-model", "r1", null, "consent-follow-global"), CancellationToken.None);
                Assert.Null(initial.CloudModelId);
                Assert.Equal(NoteAsrRoute.CloudAsr, initial.DefaultRoute);
                Assert.Equal<Guid?>(asrId, initial.EffectiveCloudModelId);
                Assert.Equal(NoteAsrRoute.CloudAsr, initial.EffectiveCloudRoute);

                await UpsertRuntimeAsync(db, multimodalId);
                var replanned = await NewService(db, owner, storageRoot: storageRoot).GetConfigAsync(CancellationToken.None);
                Assert.Null(replanned.CloudModelId);
                Assert.Equal(NoteAsrRoute.CloudMultimodal, replanned.DefaultRoute);
                Assert.Equal<Guid?>(multimodalId, replanned.EffectiveCloudModelId);
                Assert.Equal(NoteAsrRoute.CloudMultimodal, replanned.EffectiveCloudRoute);
                Assert.Equal<Guid?>(multimodalId, await db.AiModelRuntime.AsNoTracking()
                    .Select(x => x.TranscriptionModelId).SingleAsync());
            }

            await using (var db = NewDbWithConnection(owner, isolated.ConnectionString))
            {
                var presets = new AiAsrPresetRegistry([
                    new MimoAsrPreset(new UnusedChatClientFactory()),
                    new MimoMultimodalPreset(_ => new HttpClient())
                ]);
                var routing = NewService(db, owner, presets, storageRoot);
                var service = new NoteAsrService(tasks, materials, db, new FixedUser(owner), presets,
                    new ConfigurationBuilder().Build(), new PassthroughSecrets(), routing);
                var version = await materials.GetAsync(owner, material.VersionId, CancellationToken.None);
                var request = await service.BuildDefaultRequestForProcessingAsync(owner, version,
                    confirmed: true, CancellationToken.None);
                Assert.Equal(NoteAsrRoute.CloudMultimodal, request.Route?.Route);
                Assert.Equal<Guid?>(multimodalId, request.Consent?.ModelId);
            }
        }
        finally
        {
            if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true);
        }
    }

    [SkippableFact]
    public async Task Concurrent_route_config_update_has_exactly_one_winner()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        await using (var seed = NewDb(owner))
        {
            await seed.Database.EnsureCreatedAsync();
            await seed.Users.AddAsync(NewUser(owner));
            await seed.SaveChangesAsync();
        }
        NoteAsrRouteConfigDto initial;
        await using (var db = NewDb(owner))
            initial = await NewService(db, owner).UpdateConfigAsync(new UpdateNoteAsrRouteConfigRequest(
                Guid.Empty, NoteAsrRoute.Local, "local-model", "r1", null, "consent-1"), CancellationToken.None);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dbA = NewDb(owner);
        await using var dbB = NewDb(owner);
        var update = new UpdateNoteAsrRouteConfigRequest(initial.Revision, NoteAsrRoute.Local, "local-model", "r2", null, "consent-2");
        var one = Task.Run(async () => { await gate.Task; return await NewService(dbA, owner).UpdateConfigAsync(update, CancellationToken.None); });
        var two = Task.Run(async () => { await gate.Task; return await NewService(dbB, owner).UpdateConfigAsync(update, CancellationToken.None); });
        gate.SetResult();
        var outcomes = await Task.WhenAll(Capture(() => one), Capture(() => two));
        Assert.Equal(1, outcomes.Count(x => x is not null));
        Assert.Equal(1, outcomes.Count(x => x is DomainException { ErrorCode: 40901 }));
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Node_owned_by_another_account_cannot_claim()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var node = Guid.NewGuid();
        await SeedAsync(owner, node, Guid.NewGuid());
        await using var db = NewDb(other);
        await db.Database.EnsureCreatedAsync();
        await db.Users.AddAsync(NewUser(other));
        await db.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<DomainException>(() => NewService(db, other)
            .ClaimAsync(new ClaimNoteAsrTaskRequest(node, "cross-owner"), CancellationToken.None));
        Assert.Equal(40401, error.ErrorCode);
        await CleanupAsync(owner);
        await CleanupAsync(other);
    }

    [SkippableFact]
    public async Task Segment_content_sha_is_hash_of_returned_slice_not_whole_source()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var taskId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var sourceSha = NoteDerivedFixture.Digest(material.Content[5]);
        var inputSha = NoteMaterialManifestValidator.Hash(material.Request.InputJson);
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            await db.NoteAsrNodes.AddAsync(Node(owner, nodeId, "slice-node", DateTimeOffset.UtcNow));
            await db.NoteAsrAttempts.AddAsync(new NoteAsrAttemptEntity
            {
                Id = attemptId, OwnerId = owner, TaskId = taskId, NoteId = material.NoteId,
                VersionId = material.Request.VersionId, InputSha256 = inputSha, Route = NoteAsrRoute.Local,
                State = "Queued", Language = "zh", ExpectedSegments = 1, LocalModelId = "local-model",
                LocalModelRevision = "r1", ConfigRevision = Guid.NewGuid(), ConsentVersion = "consent-1"
            });
            await db.SaveChangesAsync();
        }
        await WriteTaskStateAsync(new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId,
                new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "local", "1", true), "zh"),
            Fingerprint = new string('e', 64), NoteId = material.NoteId, InputSha256 = inputSha,
            ManifestSha256 = NoteMaterialManifestValidator.Hash(material.Request.ManifestJson),
            AttemptId = attemptId,
            Steps =
            [
                new NoteAsrStep
                {
                    Index = 0, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = 1,
                    FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
                    Sha256 = sourceSha, SourceOffset = 0, RecordingOffset = 0, TimelineOffset = 0, Samples = 500,
                    Attempts = [new()]
                }
            ]
        });

        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "slice-hash"), CancellationToken.None);
        NoteAsrSegmentContent content;
        await using (var db = NewDb(owner))
            content = await NewService(db, owner).ReadSegmentInputAsync(claim.LeaseId!.Value, 0,
                claim.Lease!.LeaseToken, claim.Lease.FencingToken, CancellationToken.None);

        Assert.Equal(44 + 500 * 2, content.Bytes.Length);
        Assert.Equal(NoteDerivedFixture.Digest(content.Bytes), content.Sha256);
        Assert.Equal(sourceSha, content.SourceSha256);
        Assert.NotEqual(sourceSha, content.Sha256);
        Assert.Equal(owner, claim.Execution!.OwnerId);
        Assert.Equal(attemptId, content.AttemptId);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Stop_request_is_visible_on_renew_and_failure_ack_closes_the_lease()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeId, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "stop-claim"), CancellationToken.None);
        await using (var db = NewDb(owner))
            await NewService(db, owner).StopAttemptAsync(attemptId, CancellationToken.None);
        NoteAsrLeaseDto renewed;
        await using (var db = NewDb(owner))
            renewed = await NewService(db, owner).RenewLeaseAsync(claim.LeaseId!.Value,
                new NoteAsrLeaseHeartbeatRequest(claim.LeaseId.Value, claim.Lease!.LeaseToken,
                    claim.Lease.FencingToken), CancellationToken.None);
        Assert.True(renewed.StopRequested);

        await using (var db = NewDb(owner))
        {
            var ack = await NewService(db, owner).AcknowledgeAsync(attemptId,
                TerminalAck(claim, "fail", "Failed") with
                {
                    ErrorCode = "stop_requested",
                    ErrorMessage = "worker confirmed stop"
                }, CancellationToken.None);
            Assert.Equal("accepted", ack.Status);
        }
        await using var check = NewDb(owner);
        Assert.Equal("Failed", (await check.NoteAsrAttempts.AsNoTracking()
            .SingleAsync(x => x.Id == attemptId)).State);
        Assert.Equal("Failed", (await check.NoteAsrLeases.AsNoTracking()
            .SingleAsync(x => x.Id == claim.LeaseId)).Status);
        await CleanupAsync(owner);
    }

    [SkippableTheory]
    [InlineData("Succeeded")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task Task_stop_reads_back_terminal_attempt_when_cas_loses_to_completion(
        string terminalState)
    {
        await using var isolated = await IsolatedPostgresDatabase.CreateAsync();
        var storageRoot = Path.Combine(Path.GetTempPath(), "pim-asr516-tests-" + Guid.NewGuid().ToString("N"));
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        try
        {
            var attemptId = await SeedAsync(owner, nodeId, Guid.NewGuid(),
                isolated.ConnectionString, storageRoot, ensureCreated: false);
            Guid taskId;
            await using (var seedView = NewDbWithConnection(owner, isolated.ConnectionString))
                taskId = (await seedView.NoteAsrAttempts.AsNoTracking()
                    .SingleAsync(x => x.Id == attemptId)).TaskId;
            var terminalUpdatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

            // Hold an uncommitted terminal transition so the stop request reads the old row,
            // then blocks on its CAS until that terminal state becomes visible.
            await using var terminalConnection = new NpgsqlConnection(isolated.ConnectionString);
            await terminalConnection.OpenAsync();
            await using var terminalTransaction = await terminalConnection.BeginTransactionAsync();
            await using (var terminal = new NpgsqlCommand("""
                UPDATE note_asr_attempts
                SET state = @terminal_state, stop_requested = false, updated_at = @updated_at
                WHERE owner_id = @owner_id AND id = @attempt_id
                """, terminalConnection, terminalTransaction))
            {
                terminal.Parameters.AddWithValue("terminal_state", terminalState);
                terminal.Parameters.AddWithValue("updated_at", terminalUpdatedAt);
                terminal.Parameters.AddWithValue("owner_id", owner);
                terminal.Parameters.AddWithValue("attempt_id", attemptId);
                Assert.Equal(1, await terminal.ExecuteNonQueryAsync());
            }

            var interceptor = new BlockingAttemptStopInterceptor();
            var stop = Task.Run(async () =>
            {
                await using var db = NewDbWithConnection(owner, isolated.ConnectionString, interceptor);
                var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = storageRoot });
                return await NewNoteService(db, owner, new NoteMaterialUploadStore(options),
                    new NoteAsrTaskStore(options), storageRoot)
                    .StopAsync(taskId, CancellationToken.None);
            });
            try
            {
                await interceptor.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await terminalTransaction.CommitAsync();
                interceptor.Release.TrySetResult();
                var stopped = await stop;
                Assert.NotNull(stopped);
                Assert.True(stopped.StopRequested);
            }
            finally
            {
                interceptor.Release.TrySetResult();
            }

            await using var check = NewDbWithConnection(owner, isolated.ConnectionString);
            var attempt = await check.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == attemptId);
            Assert.Equal(terminalState, attempt.State);
            Assert.False(attempt.StopRequested);
            Assert.Equal(terminalUpdatedAt, attempt.UpdatedAt);
            Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.AttemptId == attemptId));
            Assert.Equal(0, await check.NoteAsrAckReceipts.CountAsync(x => x.AttemptId == attemptId));
            Assert.Equal(0, await check.NoteAsrSegmentEvidence.CountAsync(x => x.AttemptId == attemptId));
            Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        }
        finally
        {
            if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true);
        }
    }

    [SkippableFact]
    public async Task Exact_duplicate_ack_repairs_a_missing_task_projection()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var attemptId = await SeedAsync(owner, nodeId, Guid.NewGuid());
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "projection-claim"), CancellationToken.None);
        var ack = SegmentAck(claim, 0, "Succeeded");
        await using (var db = NewDb(owner))
            await NewService(db, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
            var tasks = new NoteAsrTaskStore(Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot }));
            await tasks.UpdateAsync(owner, attempt.TaskId, state =>
            {
                state.Steps[0].Current.Status = "Queued";
                state.Steps[0].Current.EvidenceId = null;
            }, CancellationToken.None);
            var repaired = await NewService(db, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None);
            Assert.True(repaired.Duplicate);
            var persisted = await tasks.ReadAsync(owner, attempt.TaskId, CancellationToken.None);
            Assert.Equal("Succeeded", persisted.Steps[0].Current.Status);
            Assert.NotNull(persisted.Steps[0].Current.EvidenceId);

            await tasks.WithLockAsync(owner, async lockedCt =>
            {
                var state = await tasks.ReadAsync(owner, attempt.TaskId, lockedCt);
                state.Steps[0].Attempts.Add(new NoteAsrAttempt { Status = "Queued" });
                state.Steps[0].ExecutionEpoch = Guid.NewGuid();
                await tasks.SaveCheckpointLockedAsync(state, lockedCt);
                return true;
            }, CancellationToken.None);

            var staleReplay = await NewService(db, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None);
            Assert.True(staleReplay.Duplicate);
            var afterRetry = await tasks.ReadAsync(owner, attempt.TaskId, CancellationToken.None);
            Assert.Equal("Queued", afterRetry.Steps[0].Current.Status);
            Assert.Null(afterRetry.Steps[0].Current.EvidenceId);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Get_repairs_committed_ack_after_projection_failure_without_replaying_ack()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var taskId = Guid.NewGuid();
        var inputSha = NoteMaterialManifestValidator.Hash(material.Request.InputJson);
        var sourceSha = NoteDerivedFixture.Digest(material.Content[5]);
        var attemptId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            await db.NoteAsrNodes.AddAsync(Node(owner, nodeId, "repair-node", now));
            await db.NoteAsrAttempts.AddAsync(new NoteAsrAttemptEntity
            {
                Id = attemptId, OwnerId = owner, TaskId = taskId, NoteId = material.NoteId,
                VersionId = material.Request.VersionId, InputSha256 = inputSha, Route = NoteAsrRoute.Local,
                State = "Queued", Language = "zh", ExpectedSegments = 1, LocalModelId = "local-model",
                LocalModelRevision = "r1", ConfigRevision = Guid.NewGuid(), ConsentVersion = "consent-1",
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }
        await WriteTaskStateAsync(new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId,
                new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "local", "1", true), "zh"),
            Fingerprint = new string('f', 64), NoteId = material.NoteId, InputSha256 = inputSha,
            ManifestSha256 = NoteMaterialManifestValidator.Hash(material.Request.ManifestJson),
            AttemptId = attemptId, Route = NoteAsrRoute.Local, ExecutionMode = NoteAsrExecutionMode.Realtime,
            Steps =
            [
                new NoteAsrStep
                {
                    Index = 0, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = 1,
                    FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
                    Sha256 = sourceSha, SourceOffset = 0, RecordingOffset = 0, TimelineOffset = 0, Samples = 500,
                    Attempts = [new()]
                }
            ]
        });
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "repair-claim"), CancellationToken.None);
        var ack = SegmentAck(claim, 0, "Succeeded");
        await using (var db = NewDb(owner))
            await NewService(db, owner).AcknowledgeAsync(attemptId, ack, CancellationToken.None);

        // Simulate the durable ACK succeeding and only the later writable JSON projection being lost.
        WriteRawTask(taskId, new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId,
                new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "local", "1", true), "zh"),
            Fingerprint = new string('f', 64), NoteId = material.NoteId, InputSha256 = inputSha,
            ManifestSha256 = NoteMaterialManifestValidator.Hash(material.Request.ManifestJson),
            AttemptId = attemptId, Route = NoteAsrRoute.Local, ExecutionMode = NoteAsrExecutionMode.Realtime,
            Steps =
            [
                new NoteAsrStep
                {
                    Index = 0, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = 1,
                    FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
                    Sha256 = sourceSha, SourceOffset = 0, RecordingOffset = 0, TimelineOffset = 0, Samples = 500,
                    Attempts = [new()]
                }
            ]
        });
        await using (var db = NewDb(owner))
        {
            var service = new NoteAsrService(tasks, materials, db, new FixedUser(owner),
                new AiAsrPresetRegistry(Array.Empty<IAiAsrPreset>()), new ConfigurationBuilder().Build(),
                new PassthroughSecrets(), NewService(db, owner));
            var repaired = await service.GetAsync(taskId, CancellationToken.None);
            Assert.Equal(1, repaired.CompletedSegments);
            await using var check = NewDb(owner);
            var receipt = await check.NoteAsrAckReceipts.AsNoTracking()
                .SingleAsync(x => x.OwnerId == owner && x.AttemptId == attemptId && x.Kind == "segment");
            var evidence = await check.NoteAsrSegmentEvidence.AsNoTracking()
                .SingleAsync(x => x.OwnerId == owner && x.AttemptId == attemptId);
            var view = await service.SegmentsAsync(taskId, 0, 20, CancellationToken.None);
            var segment = Assert.Single(view.Items);
            Assert.Equal("Succeeded", segment.Status);
            Assert.Equal("synthetic transcript 0", segment.Transcript);
            Assert.Equal(receipt.ResultText, segment.Transcript);
            Assert.Equal(evidence.Id, segment.EvidenceId);
            Assert.Equal(1, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner &&
                x.AttemptId == attemptId && x.Kind == "segment"));
            Assert.Equal(1, await check.NoteAsrSegmentEvidence.CountAsync(x => x.OwnerId == owner &&
                x.AttemptId == attemptId));
            Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Public_attempt_creation_binds_existing_task_version_count_and_language()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var taskId = Guid.NewGuid();
        var inputSha = NoteMaterialManifestValidator.Hash(material.Request.InputJson);
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            await db.SaveChangesAsync();
        }
        var config = await UpdateLocalConfigAsync(owner, "local-model", "r1");
        await WriteTaskStateAsync(new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId,
                new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "local", "1", true), "zh"),
            Fingerprint = new string('f', 64), NoteId = material.NoteId, InputSha256 = inputSha,
            ManifestSha256 = NoteMaterialManifestValidator.Hash(material.Request.ManifestJson),
            Steps =
            [
                new NoteAsrStep
                {
                    Index = 0, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = 1,
                    FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
                    Sha256 = NoteDerivedFixture.Digest(material.Content[5]), SourceOffset = 0,
                    RecordingOffset = 0, TimelineOffset = 0, Samples = 500
                }
            ]
        });
        var consent = new NoteAsrRouteConsent(NoteAsrRoute.Local, config.Revision, config.ConsentVersion, true);
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner);
            await Assert.ThrowsAsync<DomainException>(() => service.CreateAttemptAsync(
                Guid.NewGuid(), material.Request.VersionId, 1, "zh", consent, CancellationToken.None));
            await Assert.ThrowsAsync<DomainException>(() => service.CreateAttemptAsync(
                taskId, material.Request.VersionId, 2, "zh", consent, CancellationToken.None));
            await Assert.ThrowsAsync<DomainException>(() => service.CreateAttemptAsync(
                taskId, material.Request.VersionId, 1, "en", consent, CancellationToken.None));
            var created = await service.CreateAttemptAsync(
                taskId, material.Request.VersionId, 1, "zh", consent, CancellationToken.None);
            Assert.Equal(material.NoteId, created.NoteId);
            Assert.Equal(inputSha, created.InputSha256);
            Assert.Equal(NoteAsrRoute.Local, created.Route);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Local_task_override_needs_no_cloud_consent_profile_or_runtime_and_cloud_consent_is_rejected()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        // The premise is "no cloud profile/runtime/key at all", which cannot hold on the shared
        // CI database where other Notes suites keep a global runtime row. Use a fresh database.
        await using var isolated = await IsolatedPostgresDatabase.CreateAsync();
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        await using (var db = NewDbWithConnection(owner, isolated.ConnectionString))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            await db.SaveChangesAsync();
        }
        // Give the account an invalid cloud default and no profile/runtime/key at all: an explicit
        // local override must still work from local model configuration alone.
        var configRevision = Guid.NewGuid();
        await using (var db = NewDbWithConnection(owner, isolated.ConnectionString))
        {
            db.NoteAsrRouteConfigs.Add(new NoteAsrRouteConfigEntity
            {
                OwnerId = owner, Revision = configRevision, DefaultRoute = NoteAsrRoute.CloudAsr,
                LocalModelId = "local-model", LocalModelRevision = "r1",
                CloudModelId = Guid.NewGuid(), ConsentVersion = "consent-local"
            });
            await db.SaveChangesAsync();
        }
        var taskId = Guid.NewGuid();
        var request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId, null, "zh",
            new NoteAsrRouteConsent(NoteAsrRoute.Local, configRevision, "consent-local", true));
        NoteAsrTaskDto started;
        await using (var db = NewDbWithConnection(owner, isolated.ConnectionString))
        {
            var service = new NoteAsrService(tasks, materials, db, new FixedUser(owner),
                new AiAsrPresetRegistry(Array.Empty<IAiAsrPreset>()), new ConfigurationBuilder().Build(),
                new PassthroughSecrets(), NewService(db, owner));
            started = await service.StartAsync(request, CancellationToken.None);
            Assert.Equal(NoteAsrRoute.Local, started.Route);
            Assert.Null(started.Destination);
            Assert.NotNull(started.AttemptId);
            var read = await service.GetAsync(taskId, CancellationToken.None);
            Assert.Null(read.Destination);
            Assert.Equal(started.AttemptId, read.AttemptId);
            Assert.Equal("Queued", read.Phase);
            var state = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == state.AttemptId);
            Assert.Equal("local-model", attempt.LocalModelId);
            Assert.Null(attempt.ModelId);
            Assert.Equal(0, await db.AiModelRuntime.CountAsync(x => x.Enabled));
            var duplicate = await service.StartAsync(request, CancellationToken.None);
            Assert.Equal(started.AttemptId, duplicate.AttemptId);
            var error = await Assert.ThrowsAsync<DomainException>(() => service.RetryAsync(taskId,
                new RetryNoteAsrRequest(Guid.NewGuid(), owner, read.Revision, [0],
                    new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "https://example.invalid/v1/chat/completions",
                        "mimo-asr", "1", true), true), CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
            // A real local resume needs no cloud consent, no cloud profile and no runtime key.
            var resumed = await service.RetryAsync(taskId,
                new RetryNoteAsrRequest(Guid.NewGuid(), owner, read.Revision, [0], null, false), CancellationToken.None);
            Assert.Equal(NoteAsrRoute.Local, resumed.Route);
            Assert.Null(resumed.Destination);
            var resumedState = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            Assert.Single(resumedState.Retries);
            Assert.Equal(0, await db.AiModelRuntime.CountAsync(x => x.Enabled));
            // A rejected resume must not mutate the task file at all.
            await db.NoteAsrAttempts.Where(x => x.Id == resumedState.AttemptId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "Succeeded"));
            var beforeReject = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            var attemptBeforeReject = await db.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == resumedState.AttemptId);
            var rejected = await Assert.ThrowsAsync<DomainException>(() => service.RetryAsync(taskId,
                new RetryNoteAsrRequest(Guid.NewGuid(), owner, beforeReject.Revision, [0], null, false),
                CancellationToken.None));
            Assert.Equal(40901, rejected.ErrorCode);
            var attemptAfterReject = await db.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == resumedState.AttemptId);
            Assert.Equal("Succeeded", attemptAfterReject.State);
            Assert.Equal(attemptBeforeReject.FencingToken, attemptAfterReject.FencingToken);
            Assert.Equal(attemptBeforeReject.StopRequested, attemptAfterReject.StopRequested);
            Assert.Equal(attemptBeforeReject.UpdatedAt, attemptAfterReject.UpdatedAt);
            var afterReject = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            Assert.Equal(beforeReject.Revision, afterReject.Revision);
            Assert.Equal(beforeReject.Retries.Count, afterReject.Retries.Count);
            Assert.Equal(beforeReject.Steps[0].Current.Status, afterReject.Steps[0].Current.Status);
            Assert.Equal(beforeReject.Steps[0].Attempts.Count, afterReject.Steps[0].Attempts.Count);
        }
        await CleanupAsync(owner, isolated.ConnectionString);
    }

    [SkippableFact]
    public async Task Explicit_cloud_profile_is_frozen_from_task_consent_not_global_default()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var preset = new MimoAsrPreset(new UnusedChatClientFactory());
        var registry = new AiAsrPresetRegistry([preset]);
        var selectedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        Guid selectedRevision;
        string selectedEndpoint;
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            db.AiModelProfiles.AddRange(
                new AiModelProfileEntity
                {
                    Id = selectedId, Name = $"selected-{owner:N}", NormalizedName = $"selected-{owner:N}",
                    BaseUrl = "https://selected.example.invalid/v1/", Model = "mimo-v2.5-asr", Enabled = true,
                    Capabilities = (int)AiModelCapabilityFlags.Transcription, AsrPresetId = "mimo-asr",
                    AsrPrompt = "Selected prompt {{language}}", ApiKeySecret = "synthetic"
                },
                new AiModelProfileEntity
                {
                    Id = otherId, Name = $"default-{owner:N}", NormalizedName = $"default-{owner:N}",
                    BaseUrl = "https://default.example.invalid/v1/", Model = "mimo-v2.5-asr", Enabled = true,
                    Capabilities = (int)AiModelCapabilityFlags.Transcription, AsrPresetId = "mimo-asr",
                    AsrPrompt = "Default prompt {{language}}", ApiKeySecret = "synthetic"
                });
            await db.SaveChangesAsync();
            db.NoteAsrRouteConfigs.Add(new NoteAsrRouteConfigEntity
            {
                OwnerId = owner, Revision = Guid.NewGuid(), DefaultRoute = NoteAsrRoute.CloudAsr,
                LocalModelId = "local-model", LocalModelRevision = "r1", CloudModelId = otherId,
                ConsentVersion = "consent-cloud"
            });
            await db.SaveChangesAsync();
            var selected = await db.AiModelProfiles.AsNoTracking().SingleAsync(x => x.Id == selectedId);
            selectedRevision = selected.Revision;
            selectedEndpoint = new Uri(new Uri(selected.BaseUrl), "chat/completions").AbsoluteUri;
        }
        var taskId = Guid.NewGuid();
        await WriteTaskStateAsync(new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId,
                new AiAsrDestinationConsent(selectedId, selectedRevision, selectedEndpoint,
                    "mimo-asr", "1", true), "zh"),
            Fingerprint = new string('f', 64), NoteId = material.NoteId,
            InputSha256 = NoteMaterialManifestValidator.Hash(material.Request.InputJson),
            ManifestSha256 = NoteMaterialManifestValidator.Hash(material.Request.ManifestJson),
            Steps =
            [
                new NoteAsrStep
                {
                    Index = 0, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = 1,
                    FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
                    Sha256 = NoteDerivedFixture.Digest(material.Content[5]), SourceOffset = 0,
                    RecordingOffset = 0, TimelineOffset = 0, Samples = 500, Attempts = [new()]
                }
            ]
        });
        await using (var db = NewDb(owner))
        {
            var config = await db.NoteAsrRouteConfigs.AsNoTracking().SingleAsync(x => x.OwnerId == owner);
            var consent = new NoteAsrRouteConsent(NoteAsrRoute.CloudAsr, config.Revision, config.ConsentVersion, true);
            var created = await NewService(db, owner, registry).CreateAttemptAsync(
                taskId, material.Request.VersionId, 1, "zh", consent, CancellationToken.None);
            Assert.Equal(selectedId, created.ModelId);
            Assert.Equal(selectedRevision, created.ModelRevision);
            Assert.False(string.IsNullOrWhiteSpace(created.PromptRevision));
            Assert.StartsWith("https://selected.example.invalid/", created.Endpoint);
        }
        await using (var db = NewDb(owner))
        {
            db.AiModelProfiles.Single(x => x.Id == selectedId).Revision = Guid.NewGuid();
            db.AiModelProfiles.Single(x => x.Id == selectedId).AsrPrompt = "Changed prompt {{language}}";
            await db.SaveChangesAsync();
            var existing = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.OwnerId == owner &&
                x.TaskId == taskId);
            Assert.StartsWith("Selected prompt", existing.PromptTemplate);
            Assert.StartsWith("https://selected.example.invalid/", existing.Endpoint);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Cloud_route_without_consent_is_rejected_with_domain_error_not_null_reference()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            db.NoteAsrRouteConfigs.Add(new NoteAsrRouteConfigEntity
            {
                OwnerId = owner, Revision = Guid.NewGuid(), DefaultRoute = NoteAsrRoute.CloudAsr,
                LocalModelId = "local-model", LocalModelRevision = "r1",
                CloudModelId = Guid.NewGuid(), ConsentVersion = "consent-cloud"
            });
            await db.SaveChangesAsync();
        }
        var taskId = Guid.NewGuid();
        await using (var db = NewDb(owner))
        {
            var service = new NoteAsrService(tasks, materials, db, new FixedUser(owner),
                new AiAsrPresetRegistry(Array.Empty<IAiAsrPreset>()), new ConfigurationBuilder().Build(),
                new PassthroughSecrets(), NewService(db, owner));
            var request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId, null, "zh");
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                service.StartAsync(request, CancellationToken.None));
            Assert.Equal(40001, error.ErrorCode);
            Assert.Equal(0, await db.NoteAsrAttempts.CountAsync(x => x.OwnerId == owner));
        }
        await Assert.ThrowsAsync<DomainException>(async () =>
            await tasks.ReadAsync(owner, taskId, CancellationToken.None));
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Wrong_model_first_row_does_not_starve_later_compatible_task()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var wrongAttemptId = await SeedAsync(owner, nodeId, Guid.NewGuid());
        Guid compatibleAttemptId;
        Guid compatibleTaskId;
        await using (var db = NewDb(owner))
        {
            var wrong = await db.NoteAsrAttempts.SingleAsync(x => x.Id == wrongAttemptId);
            wrong.LocalModelId = "other-model";
            compatibleAttemptId = Guid.NewGuid();
            compatibleTaskId = Guid.NewGuid();
            var compatibleVersionId = Guid.NewGuid();
            db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
            {
                Id = compatibleAttemptId, OwnerId = owner, TaskId = compatibleTaskId, NoteId = wrong.NoteId,
                VersionId = compatibleVersionId, InputSha256 = wrong.InputSha256, Route = NoteAsrRoute.Local,
                State = "Queued", Language = "zh", ExpectedSegments = wrong.ExpectedSegments,
                LocalModelId = "local-model", LocalModelRevision = "r1", ConfigRevision = wrong.ConfigRevision,
                ConsentVersion = wrong.ConsentVersion, CreatedAt = wrong.CreatedAt.AddSeconds(1)
            });
            await db.SaveChangesAsync();
            await WriteTaskStateAsync(owner, compatibleTaskId, compatibleVersionId, wrong.NoteId,
                wrong.InputSha256, compatibleAttemptId);
        }
        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "compatible-model"), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(compatibleAttemptId, claim.Lease!.AttemptId);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Poisoned_first_attempt_is_quarantined_without_lease_and_does_not_starve_the_queue()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var poisonedId = await SeedAsync(owner, nodeId, Guid.NewGuid());
        Guid compatibleId;
        Guid compatibleTaskId;
        await using (var db = NewDb(owner))
        {
            var poisoned = await db.NoteAsrAttempts.SingleAsync(x => x.Id == poisonedId);
            // The poisoned attempt has no matching task snapshot on disk and must be quarantined
            // inside the claim transaction before the compatible attempt is considered.
            File.Delete(Path.Combine(StorageRoot, "asr-tasks", owner.ToString("D"),
                poisoned.TaskId.ToString("D") + ".json"));
            compatibleId = Guid.NewGuid();
            compatibleTaskId = Guid.NewGuid();
            var compatibleVersionId = Guid.NewGuid();
            db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
            {
                Id = compatibleId, OwnerId = owner, TaskId = compatibleTaskId, NoteId = poisoned.NoteId,
                VersionId = compatibleVersionId, InputSha256 = poisoned.InputSha256, Route = NoteAsrRoute.Local,
                State = "Queued", Language = "zh", ExpectedSegments = poisoned.ExpectedSegments,
                LocalModelId = "local-model", LocalModelRevision = "r1", ConfigRevision = poisoned.ConfigRevision,
                ConsentVersion = poisoned.ConsentVersion, CreatedAt = poisoned.CreatedAt.AddSeconds(1)
            });
            await db.SaveChangesAsync();
            await WriteTaskStateAsync(owner, compatibleTaskId, compatibleVersionId, poisoned.NoteId,
                poisoned.InputSha256, compatibleId);
        }

        NoteAsrClaimDto claim;
        await using (var db = NewDb(owner))
            claim = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "poison-claim"), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(compatibleId, claim.Lease!.AttemptId);
        await using var check = NewDb(owner);
        var poisonedRow = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == poisonedId);
        Assert.Equal("Failed", poisonedRow.State);
        Assert.Equal("task_binding_missing", poisonedRow.LastErrorCode);
        Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.AttemptId == poisonedId));
        Assert.Equal(0, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner &&
            x.AttemptId == poisonedId));
        await CleanupAsync(owner);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_committed_retry_replay_converges_only_when_no_new_stop_is_durable(bool stopLanded)
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var taskId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var retryId = Guid.NewGuid();
        var inputSha = NoteMaterialManifestValidator.Hash(material.Request.InputJson);
        var attemptUpdatedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        await using (var db = NewDb(owner))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Users.AddAsync(NewUser(owner));
            db.NoteAsrNodes.Add(Node(owner, nodeId, "node-a", DateTimeOffset.UtcNow));
            db.NoteAsrAttempts.Add(new NoteAsrAttemptEntity
            {
                Id = attemptId, OwnerId = owner, TaskId = taskId, NoteId = material.NoteId,
                VersionId = material.Request.VersionId, InputSha256 = inputSha,
                Route = NoteAsrRoute.Local, State = "Failed",
                StopRequested = stopLanded, Language = "zh", ExpectedSegments = 3,
                LocalModelId = "local-model", LocalModelRevision = "r1",
                ConfigRevision = Guid.NewGuid(), ConsentVersion = "consent-local",
                CreatedAt = attemptUpdatedAt.AddMinutes(-1), UpdatedAt = attemptUpdatedAt
            });
            await db.SaveChangesAsync();
        }
        var state = new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, material.Request.VersionId, null, "zh"),
            Fingerprint = new string('e', 64), NoteId = material.NoteId, InputSha256 = inputSha,
            ManifestSha256 = NoteMaterialManifestValidator.Hash(material.Request.ManifestJson),
            AttemptId = attemptId, Route = NoteAsrRoute.Local,
            RouteConfigRevision = Guid.NewGuid(), RouteConsentVersion = "consent-local",
            StopRequested = stopLanded,
            Steps = Enumerable.Range(0, 3).Select(i => new NoteAsrStep
            {
                Index = i, RecordingId = material.RecordingId, RecordingSegment = 1, ChunkIndex = i,
                FileIndex = 5, Path = $"recordings/{material.RecordingId:D}/s0001-c{i:D6}.wav",
                Sha256 = NoteDerivedFixture.Digest(material.Content[5]), SourceOffset = 0,
                RecordingOffset = i, TimelineOffset = i, Samples = 1_000, Attempts = [new()]
            }).ToList()
        };
        var retry = new RetryNoteAsrRequest(retryId, owner, state.Revision, [1, 2], null, false);
        var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(
            retry, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        state.Retries[retryId] = fingerprint;
        state.RetryIntents[retryId] = new NoteAsrRetryIntent
        {
            Fingerprint = fingerprint, AttemptId = attemptId, TaskId = taskId,
            VersionId = material.Request.VersionId, InputSha256 = inputSha,
            Route = NoteAsrRoute.Local, AttemptState = "Failed",
            AttemptStopRequested = stopLanded, FencingToken = 0,
            AttemptUpdatedAt = attemptUpdatedAt
        };
        await WriteTaskStateAsync(state);

        await using (var db = NewDb(owner))
        {
            var service = NewNoteService(db, owner, materials, tasks);
            var replay = await service.RetryAsync(taskId, retry, CancellationToken.None);
            Assert.Equal(stopLanded, replay.StopRequested);
        }
        await using (var db = NewDb(owner))
        {
            var claimed = await NewService(db, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "retry-after-file-commit"), CancellationToken.None);
            Assert.Equal(stopLanded ? "empty" : "claimed", claimed.Status);
        }
        await using (var check = NewDb(owner))
        {
            var row = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == attemptId);
            var after = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
            if (stopLanded)
            {
                Assert.True(after.StopRequested);
                Assert.True(row.StopRequested);
                Assert.Equal("Failed", row.State);
                Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.AttemptId == attemptId));
            }
            else
            {
                Assert.False(after.StopRequested);
                Assert.False(row.StopRequested);
                Assert.Equal("Leased", row.State);
                Assert.Equal(1, await check.NoteAsrLeases.CountAsync(x =>
                    x.AttemptId == attemptId && x.Status == "Active"));
            }
        }
        await CleanupAsync(owner);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_attempt_rejects_non_canonical_duplicate_without_writing(bool hasExistingAttempt)
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var version = await materials.GetAsync(owner, material.Request.VersionId, CancellationToken.None);
        var steps = NoteAsrPlan.Build(version);
        var inputSha = NoteMaterialManifestValidator.Hash(version.InputJson);
        var revision = Guid.NewGuid();
        await SeedActiveOwnerAsync(owner, revision, "consent-local");

        var canonicalTaskId = Guid.NewGuid();
        var duplicateTaskId = Guid.NewGuid();
        var canonical = NewTaskState(owner, canonicalTaskId, material.NoteId,
            material.Request.VersionId, inputSha, CloneSteps(steps), DateTimeOffset.UtcNow.AddMinutes(-2),
            route: NoteAsrRoute.Local, routeRevision: revision, routeConsent: "consent-local");
        var duplicateAttemptId = Guid.NewGuid();
        var duplicate = NewTaskState(owner, duplicateTaskId, material.NoteId,
            material.Request.VersionId, inputSha, CloneSteps(steps), DateTimeOffset.UtcNow.AddMinutes(-1),
            attemptId: hasExistingAttempt ? duplicateAttemptId : null,
            route: NoteAsrRoute.Local, routeRevision: revision, routeConsent: "consent-local");
        await WriteTaskStateAsync(canonical);
        await WriteTaskStateAsync(duplicate);
        await WriteChainAsync(owner, material.Request.VersionId, canonicalTaskId);

        if (hasExistingAttempt)
        {
            await using var seed = NewDb(owner);
            seed.NoteAsrAttempts.Add(LocalAttempt(owner, duplicateAttemptId, duplicateTaskId,
                material.NoteId, material.Request.VersionId, inputSha, steps.Count));
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(owner);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            NewService(db, owner).CreateAttemptAsync(duplicateTaskId, material.Request.VersionId,
                steps.Count, "zh", new NoteAsrRouteConsent(NoteAsrRoute.Local, revision,
                    "consent-local", true, NoteAsrExecutionMode.Realtime), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);

        await using var check = NewDb(owner);
        Assert.Equal(hasExistingAttempt ? 1 : 0, await check.NoteAsrAttempts.CountAsync(x =>
            x.OwnerId == owner && x.TaskId == duplicateTaskId));
        Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        var after = await tasks.ReadAsync(owner, duplicateTaskId, CancellationToken.None);
        Assert.Equal(duplicate.Revision, after.Revision);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Create_attempt_rejects_stale_route_consent_version_without_writing()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var version = await materials.GetAsync(owner, material.Request.VersionId, CancellationToken.None);
        var steps = NoteAsrPlan.Build(version);
        var inputSha = NoteMaterialManifestValidator.Hash(version.InputJson);
        var revision = Guid.NewGuid();
        await SeedActiveOwnerAsync(owner, revision, "consent-local-v1");
        var taskId = Guid.NewGuid();
        var state = NewTaskState(owner, taskId, material.NoteId, material.Request.VersionId,
            inputSha, CloneSteps(steps), route: NoteAsrRoute.Local, routeRevision: revision,
            routeConsent: "consent-local-v1");
        await WriteTaskStateAsync(state);
        await WriteChainAsync(owner, material.Request.VersionId, taskId);

        await using (var db = NewDb(owner))
        {
            var config = await db.NoteAsrRouteConfigs.SingleAsync(x => x.OwnerId == owner);
            config.ConsentVersion = "consent-local-v2";
            await db.SaveChangesAsync();
        }

        await using var serviceDb = NewDb(owner);
        var staleConsent = await Assert.ThrowsAsync<DomainException>(() =>
            NewService(serviceDb, owner).CreateAttemptAsync(taskId, material.Request.VersionId,
                steps.Count, "zh", new NoteAsrRouteConsent(NoteAsrRoute.Local, revision,
                    "consent-local-v1", true, NoteAsrExecutionMode.Realtime), CancellationToken.None));
        Assert.Equal(40901, staleConsent.ErrorCode);
        // The task itself froze consent-local-v1. Supplying the new route consent must not let the
        // old task start under a newer route policy.
        await using var newerServiceDb = NewDb(owner);
        var newerConsent = await Assert.ThrowsAsync<DomainException>(() =>
            NewService(newerServiceDb, owner).CreateAttemptAsync(taskId, material.Request.VersionId,
                steps.Count, "zh", new NoteAsrRouteConsent(NoteAsrRoute.Local, revision,
                    "consent-local-v2", true, NoteAsrExecutionMode.Realtime), CancellationToken.None));
        Assert.Equal(40901, newerConsent.ErrorCode);
        await using var check = NewDb(owner);
        Assert.Equal(0, await check.NoteAsrAttempts.CountAsync(x =>
            x.OwnerId == owner && x.TaskId == taskId));
        Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        Assert.Equal(state.Revision,
            (await tasks.ReadAsync(owner, taskId, CancellationToken.None)).Revision);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Renew_rejects_predeployment_non_canonical_lease_and_revokes_attempt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var seeded = await SeedNonCanonicalLocalLeaseAsync(owner, nodeId);

        await using (var db = NewDb(owner))
        {
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                NewService(db, owner).RenewLeaseAsync(seeded.LeaseId,
                    new NoteAsrLeaseHeartbeatRequest(seeded.LeaseId, seeded.LeaseToken,
                        seeded.FencingToken), CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
        }

        await AssertNonCanonicalRevokedAsync(owner, seeded);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Segment_read_rejects_predeployment_non_canonical_lease_without_audio()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var seeded = await SeedNonCanonicalLocalLeaseAsync(owner, nodeId);

        await using (var db = NewDb(owner))
        {
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                NewService(db, owner).ReadSegmentInputAsync(seeded.LeaseId, 0,
                    seeded.LeaseToken, seeded.FencingToken, CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
        }

        await AssertNonCanonicalRevokedAsync(owner, seeded);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Ack_rejects_predeployment_non_canonical_lease_without_writing_receipt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var seeded = await SeedNonCanonicalLocalLeaseAsync(owner, nodeId);
        var request = new NoteAsrAckRequest(seeded.LeaseId, seeded.LeaseToken,
            seeded.FencingToken, "segment", "Succeeded", 0, "provider-noncanonical", null,
            null, "synthetic transcript");

        await using (var db = NewDb(owner))
        {
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                NewService(db, owner).AcknowledgeAsync(seeded.AttemptId, request,
                    CancellationToken.None));
            Assert.Equal(40901, error.ErrorCode);
        }

        await AssertNonCanonicalRevokedAsync(owner, seeded);
        await using (var check = NewDb(owner))
        {
            Assert.Equal(0, await check.NoteAsrAckReceipts.CountAsync(x =>
                x.OwnerId == owner && x.AttemptId == seeded.AttemptId));
            Assert.Equal(0, await check.NoteAsrSegmentEvidence.CountAsync(x =>
                x.OwnerId == owner && x.AttemptId == seeded.AttemptId));
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Dispatch_revokes_predeployment_non_canonical_lease_without_enqueuing_duplicate_job()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var storageRoot = Path.Combine(StorageRoot, "dispatch-" + owner.ToString("N"));
        await CleanupAsync(owner);
        var seeded = await SeedNonCanonicalLocalLeaseAsync(owner, nodeId, storageRoot);

        await using (var db = NewDb(owner))
        {
            var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = storageRoot });
            var materials = new NoteMaterialUploadStore(options);
            var tasks = new NoteAsrTaskStore(options);
            var jobs = new RecordingJobs();
            var service = NewNoteService(db, owner, materials, tasks, storageRoot);
            var dispatch = new NoteAsrDispatchJob(tasks, service, materials, jobs,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NoteAsrDispatchJob>.Instance);
            await dispatch.RunAsync(CancellationToken.None);
            Assert.DoesNotContain(jobs.Items, item =>
                item.Type == typeof(NoteAsrJob) &&
                item.Args.Count >= 2 &&
                Equals(item.Args[0], owner) &&
                Equals(item.Args[1], seeded.TaskId));
        }

        await AssertNonCanonicalRevokedAsync(owner, seeded, storageRoot);
        await CleanupAsync(owner);
        if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true);
    }

    [SkippableFact]
    public async Task Job_revokes_predeployment_non_canonical_local_lease_before_execution()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        var seeded = await SeedNonCanonicalLocalLeaseAsync(owner, nodeId);

        await using (var db = NewDb(owner))
        {
            var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
            var materials = new NoteMaterialUploadStore(options);
            var tasks = new NoteAsrTaskStore(options);
            // The provider must never be reached; a null call service proves the job exits first.
            var job = new NoteAsrJob(tasks, materials, db, null!);
            await job.RunAsync(owner, seeded.TaskId, CancellationToken.None);
        }

        await AssertNonCanonicalRevokedAsync(owner, seeded);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Claim_rejects_non_canonical_duplicate_before_creating_lease()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        await SeedActiveOwnerAsync(owner);
        await using (var db = NewDb(owner))
        {
            db.NoteAsrNodes.Add(Node(owner, nodeId, "node-a", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var inputSha = new string('a', 64);
        var steps = SyntheticSteps();
        var canonicalTaskId = Guid.NewGuid();
        var duplicateTaskId = Guid.NewGuid();
        var duplicateAttemptId = Guid.NewGuid();
        var canonical = NewTaskState(owner, canonicalTaskId, noteId, versionId, inputSha,
            CloneSteps(steps), DateTimeOffset.UtcNow.AddMinutes(-2), route: NoteAsrRoute.Local,
            routeRevision: Guid.NewGuid(), routeConsent: "consent-local");
        var duplicate = NewTaskState(owner, duplicateTaskId, noteId, versionId, inputSha,
            CloneSteps(steps), DateTimeOffset.UtcNow.AddMinutes(-1), attemptId: duplicateAttemptId,
            route: NoteAsrRoute.Local, routeRevision: Guid.NewGuid(), routeConsent: "consent-local");
        await WriteTaskStateAsync(canonical);
        await WriteTaskStateAsync(duplicate);
        await WriteChainAsync(owner, versionId, canonicalTaskId);
        await using (var db = NewDb(owner))
        {
            db.NoteAsrAttempts.Add(LocalAttempt(owner, duplicateAttemptId, duplicateTaskId,
                noteId, versionId, inputSha, steps.Count));
            await db.SaveChangesAsync();
        }

        await using var serviceDb = NewDb(owner);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            NewService(serviceDb, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "duplicate-claim"), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        await using var check = NewDb(owner);
        Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.NoteAsrAckReceipts.CountAsync(x =>
            x.OwnerId == owner && x.AttemptId == duplicateAttemptId));
        Assert.Equal(0, await check.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        var attempt = await check.NoteAsrAttempts.AsNoTracking()
            .SingleAsync(x => x.Id == duplicateAttemptId);
        Assert.Equal("Queued", attempt.State);
        Assert.Equal(0L, attempt.FencingToken);
        var taskStore = new NoteAsrTaskStore(Options.Create(
            new NoteMaterialUploadOptions { StorageRoot = StorageRoot }));
        Assert.Equal(duplicate.Revision,
            (await taskStore.ReadAsync(owner, duplicateTaskId, CancellationToken.None)).Revision);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Claim_rejects_task_attempt_binding_mismatch_before_creating_lease()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await CleanupAsync(owner);
        await SeedActiveOwnerAsync(owner);
        await using (var db = NewDb(owner))
        {
            db.NoteAsrNodes.Add(Node(owner, nodeId, "node-a", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var inputSha = new string('a', 64);
        var steps = SyntheticSteps();
        var taskId = Guid.NewGuid();
        var candidateAttemptId = Guid.NewGuid();
        var otherAttemptId = Guid.NewGuid();
        var state = NewTaskState(owner, taskId, noteId, versionId, inputSha,
            CloneSteps(steps), DateTimeOffset.UtcNow.AddMinutes(-1), attemptId: otherAttemptId,
            route: NoteAsrRoute.Local, routeRevision: Guid.NewGuid(), routeConsent: "consent-local");
        await WriteTaskStateAsync(state);
        await WriteChainAsync(owner, versionId, taskId);
        await using (var db = NewDb(owner))
        {
            db.NoteAsrAttempts.Add(LocalAttempt(owner, candidateAttemptId, taskId,
                noteId, versionId, inputSha, steps.Count));
            await db.SaveChangesAsync();
        }

        await using var serviceDb = NewDb(owner);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            NewService(serviceDb, owner).ClaimAsync(
                new ClaimNoteAsrTaskRequest(nodeId, "binding-mismatch"), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);
        await using var check = NewDb(owner);
        Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.NoteAsrAckReceipts.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        var attempt = await check.NoteAsrAttempts.AsNoTracking()
            .SingleAsync(x => x.Id == candidateAttemptId);
        Assert.Equal("Queued", attempt.State);
        Assert.Equal(0L, attempt.FencingToken);
        var taskStore = new NoteAsrTaskStore(Options.Create(
            new NoteMaterialUploadOptions { StorageRoot = StorageRoot }));
        Assert.Equal(state.Revision,
            (await taskStore.ReadAsync(owner, taskId, CancellationToken.None)).Revision);
        await CleanupAsync(owner);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_rejects_non_canonical_duplicate_before_mutating_task_or_attempt(
        bool hasExistingAttempt)
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1_000);
        await NoteDerivedFixture.UploadAsync(materials, owner, material);
        var version = await materials.GetAsync(owner, material.Request.VersionId, CancellationToken.None);
        var steps = NoteAsrPlan.Build(version);
        var inputSha = NoteMaterialManifestValidator.Hash(version.InputJson);
        await SeedActiveOwnerAsync(owner);
        var revision = Guid.NewGuid();

        var canonicalTaskId = Guid.NewGuid();
        var duplicateTaskId = Guid.NewGuid();
        var duplicateAttemptId = Guid.NewGuid();
        var canonical = NewTaskState(owner, canonicalTaskId, material.NoteId,
            material.Request.VersionId, inputSha, CloneSteps(steps), DateTimeOffset.UtcNow.AddMinutes(-2),
            route: NoteAsrRoute.Local, routeRevision: revision, routeConsent: "consent-local");
        var duplicateSteps = CloneSteps(steps);
        if (hasExistingAttempt)
            foreach (var step in duplicateSteps) step.Current.Status = "Failed";
        var duplicate = NewTaskState(owner, duplicateTaskId, material.NoteId,
            material.Request.VersionId, inputSha, duplicateSteps, DateTimeOffset.UtcNow.AddMinutes(-1),
            attemptId: hasExistingAttempt ? duplicateAttemptId : null, route: NoteAsrRoute.Local,
            routeRevision: revision, routeConsent: "consent-local");
        await WriteTaskStateAsync(canonical);
        await WriteTaskStateAsync(duplicate);
        await WriteChainAsync(owner, material.Request.VersionId, canonicalTaskId);
        if (hasExistingAttempt)
        {
            await using var seed = NewDb(owner);
            seed.NoteAsrAttempts.Add(LocalAttempt(owner, duplicateAttemptId, duplicateTaskId,
                material.NoteId, material.Request.VersionId, inputSha, steps.Count,
                state: "Failed"));
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(owner);
        var service = NewNoteService(db, owner, materials, tasks);
        var error = await Assert.ThrowsAsync<DomainException>(() => service.RetryAsync(
            duplicateTaskId, new RetryNoteAsrRequest(Guid.NewGuid(), owner, duplicate.Revision,
                [0], null, false), CancellationToken.None));
        Assert.Equal(40901, error.ErrorCode);

        await using var check = NewDb(owner);
        Assert.Equal(hasExistingAttempt ? 1 : 0, await check.NoteAsrAttempts.CountAsync(x =>
            x.OwnerId == owner && x.TaskId == duplicateTaskId));
        Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
        Assert.Equal(0, await check.AiRequestLogs.CountAsync(x => x.UserId == owner));
        if (hasExistingAttempt)
        {
            var attempt = await check.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == duplicateAttemptId);
            Assert.Equal("Failed", attempt.State);
            Assert.Equal(0L, attempt.FencingToken);
        }
        var after = await tasks.ReadAsync(owner, duplicateTaskId, CancellationToken.None);
        Assert.Equal(duplicate.Revision, after.Revision);
        Assert.Empty(after.Retries);
        Assert.Empty(after.RetryIntents);
        Assert.All(after.Steps, step => Assert.Equal(
            hasExistingAttempt ? "Failed" : "Queued", step.Current.Status));
        await CleanupAsync(owner);
    }

    private static NoteAsrState NewTaskState(Guid owner, Guid taskId, Guid noteId, Guid versionId,
        string inputSha, List<NoteAsrStep> steps, DateTimeOffset? createdAt = null,
        Guid? attemptId = null, string? route = null, Guid routeRevision = default,
        string routeConsent = "")
    {
        var frozenRoute = route is null
            ? null
            : new NoteAsrRouteConsent(route, routeRevision, routeConsent, true,
                NoteAsrExecutionMode.Realtime);
        var state = new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, versionId, null, "zh", frozenRoute),
            Fingerprint = new string('b', 64),
            NoteId = noteId,
            InputSha256 = inputSha,
            ManifestSha256 = new string('c', 64),
            AttemptId = attemptId,
            Route = route,
            RouteConfigRevision = routeRevision,
            RouteConsentVersion = routeConsent,
            Steps = steps
        };
        if (createdAt is { } value)
        {
            state.CreatedAt = value;
            state.UpdatedAt = value;
        }
        return state;
    }

    private static List<NoteAsrStep> SyntheticSteps() =>
    [
        new()
        {
            Index = 0,
            RecordingId = Guid.NewGuid(),
            RecordingSegment = 1,
            ChunkIndex = 1,
            FileIndex = 0,
            Path = "recordings/synthetic-s0001-c000001.wav",
            Sha256 = new string('d', 64),
            SourceOffset = 0,
            RecordingOffset = 0,
            TimelineOffset = 0,
            Samples = 1_000,
            Attempts = [new()]
        }
    ];

    private static List<NoteAsrStep> CloneSteps(IEnumerable<NoteAsrStep> steps) =>
        steps.Select(step => new NoteAsrStep
        {
            Index = step.Index,
            RecordingId = step.RecordingId,
            RecordingSegment = step.RecordingSegment,
            ChunkIndex = step.ChunkIndex,
            FileIndex = step.FileIndex,
            Path = step.Path,
            Sha256 = step.Sha256,
            SourceOffset = step.SourceOffset,
            RecordingOffset = step.RecordingOffset,
            TimelineOffset = step.TimelineOffset,
            Samples = step.Samples,
            Attempts = [new()]
        }).ToList();

    private static NoteAsrAttemptEntity LocalAttempt(Guid owner, Guid attemptId, Guid taskId,
        Guid noteId, Guid versionId, string inputSha, int expectedSegments, string state = "Queued")
    {
        var now = DateTimeOffset.UtcNow;
        return new NoteAsrAttemptEntity
        {
            Id = attemptId,
            OwnerId = owner,
            TaskId = taskId,
            NoteId = noteId,
            VersionId = versionId,
            InputSha256 = inputSha,
            Route = NoteAsrRoute.Local,
            State = state,
            Language = "zh",
            ExpectedSegments = expectedSegments,
            LocalModelId = "local-model",
            LocalModelRevision = "r1",
            ConfigRevision = Guid.NewGuid(),
            ConsentVersion = "consent-local",
            CreatedAt = now.AddMinutes(-1),
            UpdatedAt = now.AddMinutes(-1)
        };
    }

    private sealed record NonCanonicalLeaseSeed(Guid TaskId, Guid AttemptId, Guid LeaseId,
        Guid LeaseToken, long FencingToken);

    private static async Task<NonCanonicalLeaseSeed> SeedNonCanonicalLocalLeaseAsync(Guid owner,
        Guid nodeId, string? storageRoot = null)
    {
        var revision = Guid.NewGuid();
        await SeedActiveOwnerAsync(owner, revision, "consent-local");
        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var inputSha = new string('a', 64);
        var duplicateSteps = SyntheticSteps();
        duplicateSteps[0].Current.Status = "Running";
        var canonicalTaskId = Guid.NewGuid();
        var duplicateTaskId = Guid.NewGuid();
        var duplicateAttemptId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var leaseToken = Guid.NewGuid();
        const long fencingToken = 4;
        var now = DateTimeOffset.UtcNow;
        var canonical = NewTaskState(owner, canonicalTaskId, noteId, versionId, inputSha,
            CloneSteps(SyntheticSteps()), now.AddMinutes(-2), route: NoteAsrRoute.Local,
            routeRevision: revision, routeConsent: "consent-local");
        var duplicate = NewTaskState(owner, duplicateTaskId, noteId, versionId, inputSha,
            duplicateSteps, now.AddMinutes(-1), attemptId: duplicateAttemptId,
            route: NoteAsrRoute.Local, routeRevision: revision,
            routeConsent: "consent-local");
        await WriteTaskStateAsync(canonical, storageRoot);
        await WriteTaskStateAsync(duplicate, storageRoot);
        await WriteChainAsync(owner, versionId, canonicalTaskId, storageRoot);

        await using var db = NewDb(owner);
        db.NoteAsrNodes.Add(Node(owner, nodeId, "node-a", now));
        var attempt = LocalAttempt(owner, duplicateAttemptId, duplicateTaskId, noteId,
            versionId, inputSha, 1, state: "Leased");
        attempt.FencingToken = fencingToken;
        db.NoteAsrAttempts.Add(attempt);
        db.NoteAsrLeases.Add(new NoteAsrLeaseEntity
        {
            Id = leaseId, OwnerId = owner, AttemptId = duplicateAttemptId, NodeId = nodeId,
            LeaseToken = leaseToken, FencingToken = fencingToken, Status = "Active",
            ClaimedAt = now, ExpiresAt = now.AddMinutes(5)
        });
        await db.SaveChangesAsync();
        return new(duplicateTaskId, duplicateAttemptId, leaseId, leaseToken, fencingToken);
    }

    private static async Task AssertNonCanonicalRevokedAsync(Guid owner,
        NonCanonicalLeaseSeed seeded, string? storageRoot = null)
    {
        await using var check = NewDb(owner);
        var lease = await check.NoteAsrLeases.AsNoTracking()
            .SingleAsync(x => x.Id == seeded.LeaseId);
        Assert.Equal("Expired", lease.Status);
        Assert.NotNull(lease.EndedAt);
        var attempt = await check.NoteAsrAttempts.AsNoTracking()
            .SingleAsync(x => x.Id == seeded.AttemptId);
        Assert.Equal("Failed", attempt.State);
        Assert.True(attempt.StopRequested);
        Assert.Equal("noncanonical_initial_task", attempt.LastErrorCode);
        var tasks = new NoteAsrTaskStore(Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = storageRoot ?? StorageRoot
        }));
        var state = await tasks.ReadAsync(owner, seeded.TaskId, CancellationToken.None);
        Assert.True(state.StopRequested);
        Assert.All(state.Steps, step => Assert.Equal("Blocked", step.Current.Status));
    }

    private static async Task SeedActiveOwnerAsync(Guid owner, Guid? routeRevision = null,
        string routeConsent = "consent-local")
    {
        await using var db = NewDb(owner);
        await db.Database.EnsureCreatedAsync();
        if (!await db.Users.AnyAsync(x => x.Id == owner))
            db.Users.Add(NewUser(owner));
        if (routeRevision is { } revision &&
            !await db.NoteAsrRouteConfigs.AnyAsync(x => x.OwnerId == owner))
        {
            db.NoteAsrRouteConfigs.Add(new NoteAsrRouteConfigEntity
            {
                OwnerId = owner,
                Revision = revision,
                DefaultRoute = NoteAsrRoute.Local,
                LocalModelId = "local-model",
                LocalModelRevision = "r1",
                CloudModelId = Guid.NewGuid(),
                ConsentVersion = routeConsent
            });
        }
        await db.SaveChangesAsync();
    }

    private static async Task WriteChainAsync(Guid owner, Guid versionId, Guid taskId,
        string? storageRoot = null)
    {
        var path = Path.Combine(storageRoot ?? StorageRoot, "asr-tasks", owner.ToString("D"),
            "chains", versionId.ToString("D") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { taskId },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static async Task<Exception?> Capture(Func<Task<NoteAsrRouteConfigDto>> task)
    {
        try { await task(); return null; }
        catch (Exception error) { return error; }
    }

    private static async Task<Exception?> Capture(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception error) { return error; }
    }

    private static async Task<Guid> SeedAsync(Guid owner, Guid nodeA, Guid nodeB,
        string? connectionString = null, string? storageRoot = null, bool ensureCreated = true)
    {
        var conn = connectionString ?? ConnectionString!;
        var root = storageRoot ?? StorageRoot;
        await CleanupAsync(owner, conn, root);
        await using var db = NewDbWithConnection(owner, conn);
        if (ensureCreated) await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        var attemptId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var inputSha = new string('a', 64);
        await db.Users.AddAsync(NewUser(owner));
        await db.NoteAsrNodes.AddRangeAsync(Node(owner, nodeA, "node-a", now), Node(owner, nodeB, "node-b", now));
        await db.NoteAsrAttempts.AddAsync(new NoteAsrAttemptEntity
        {
            Id = attemptId, OwnerId = owner, TaskId = taskId, NoteId = noteId,
            VersionId = versionId, InputSha256 = inputSha, Route = NoteAsrRoute.Local,
            State = "Queued", Language = "zh", ExpectedSegments = 3, LocalModelId = "local-model",
            LocalModelRevision = "r1", ConfigRevision = Guid.NewGuid(), ConsentVersion = "consent-1"
        });
        await db.SaveChangesAsync();
        var task = new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, versionId,
                new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "local", "1", true), "zh"),
            Fingerprint = new string('b', 64), NoteId = noteId, InputSha256 = inputSha,
            ManifestSha256 = new string('c', 64), AttemptId = attemptId,
            Steps = Enumerable.Range(0, 3).Select(i => new NoteAsrStep
            {
                Index = i, RecordingId = Guid.NewGuid(), RecordingSegment = 1, ChunkIndex = i,
                FileIndex = i, Path = $"recordings/s0001-c{i:D6}.wav", Sha256 = new string('d', 64),
                SourceOffset = 0, RecordingOffset = i, TimelineOffset = i, Samples = 1_000,
                Attempts = [new()]
            }).ToList()
        };
        var taskDir = Path.Combine(root, "asr-tasks", owner.ToString("D"));
        Directory.CreateDirectory(taskDir);
        await File.WriteAllTextAsync(Path.Combine(taskDir, taskId.ToString("D") + ".json"),
            JsonSerializer.Serialize(task, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return attemptId;
    }

    private static async Task WriteTaskStateAsync(Guid owner, Guid taskId, Guid versionId,
        Guid noteId, string inputSha, Guid? attemptId = null)
    {
        var task = new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, versionId,
                new AiAsrDestinationConsent(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "local", "1", true), "zh"),
            Fingerprint = new string('b', 64), NoteId = noteId, InputSha256 = inputSha,
            ManifestSha256 = new string('c', 64), AttemptId = attemptId,
            Steps = Enumerable.Range(0, 3).Select(i => new NoteAsrStep
            {
                Index = i, RecordingId = Guid.NewGuid(), RecordingSegment = 1, ChunkIndex = i,
                FileIndex = i, Path = $"recordings/s0001-c{i:D6}.wav", Sha256 = new string('d', 64),
                SourceOffset = 0, RecordingOffset = i, TimelineOffset = i, Samples = 1_000
            }).ToList()
        };
        await WriteTaskStateAsync(task);
    }

    private static async Task WriteTaskStateAsync(NoteAsrState task, string? storageRoot = null)
    {
        var owner = task.Owner;
        var taskId = task.Request.TaskId;
        var taskDir = Path.Combine(storageRoot ?? StorageRoot, "asr-tasks", owner.ToString("D"));
        Directory.CreateDirectory(taskDir);
        await File.WriteAllTextAsync(Path.Combine(taskDir, taskId.ToString("D") + ".json"),
            JsonSerializer.Serialize(task, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static void WriteRawTask(Guid taskId, NoteAsrState task)
    {
        var taskDir = Path.Combine(StorageRoot, "asr-tasks", task.Owner.ToString("D"));
        Directory.CreateDirectory(taskDir);
        File.WriteAllText(Path.Combine(taskDir, taskId.ToString("D") + ".json"),
            JsonSerializer.Serialize(task, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static async Task<NoteAsrRouteConfigDto> UpdateLocalConfigAsync(Guid owner, string modelId, string revision)
    {
        await using var db = NewDb(owner);
        return await NewService(db, owner).UpdateConfigAsync(new UpdateNoteAsrRouteConfigRequest(
            Guid.Empty, NoteAsrRoute.Local, modelId, revision, null, "consent-local"), CancellationToken.None);
    }

    private static UserEntity NewUser(Guid id) => new()
    {
        Id = id, Username = "synthetic-" + id.ToString("N")[..8], Email = id.ToString("N")[..8] + "@example.invalid",
        PasswordHash = "synthetic", IsActive = true
    };

    private static NoteAsrAckRequest SegmentAck(NoteAsrClaimDto claim, int index, string result) =>
        new(claim.LeaseId!.Value, claim.Lease!.LeaseToken, claim.Lease.FencingToken, "segment", result,
            index, $"provider-{index}", result == "Failed" ? "segment_failed" : null,
            result == "Failed" ? "synthetic segment failure" : null,
            result == "Succeeded" ? $"synthetic transcript {index}" : null);

    private static NoteAsrAckRequest TerminalAck(NoteAsrClaimDto claim, string kind, string result) =>
        new(claim.LeaseId!.Value, claim.Lease!.LeaseToken, claim.Lease.FencingToken, kind, result,
            0, "provider-terminal", result == "Failed" ? "batch_failed" : null,
            result == "Failed" ? "synthetic terminal failure" : null);

    private static NoteAsrNodeEntity Node(Guid owner, Guid id, string name, DateTimeOffset now) => new()
    {
        Id = id, OwnerId = owner, NodeId = name, Enabled = true, ModelId = "local-model",
        ModelRevision = "r1", ModelVerified = true, CapabilitiesJson = "[]", LastHeartbeatAt = now
    };

    private static PimDbContext NewDb(Guid owner, DbCommandInterceptor? interceptor = null,
        bool retryOnFailure = false) =>
        NewDbWithConnection(owner, ConnectionString!, interceptor, retryOnFailure);

    private static PimDbContext NewDbWithConnection(Guid owner, string connectionString,
        DbCommandInterceptor? interceptor = null, bool retryOnFailure = false)
    {
        var builder = new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(connectionString,
            npgsql => { if (retryOnFailure) npgsql.EnableRetryOnFailure(3); });
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return new PimDbContext(builder.Options, new FixedUser(owner));
    }

    private static async Task UpsertRuntimeAsync(PimDbContext db, Guid transcriptionModelId)
    {
        var runtime = await db.AiModelRuntime.SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
        if (runtime is null)
        {
            db.AiModelRuntime.Add(new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId, Revision = Guid.NewGuid(), Enabled = true,
                TranscriptionModelId = transcriptionModelId
            });
        }
        else
        {
            runtime.Revision = Guid.NewGuid();
            runtime.Enabled = true;
            runtime.TranscriptionModelId = transcriptionModelId;
        }
        await db.SaveChangesAsync();
    }

    private static NoteAsrRoutingService NewService(PimDbContext db, Guid owner,
        AiAsrPresetRegistry? presets = null, string? storageRoot = null)
    {
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = storageRoot ?? StorageRoot });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = new NoteAsrTaskStore(options);
        return new NoteAsrRoutingService(db, new FixedUser(owner), materials,
            presets ?? new AiAsrPresetRegistry(Array.Empty<IAiAsrPreset>()), tasks,
            new NoteAsrEvidenceService(db, tasks, new FixedUser(owner)),
            new PassthroughSecrets(), Options.Create(new NoteAsrRoutingOptions()));
    }

    private sealed class RecordingJobs : Hangfire.IBackgroundJobClient
    {
        public List<Hangfire.Common.Job> Items { get; } = [];
        public string Create(Hangfire.Common.Job job, Hangfire.States.IState state)
        {
            Items.Add(job);
            return Items.Count.ToString();
        }
        public bool ChangeState(string jobId, Hangfire.States.IState state,
            string expectedState) => throw new NotSupportedException();
    }

    private static NoteAsrService NewNoteService(PimDbContext db, Guid owner,
        NoteMaterialUploadStore materials, NoteAsrTaskStore tasks, string? storageRoot = null) =>
        new(tasks, materials, db, new FixedUser(owner),
            new AiAsrPresetRegistry(Array.Empty<IAiAsrPreset>()), new ConfigurationBuilder().Build(),
            new PassthroughSecrets(), NewService(db, owner, storageRoot: storageRoot));

    private static async Task CleanupAsync(Guid owner, string? connectionString = null, string? storageRoot = null)
    {
        var conn = connectionString ?? ConnectionString;
        if (string.IsNullOrWhiteSpace(conn)) return;
        await using var db = NewDbWithConnection(owner, conn);
        try
        {
            await db.NoteAsrAckReceipts.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.NoteAsrSegmentEvidence.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.NoteAsrLeases.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.NoteAsrAttempts.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.NoteAsrNodes.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.NoteAsrRouteConfigs.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.Users.Where(x => x.Id == owner).ExecuteDeleteAsync();
        }
        catch (Exception error) when (error is Npgsql.PostgresException { SqlState: "42P01" }) { }
        var rootPath = storageRoot ?? StorageRoot;
        var tasks = Path.Combine(rootPath, "asr-tasks", owner.ToString("D"));
        if (Directory.Exists(tasks))
        {
            var full = Path.GetFullPath(tasks);
            var root = Path.GetFullPath(rootPath);
            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(full, recursive: true);
        }
    }

    private sealed class IsolatedPostgresDatabase : IAsyncDisposable
    {
        private readonly string _database;
        private readonly NpgsqlConnection _admin;

        private IsolatedPostgresDatabase(string database, NpgsqlConnection admin, string connectionString)
        {
            _database = database;
            _admin = admin;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<IsolatedPostgresDatabase> CreateAsync()
        {
            var adminConnectionString = ResolveAdminConnectionString();
            var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            var database = "pim_asr516_routing_" + Guid.NewGuid().ToString("N");
            var created = false;
            try
            {
                await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
                    await create.ExecuteNonQueryAsync();
                created = true;
                var scoped = new NpgsqlConnectionStringBuilder(adminConnectionString)
                {
                    Database = database
                }.ConnectionString;
                await using (var db = NewDbWithConnection(Guid.Empty, scoped))
                    await db.Database.MigrateAsync();
                return new IsolatedPostgresDatabase(database, admin, scoped);
            }
            catch
            {
                if (created)
                {
                    try
                    {
                        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
                        await drop.ExecuteNonQueryAsync();
                    }
                    catch { /* Preserve original setup failure. */ }
                }
                await admin.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using (var scopedPool = new NpgsqlConnection(ConnectionString))
                NpgsqlConnection.ClearPool(scopedPool);
            await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", _admin))
                await drop.ExecuteNonQueryAsync();
            await _admin.DisposeAsync();
        }

        private static string ResolveAdminConnectionString()
        {
            var primary = RealDbTestConnection.FromEnvironment;
            if (!string.IsNullOrWhiteSpace(primary))
            {
                VerifyReachable(primary);
                return primary;
            }

            var dedicated = Environment.GetEnvironmentVariable("PIM_ASR516_PG");
            if (!string.IsNullOrWhiteSpace(dedicated))
            {
                VerifyReachable(dedicated);
                return dedicated;
            }

            RealDbTestConnection.SkipIfUnavailable();
            return RealDbTestConnection.Require();
        }

        private static void VerifyReachable(string connectionString)
        {
            try
            {
                using var connection = new NpgsqlConnection(connectionString);
                connection.Open();
                using var command = new NpgsqlCommand("SELECT 1", connection);
                command.ExecuteScalar();
            }
            catch (Exception error) when (RealDbTestConnection.IsServerUnreachable(error))
            {
                throw new Xunit.SkipException($"RealDb unreachable: {error.Message}");
            }
        }
    }

    private sealed class FixedUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId => id;
        public string? Role => "user";
    }

    private sealed class PassthroughSecrets : ISecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    private sealed class BlockingAttemptStopInterceptor : DbCommandInterceptor
    {
        private int _triggered;
        public TaskCompletionSource Blocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _triggered) == 0 &&
                command.CommandText.Contains("note_asr_attempts", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("stop_requested", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.CompareExchange(ref _triggered, 1, 0) == 0)
            {
                Blocked.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class UnusedChatClientFactory : IAiProfileChatClientFactory
    {
        public AiProfileClientLease Create(AiModelConnection connection) =>
            throw new NotSupportedException("This routing test never executes a cloud chat call");
    }
}

[CollectionDefinition("NoteAsrRoutingConcurrencyPg", DisableParallelization = true)]
public sealed class NoteAsrRoutingConcurrencyPgCollection;
