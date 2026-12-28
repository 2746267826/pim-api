using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>
/// Real PostgreSQL regression for the native-note request-id ledger: migration shape, the
/// composite identity, configured retention, pending/unknown tombstones and concurrent or
/// restarted API instances. The e377 default boundaries are covered by the dedicated capacity
/// tests below.
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class NoteMcpOperationStoreRealDbTests
{
    private static readonly NoteMcpOperationOptions RetentionLimits = new()
    {
        MaxIdentityRowsPerOwner = NoteMcpOperationOptions.DefaultMaxIdentityRowsPerOwner,
        MaxCompletedResponsesPerOwner = 200,
        ResponseRetentionDays = 30,
    };

    [SkippableFact]
    public async Task LedgerMigrationRetentionAndReplayKeepIdentity()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_retention");
        await database.MigrateAsync();
        Assert.True(await database.TableExistsAsync("note_mcp_operations"));
        Assert.True(await database.IsUniqueIndexAsync("PK_note_mcp_operations"));

        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = Store(options, clock);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calls = 0;
        var requestIds = Enumerable.Range(0, 205).Select(_ => Guid.NewGuid()).ToArray();

        foreach (var requestId in requestIds)
        {
            await RunAsync(store, owner, noteId, requestId, new { value = requestId }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestId, clock, "applied"));
            });
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(205, calls);
        Assert.Equal(205, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        var first = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestIds[0]);
        Assert.Equal("completed", first.State);
        Assert.False(string.IsNullOrWhiteSpace(first.Fingerprint));
        Assert.Null(first.ResponseJson);
        Assert.NotNull(first.ResponsePurgedAt);

        var expired = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, requestIds[0], new { value = requestIds[0] }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestIds[0], clock, "must not run"));
            }));
        Assert.Equal(40901, expired.ErrorCode);
        Assert.Contains("不再保留", expired.Message);
        Assert.Equal("applied", expired.Receipt.Status);
        Assert.Equal(40901, expired.Receipt.ErrorCode);
        Assert.Equal(205, calls);

        var status = await store.GetAsync(owner, noteId, requestIds[0], default);
        Assert.Equal("succeeded", status.State);
        Assert.Equal("applied", status.Receipt.Status);
        Assert.Contains("不再保留", status.Receipt.Message);
        Assert.Equal(NoteMcpOperationStore.BuildOperationId(owner, "test_operation",
            requestIds[0]), status.OperationId);

        var conflict = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, requestIds[0], new { value = "different" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestIds[0], clock, "must not run"));
            }));
        Assert.Equal(40901, conflict.ErrorCode);
        Assert.Equal(205, calls);

        var recent = await RunAsync(store, owner, noteId, requestIds[^1],
            new { value = requestIds[^1] }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestIds[^1], clock, "must not run"));
            });
        Assert.True(recent.Receipt.Replayed);
        Assert.Equal(205, calls);

        var pendingId = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(store, owner, noteId, pendingId, new { value = 1 }, _ =>
            {
                calls++;
                throw new OperationCanceledException("synthetic pending");
            }));
        var unknownId = Guid.NewGuid();
        await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, unknownId, new { value = 2 }, _ =>
            {
                calls++;
                throw new InvalidOperationException("synthetic unknown");
            }));
        var failedId = Guid.NewGuid();
        await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, failedId, new { value = 4 }, _ =>
            {
                calls++;
                throw new DomainException(40901, "synthetic failure");
            }));

        clock.Advance(TimeSpan.FromDays(31));
        var triggerId = Guid.NewGuid();
        await RunAsync(store, owner, noteId, triggerId, new { value = 3 }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, triggerId, clock, "trigger"));
        });

        var pendingRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == pendingId);
        var unknownRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == unknownId);
        var failedRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == failedId);
        Assert.Equal("pending", pendingRow.State);
        Assert.Equal("unknown", unknownRow.State);
        Assert.Equal("failed", failedRow.State);
        Assert.False(string.IsNullOrWhiteSpace(pendingRow.Fingerprint));
        Assert.False(string.IsNullOrWhiteSpace(unknownRow.Fingerprint));
        Assert.False(string.IsNullOrWhiteSpace(failedRow.Fingerprint));

        var pendingRetry = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, pendingId, new { value = 1 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, pendingId, clock, "must not run"));
            }));
        Assert.Equal("unknown", pendingRetry.Receipt.Status);
        var unknownRetry = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, unknownId, new { value = 2 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, unknownId, clock, "must not run"));
            }));
        Assert.Equal("unknown", unknownRetry.Receipt.Status);
        var failedRetry = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, failedId, new { value = 4 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, failedId, clock, "must not run"));
            }));
        Assert.Equal("synthetic failure", failedRetry.Message);
        Assert.Equal(209, calls);
    }

    [SkippableFact]
    public async Task PermanentPurgeClearsNoteResponsesAndPreservesFailClosedIdentities()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_note_purge");
        await database.MigrateAsync();
        var store = Store(Options(database.ConnectionString), TimeProvider.System);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var priorRequestId = Guid.NewGuid();
        var purgeRequestId = Guid.NewGuid();
        const string privateBody = "Synthetic body that must leave the operation ledger";

        await RunAsync(store, owner, noteId, priorRequestId, new { value = "create" }, _ =>
            Task.FromResult(Result(owner, noteId, priorRequestId, TimeProvider.System,
                privateBody)));

        await store.RunAsync(owner, purgeRequestId, noteId, "permanently_delete_note",
            new { noteId, confirmed = true }, _ =>
            {
                var result = new NativeNoteMcpOperationResultDto<string>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "permanently_delete_note", purgeRequestId),
                        "permanently_delete_note", noteId, null, "applied", false,
                        TimeProvider.System.GetUtcNow(), "permanent deletion completed"),
                    "purged");
                return Task.FromResult(result);
            }, CancellationToken.None, purgeNoteResponses: true);
        var repeatedCompletion = await new PostgresNoteMcpOperationLedger(
                Options(database.ConnectionString), RetentionLimits)
            .CompleteAndPurgeNoteAsync(owner, purgeRequestId, noteId, "applied", null,
                "permanent deletion completed", TimeProvider.System.GetUtcNow(),
                CancellationToken.None);
        Assert.True(repeatedCompletion.Completed);

        var prior = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(row => row.OwnerId == owner && row.RequestId == priorRequestId);
        var purge = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(row => row.OwnerId == owner && row.RequestId == purgeRequestId);
        Assert.Equal(Guid.Empty, prior.NoteId);
        Assert.Null(prior.ResponseJson);
        Assert.Null(prior.ErrorMessage);
        Assert.False(string.IsNullOrWhiteSpace(prior.Fingerprint));
        Assert.Equal(noteId, purge.NoteId);
        Assert.NotNull(purge.ResponseJson);
        Assert.Null(purge.ErrorMessage);
        Assert.Equal("completed", purge.State);
        Assert.Equal("applied", purge.ReceiptStatus);
        Assert.Equal("permanent deletion completed", purge.Message);
        Assert.Null(purge.ResponsePurgedAt);
        using (var receiptDocument = JsonDocument.Parse(purge.ResponseJson!))
        {
            Assert.True(receiptDocument.RootElement.TryGetProperty("receipt", out _));
            Assert.False(receiptDocument.RootElement.TryGetProperty("result", out _));
            Assert.DoesNotContain(privateBody, purge.ResponseJson);
        }
        Assert.Equal(2, await database.Db.NoteMcpOperations
            .CountAsync(row => row.OwnerId == owner));

        var replayCalls = 0;
        var replay = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, priorRequestId, new { value = "create" }, _ =>
            {
                replayCalls++;
                return Task.FromResult(Result(owner, noteId, priorRequestId,
                    TimeProvider.System, "must not run"));
            }));
        Assert.Equal(40901, replay.ErrorCode);
        Assert.Equal(0, replayCalls);
        await Assert.ThrowsAsync<DomainException>(() =>
            store.GetAsync(owner, noteId, priorRequestId, CancellationToken.None));

        var purgeReplay = await store.RunAsync<string>(owner, purgeRequestId, noteId,
            "permanently_delete_note", new { noteId, confirmed = true }, _ =>
            {
                throw new InvalidOperationException("permanent delete must not run twice");
            }, CancellationToken.None, purgeNoteResponses: true);
        Assert.True(purgeReplay.Receipt.Replayed);
        Assert.Equal("applied", purgeReplay.Receipt.Status);
        Assert.Null(purgeReplay.Result);

        var purgeStatus = await store.GetAsync(owner, noteId, purgeRequestId,
            CancellationToken.None);
        Assert.Equal("succeeded", purgeStatus.State);
        Assert.Equal(noteId, purgeStatus.NoteId);
        Assert.Equal("applied", purgeStatus.Receipt.Status);
        Assert.Equal("permanent deletion completed", purgeStatus.Receipt.Message);
    }

    [SkippableFact]
    public async Task PermanentPurgeRetryResumesPendingReceiptAfterInterruptedPurge()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_note_purge_recovery");
        await database.MigrateAsync();
        var store = Store(Options(database.ConnectionString), TimeProvider.System);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var purgeCompleted = false;
        var calls = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(() => store.RunAsync<string>(
            owner, requestId, noteId, "permanently_delete_note", new { noteId }, _ =>
            {
                calls++;
                purgeCompleted = true;
                throw new OperationCanceledException("simulated process interruption");
            }, CancellationToken.None, purgeNoteResponses: true));

        var resumed = await store.RunAsync<string>(owner, requestId, noteId,
            "permanently_delete_note", new { noteId }, _ =>
            {
                calls++;
                Assert.True(purgeCompleted);
                return Task.FromResult(new NativeNoteMcpOperationResultDto<string>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "permanently_delete_note", requestId),
                        "permanently_delete_note", noteId, null, "applied", false,
                        TimeProvider.System.GetUtcNow(), "permanent deletion completed"),
                    "purged"));
            }, CancellationToken.None, purgeNoteResponses: true,
            canResumePurge: (requireCommitted, _) =>
            {
                Assert.True(requireCommitted);
                return Task.FromResult(true);
            });

        Assert.Equal(2, calls);
        Assert.Equal("permanent deletion completed", resumed.Receipt.Message);
        var stored = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(row => row.OwnerId == owner && row.RequestId == requestId);
        Assert.Equal("completed", stored.State);
        using var response = JsonDocument.Parse(stored.ResponseJson!);
        Assert.True(response.RootElement.TryGetProperty("receipt", out _));
        Assert.False(response.RootElement.TryGetProperty("result", out _));
    }

    [SkippableFact]
    public async Task LegacyPolicyLedgerUpgradesInPlaceAndKeepsIdentityReplayAndFolding()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_legacy_upgrade");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        // The shipped pre-e377 ledger (PR #621) used the same table and response serialization
        // but retained 10,000 identities, 200 full response bodies and 30 days. Write through
        // that actual policy first, then upgrade the code over the same database below.
        var legacyLimits = new NoteMcpOperationOptions
        {
            MaxIdentityRowsPerOwner = 10_000,
            MaxCompletedResponsesPerOwner = 200,
            ResponseRetentionDays = 30,
        };
        var upgradedLimits = new NoteMcpOperationOptions();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestIds = Enumerable.Range(0, 205).Select(_ => Guid.NewGuid()).ToArray();
        var calls = 0;
        var legacyStore = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, legacyLimits), clock,
            limits: legacyLimits);

        foreach (var requestId in requestIds)
        {
            await RunAsync(legacyStore, owner, noteId, requestId, new { value = requestId }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestId, clock,
                    requestId.ToString("D")));
            });
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(205, calls);
        Assert.Equal(205, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        var foldedLegacy = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestIds[0]);
        Assert.Equal("completed", foldedLegacy.State);
        Assert.False(string.IsNullOrWhiteSpace(foldedLegacy.Fingerprint));
        Assert.Null(foldedLegacy.ResponseJson);
        Assert.NotNull(foldedLegacy.ResponsePurgedAt);
        var foldedCreatedAt = foldedLegacy.CreatedAt;
        var foldedFingerprint = foldedLegacy.Fingerprint;
        var retainedLegacy = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestIds[5]);
        Assert.NotNull(retainedLegacy.ResponseJson);
        var retainedCreatedAt = retainedLegacy.CreatedAt;
        var retainedFingerprint = retainedLegacy.Fingerprint;

        // Upgrade the code in place: the same rows must stay readable under the new e377
        // one-year window and the old folded identities must still deduplicate.
        var upgradedStore = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, upgradedLimits), clock,
            limits: upgradedLimits);
        clock.Advance(TimeSpan.FromDays(31));
        var oldFoldedReplay = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(upgradedStore, owner, noteId, requestIds[0],
                new { value = requestIds[0] }, _ =>
                {
                    calls++;
                    return Task.FromResult(Result(owner, noteId, requestIds[0], clock,
                        "must not run"));
                }));
        Assert.Equal(40901, oldFoldedReplay.ErrorCode);
        Assert.Contains("不再保留", oldFoldedReplay.Message);
        Assert.Equal(205, calls);

        // A 31-day-old legacy response used to expire at 30 days; under the upgraded
        // one-year policy it must still replay, with the original fingerprint and first time.
        var retainedReplay = await RunAsync(upgradedStore, owner, noteId, requestIds[5],
            new { value = requestIds[5] }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestIds[5], clock,
                    "must not run"));
            });
        Assert.True(retainedReplay.Receipt.Replayed);
        Assert.Equal(requestIds[5].ToString("D"), retainedReplay.Result);
        Assert.Equal(205, calls);
        var retainedAfterUpgrade = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestIds[5]);
        Assert.Equal(retainedCreatedAt, retainedAfterUpgrade.CreatedAt);
        Assert.Equal(retainedFingerprint, retainedAfterUpgrade.Fingerprint);
        Assert.NotNull(retainedAfterUpgrade.ResponseJson);

        clock.Advance(TimeSpan.FromDays(335));
        var status = await upgradedStore.GetAsync(owner, noteId, requestIds[5], default);
        Assert.Equal("succeeded", status.State);
        Assert.Contains("超过保留期", status.Receipt.Message);
        var expiredRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestIds[5]);
        Assert.Equal(retainedCreatedAt, expiredRow.CreatedAt);
        Assert.Equal(retainedFingerprint, expiredRow.Fingerprint);
        Assert.Null(expiredRow.ResponseJson);
        Assert.NotNull(expiredRow.ResponsePurgedAt);

        var stillFolded = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestIds[0]);
        Assert.Equal(foldedCreatedAt, stillFolded.CreatedAt);
        Assert.Equal(foldedFingerprint, stillFolded.Fingerprint);
        Assert.Null(stillFolded.ResponseJson);
        var stillDeduped = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(upgradedStore, owner, noteId, requestIds[0],
                new { value = requestIds[0] }, _ =>
                {
                    calls++;
                    return Task.FromResult(Result(owner, noteId, requestIds[0], clock,
                        "must not run"));
                }));
        Assert.Equal(40901, stillDeduped.ErrorCode);
        Assert.Contains("超过保留期", stillDeduped.Message);
        Assert.Equal(205, calls);
    }

    [SkippableFact]
    public async Task ExpiredResponseFailsClosedWithoutAnotherSuccessfulMutation()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_expired_read");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = Store(options, clock);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var calls = 0;

        await RunAsync(store, owner, noteId, requestId, new { value = 1 }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, requestId, clock, "original"));
        });

        clock.Advance(TimeSpan.FromDays(31));
        var replay = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, requestId, new { value = 1 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, requestId, clock, "must not run"));
            }));

        Assert.Equal(40901, replay.ErrorCode);
        Assert.Contains("保留期", replay.Message);
        Assert.Equal(1, calls);
        var expired = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestId);
        Assert.Equal("completed", expired.State);
        Assert.Null(expired.ResponseJson);
        Assert.NotNull(expired.ResponsePurgedAt);

        var status = await store.GetAsync(owner, noteId, requestId, default);
        Assert.Equal("succeeded", status.State);
        Assert.Equal("applied", status.Receipt.Status);
        Assert.Contains("超过保留期", status.Receipt.Message);
    }

    [SkippableFact]
    public async Task CompletionFoldsExpiredResponseAndKeepsIdentityAndNewResponse()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_bulk_expiry");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = Store(options, clock);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var oldRequestId = Guid.NewGuid();
        var newRequestId = Guid.NewGuid();

        await RunAsync(store, owner, noteId, oldRequestId, new { value = "old" }, _ =>
            Task.FromResult(Result(owner, noteId, oldRequestId, clock, "old-response")));
        clock.Advance(TimeSpan.FromDays(31));
        await RunAsync(store, owner, noteId, newRequestId, new { value = "new" }, _ =>
            Task.FromResult(Result(owner, noteId, newRequestId, clock, "new-response")));

        var oldRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == oldRequestId);
        Assert.Equal("completed", oldRow.State);
        Assert.Equal(owner, oldRow.OwnerId);
        Assert.Equal(oldRequestId, oldRow.RequestId);
        Assert.Equal(noteId, oldRow.NoteId);
        Assert.Equal("test_operation", oldRow.Operation);
        Assert.Equal(NoteMcpOperationStore.BuildOperationId(owner, "test_operation",
            oldRequestId), oldRow.OperationId);
        Assert.False(string.IsNullOrWhiteSpace(oldRow.Fingerprint));
        Assert.Null(oldRow.ResponseJson);
        Assert.NotNull(oldRow.ResponsePurgedAt);

        var newRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == newRequestId);
        Assert.Equal("completed", newRow.State);
        Assert.NotNull(newRow.ResponseJson);
        Assert.Null(newRow.ResponsePurgedAt);

        var replay = await RunAsync(store, owner, noteId, newRequestId, new { value = "new" }, _ =>
            throw new InvalidOperationException("must not execute a retained response"));
        Assert.True(replay.Receipt.Replayed);
        Assert.Equal("new-response", replay.Result);

        var oldStatus = await store.GetAsync(owner, noteId, oldRequestId, default);
        Assert.Equal("succeeded", oldStatus.State);
        Assert.Equal("applied", oldStatus.Receipt.Status);
        Assert.Contains("超过保留期", oldStatus.Receipt.Message);
    }

    [SkippableFact]
    public async Task RetentionSweeperFoldsIdleExpiredResponseAndKeepsIdentityAndOtherStates()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_retention_sweeper_idle");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = RetentionLimits;
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);
        var owner = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calls = 0;

        var expiredId = Guid.NewGuid();
        await RunAsync(store, owner, noteId, expiredId, new { value = "expired" }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, expiredId, clock, "expired-response"));
        });
        var expiredBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == expiredId);
        var expiredFingerprint = expiredBefore.Fingerprint;
        var expiredCreatedAt = expiredBefore.CreatedAt;
        var expiredOperationId = expiredBefore.OperationId;

        clock.Advance(TimeSpan.FromDays(1));
        var retainedId = Guid.NewGuid();
        await RunAsync(store, owner, noteId, retainedId, new { value = "retained" }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, retainedId, clock, "retained-response"));
        });
        var retainedBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == retainedId);

        // The retained response is exactly at the window boundary at sweep time: it must not fold.
        clock.Advance(TimeSpan.FromDays(30));

        var pendingId = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(store, owner, noteId, pendingId, new { value = "pending" }, _ =>
            {
                calls++;
                throw new OperationCanceledException("synthetic pending");
            }));
        var failedId = Guid.NewGuid();
        await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, failedId, new { value = "failed" }, _ =>
            {
                calls++;
                throw new DomainException(40901, "synthetic failure");
            }));
        var unknownId = Guid.NewGuid();
        await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, unknownId, new { value = "unknown" }, _ =>
            {
                calls++;
                throw new InvalidOperationException("synthetic unknown");
            }));

        var otherRequestId = Guid.NewGuid();
        await RunAsync(store, otherOwner, noteId, otherRequestId, new { value = "other" }, _ =>
        {
            calls++;
            return Task.FromResult(Result(otherOwner, noteId, otherRequestId, clock,
                "other-response"));
        });
        var otherBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == otherOwner && x.RequestId == otherRequestId);

        var identityCountBefore = await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner);
        Assert.Equal(5, identityCountBefore);

        var (sweeper, services) = BuildRetentionSweeper(options, limits, clock);
        using (services)
        {
            var summary = await sweeper.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(1, summary.OwnersScanned);
            Assert.Equal(1, summary.FoldedResponses);
            Assert.Equal(0, summary.FailedOwners);
        }

        var expiredAfter = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == expiredId);
        Assert.Equal("completed", expiredAfter.State);
        Assert.Null(expiredAfter.ResponseJson);
        Assert.NotNull(expiredAfter.ResponsePurgedAt);
        Assert.Equal(expiredFingerprint, expiredAfter.Fingerprint);
        Assert.Equal(expiredCreatedAt, expiredAfter.CreatedAt);
        Assert.Equal(expiredOperationId, expiredAfter.OperationId);
        Assert.Equal(noteId, expiredAfter.NoteId);

        var retainedAfter = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == retainedId);
        Assert.Equal(retainedBefore.ResponseJson, retainedAfter.ResponseJson);
        Assert.NotNull(retainedAfter.ResponseJson);
        Assert.Null(retainedAfter.ResponsePurgedAt);
        Assert.Equal(retainedBefore.Fingerprint, retainedAfter.Fingerprint);
        Assert.Equal(retainedBefore.CreatedAt, retainedAfter.CreatedAt);

        Assert.Equal("pending", (await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == pendingId)).State);
        Assert.Equal("failed", (await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == failedId)).State);
        Assert.Equal("unknown", (await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == unknownId)).State);
        Assert.Equal(identityCountBefore, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));

        var otherAfter = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == otherOwner && x.RequestId == otherRequestId);
        Assert.Equal(otherBefore.ResponseJson, otherAfter.ResponseJson);
        Assert.NotNull(otherAfter.ResponseJson);
        Assert.Null(otherAfter.ResponsePurgedAt);

        var callsBeforeReadback = calls;
        var status = await store.GetAsync(owner, noteId, expiredId, default);
        Assert.Equal("succeeded", status.State);
        Assert.Equal("applied", status.Receipt.Status);
        Assert.Contains("超过保留期", status.Receipt.Message);

        var expiredReplay = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, expiredId, new { value = "expired" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, expiredId, clock, "must not run"));
            }));
        Assert.Equal(40901, expiredReplay.ErrorCode);
        Assert.Contains("超过保留期", expiredReplay.Message);
        Assert.Equal(callsBeforeReadback, calls);

        var retainedReplay = await RunAsync(store, owner, noteId, retainedId,
            new { value = "retained" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, retainedId, clock, "must not run"));
            });
        Assert.True(retainedReplay.Receipt.Replayed);
        Assert.Equal("retained-response", retainedReplay.Result);
        Assert.Equal(callsBeforeReadback, calls);

        var (secondSweeper, secondServices) = BuildRetentionSweeper(options, limits, clock);
        using (secondServices)
        {
            var second = await secondSweeper.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(0, second.OwnersScanned);
            Assert.Equal(0, second.FoldedResponses);
            Assert.Equal(0, second.FailedOwners);
        }
    }

    [SkippableFact]
    public async Task RetentionSweeperIsIdempotentAcrossConcurrentInstancesAndRestart()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_retention_sweeper_multi_instance");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = RetentionLimits;
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();

        await RunAsync(store, owner, noteId, requestId, new { value = "old" }, _ =>
            Task.FromResult(Result(owner, noteId, requestId, clock, "old-response")));
        var before = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestId);
        var fingerprint = before.Fingerprint;
        var createdAt = before.CreatedAt;
        clock.Advance(TimeSpan.FromDays(31));

        var (first, firstServices) = BuildRetentionSweeper(options, limits, clock);
        var (second, secondServices) = BuildRetentionSweeper(options, limits, clock);
        using (firstServices)
        using (secondServices)
        {
            var results = await Task.WhenAll(
                first.SweepOnceAsync(CancellationToken.None),
                second.SweepOnceAsync(CancellationToken.None));
            Assert.Equal(1, results.Sum(result => result.FoldedResponses));
            Assert.All(results, result => Assert.Equal(0, result.FailedOwners));
        }

        var folded = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestId);
        Assert.Null(folded.ResponseJson);
        Assert.NotNull(folded.ResponsePurgedAt);
        Assert.Equal(fingerprint, folded.Fingerprint);
        Assert.Equal(createdAt, folded.CreatedAt);
        Assert.Equal(1, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));

        var (restarted, restartedServices) = BuildRetentionSweeper(options, limits, clock);
        using (restartedServices)
        {
            var afterRestart = await restarted.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(0, afterRestart.OwnersScanned);
            Assert.Equal(0, afterRestart.FoldedResponses);
            Assert.Equal(0, afterRestart.FailedOwners);
        }
    }

    [SkippableFact]
    public async Task RetentionSweeperContinuesAfterOneOwnerFailsAndRetriesNextSweep()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_retention_sweeper_failure_isolation");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = RetentionLimits;
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);
        var failingOwner = Guid.NewGuid();
        var healthyOwner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var failingRequestId = Guid.NewGuid();
        var healthyRequestId = Guid.NewGuid();

        await RunAsync(store, failingOwner, noteId, failingRequestId,
            new { value = "failing" }, _ =>
                Task.FromResult(Result(failingOwner, noteId, failingRequestId, clock,
                    "failing-response")));
        await RunAsync(store, healthyOwner, noteId, healthyRequestId,
            new { value = "healthy" }, _ =>
                Task.FromResult(Result(healthyOwner, noteId, healthyRequestId, clock,
                    "healthy-response")));
        var failingBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == failingOwner && x.RequestId == failingRequestId);
        var failingFingerprint = failingBefore.Fingerprint;
        var failingCreatedAt = failingBefore.CreatedAt;
        clock.Advance(TimeSpan.FromDays(31));

        var failingLedger = new OwnerFailingLedger(
            new PostgresNoteMcpOperationLedger(options, limits), failingOwner);
        var (first, firstServices) = BuildRetentionSweeper(options, limits, clock,
            _ => failingLedger);
        using (firstServices)
        {
            var firstResult = await first.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(2, firstResult.OwnersScanned);
            Assert.Equal(1, firstResult.FoldedResponses);
            Assert.Equal(1, firstResult.FailedOwners);
        }

        var failingStillRetained = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == failingOwner && x.RequestId == failingRequestId);
        Assert.NotNull(failingStillRetained.ResponseJson);
        Assert.Null(failingStillRetained.ResponsePurgedAt);
        var healthyFolded = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == healthyOwner && x.RequestId == healthyRequestId);
        Assert.Null(healthyFolded.ResponseJson);
        Assert.NotNull(healthyFolded.ResponsePurgedAt);

        failingLedger.Fail = false;
        var (retry, retryServices) = BuildRetentionSweeper(options, limits, clock,
            _ => failingLedger);
        using (retryServices)
        {
            var retryResult = await retry.SweepOnceAsync(CancellationToken.None);
            Assert.Equal(1, retryResult.OwnersScanned);
            Assert.Equal(1, retryResult.FoldedResponses);
            Assert.Equal(0, retryResult.FailedOwners);
        }

        var failingFolded = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == failingOwner && x.RequestId == failingRequestId);
        Assert.Null(failingFolded.ResponseJson);
        Assert.NotNull(failingFolded.ResponsePurgedAt);
        Assert.Equal(failingFingerprint, failingFolded.Fingerprint);
        Assert.Equal(failingCreatedAt, failingFolded.CreatedAt);
    }

    [SkippableFact]
    public async Task OwnerCapacityRejectsNewIdentityAndKeepsReplayAndUnknown()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_capacity");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = Store(options, clock, maxIdentityRowsPerOwner: 2);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var completedId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        var rejectedId = Guid.NewGuid();
        var calls = 0;

        await RunAsync(store, owner, noteId, completedId, new { value = 1 }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, completedId, clock, "done"));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(store, owner, noteId, pendingId, new { value = 2 }, _ =>
            {
                calls++;
                throw new OperationCanceledException("synthetic pending");
            }));

        var rejected = await Assert.ThrowsAsync<DomainException>(() =>
            RunAsync(store, owner, noteId, rejectedId, new { value = 3 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, rejectedId, clock, "must not run"));
            }));
        Assert.Equal(40901, rejected.ErrorCode);
        Assert.Contains("容量上限", rejected.Message);
        Assert.DoesNotContain("requestId", rejected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, calls);
        Assert.Equal(2, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.False(await database.Db.NoteMcpOperations.AsNoTracking()
            .AnyAsync(x => x.OwnerId == owner && x.RequestId == rejectedId));

        var replay = await RunAsync(store, owner, noteId, completedId, new { value = 1 }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, completedId, clock, "must not run"));
        });
        Assert.True(replay.Receipt.Replayed);
        Assert.Equal("done", replay.Result);

        var pendingRetry = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, pendingId, new { value = 2 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, pendingId, clock, "must not run"));
            }));
        Assert.Equal("unknown", pendingRetry.Receipt.Status);
        Assert.Equal(2, calls);
    }

    [SkippableFact]
    public async Task OwnerCapacityIsAtomicAcrossConcurrentInstances()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_capacity_concurrent");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calls = 0;
        var requestIds = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();

        async Task<string> AttemptAsync(Guid requestId, int index)
        {
            var store = Store(options, clock, maxIdentityRowsPerOwner: 3);
            try
            {
                await RunAsync(store, owner, noteId, requestId, new { value = index }, _ =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(Result(owner, noteId, requestId, clock, "ok"));
                });
                return "inserted";
            }
            catch (DomainException error) when (error.ErrorCode == 40901)
            {
                return "capacity";
            }
        }

        var outcomes = await Task.WhenAll(requestIds.Select(AttemptAsync));
        Assert.Equal(3, outcomes.Count(item => item == "inserted"));
        Assert.Equal(5, outcomes.Count(item => item == "capacity"));
        Assert.Equal(3, calls);
        Assert.Equal(3, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
    }

    [SkippableFact]
    public async Task ExpiredGetReturnsSucceededReceiptWhenResponsePurgeFails()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_expired_get");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var writer = Store(options, clock);

        await RunAsync(writer, owner, noteId, requestId, new { value = 1 }, _ =>
            Task.FromResult(Result(owner, noteId, requestId, clock, "original")));

        var completed = await database.Db.NoteMcpOperations.SingleAsync(x =>
            x.OwnerId == owner && x.RequestId == requestId);
        completed.CompletedAt = clock.GetUtcNow() - TimeSpan.FromDays(31);
        await database.Db.SaveChangesAsync();

        var reader = new NoteMcpOperationStore(
            new PurgeFailingLedger(new PostgresNoteMcpOperationLedger(options, RetentionLimits)),
            clock, limits: RetentionLimits);
        var status = await reader.GetAsync(owner, noteId, requestId, default);

        Assert.Equal("succeeded", status.State);
        Assert.Equal("applied", status.Receipt.Status);
        Assert.Contains("超过保留期", status.Receipt.Message);
        var retained = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == requestId);
        Assert.NotNull(retained.ResponseJson);
        Assert.Null(retained.ResponsePurgedAt);
    }

    [SkippableFact]
    public async Task ConcurrentInstancesRestartAndOwnerIsolationShareOneClaim()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_concurrent");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStore = Store(options, clock);
        var secondStore = Store(options, clock);

        var first = RunAsync(firstStore, owner, noteId, requestId, new { value = 1 }, async _ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task;
            return Result(owner, noteId, requestId, clock, "first");
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var second = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(secondStore, owner, noteId, requestId, new { value = 1 }, _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Result(owner, noteId, requestId, clock, "second"));
            }));
        Assert.Equal(40901, second.ErrorCode);
        Assert.Equal("unknown", second.Receipt.Status);

        release.TrySetResult();
        var completed = await first.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("first", completed.Result);
        Assert.Equal(1, calls);

        var restarted = Store(options, clock);
        var replay = await RunAsync(restarted, owner, noteId, requestId, new { value = 1 }, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Result(owner, noteId, requestId, clock, "must not run"));
        });
        Assert.True(replay.Receipt.Replayed);
        Assert.Equal(1, calls);

        var otherOwner = Guid.NewGuid();
        var other = await RunAsync(restarted, otherOwner, noteId, requestId, new { value = 1 },
            _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Result(otherOwner, noteId, requestId, clock, "other-owner"));
            });
        Assert.False(other.Receipt.Replayed);
        Assert.Equal(2, calls);
        Assert.Equal(2, await database.Db.NoteMcpOperations
            .CountAsync(x => x.RequestId == requestId));
    }

    [SkippableFact]
    public async Task ConcurrentInstancesClaimTheSameNewRequestIdOnlyOnce()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_first_claim");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var calls = 0;
        var insertBarrier = new InsertBarrier(2);
        var firstStore = new NoteMcpOperationStore(
            new InsertBarrierLedger(new PostgresNoteMcpOperationLedger(options, RetentionLimits),
                insertBarrier), clock, limits: RetentionLimits);
        var secondStore = new NoteMcpOperationStore(
            new InsertBarrierLedger(new PostgresNoteMcpOperationLedger(options, RetentionLimits),
                insertBarrier), clock, limits: RetentionLimits);

        async Task<(NativeNoteMcpOperationResultDto<string>? Result,
            NativeNoteMcpOperationException? Error)> CaptureAsync(
            NoteMcpOperationStore store, string value)
        {
            try
            {
                var result = await RunAsync(store, owner, noteId, requestId,
                    new { value = 1 }, _ =>
                    {
                        Interlocked.Increment(ref calls);
                        return Task.FromResult(Result(owner, noteId, requestId, clock, value));
                    });
                return (result, null);
            }
            catch (NativeNoteMcpOperationException error)
            {
                return (null, error);
            }
        }

        var first = CaptureAsync(firstStore, "first");
        var second = CaptureAsync(secondStore, "second");
        var outcomes = await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
        Assert.Contains(outcomes, outcome => outcome.Result is not null);
        Assert.All(outcomes, outcome =>
            Assert.True(outcome.Result is not null || outcome.Error?.ErrorCode == 40901));
        Assert.Equal(1, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner && x.RequestId == requestId));
    }

    [SkippableFact]
    public async Task FiftyThousandRetainedResponsesFoldOldestAndStillAcceptNewWrite()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_fold_50k");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = new NoteMcpOperationOptions();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var firstRequestId = Guid.NewGuid();
        var calls = 0;
        var store = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);

        await RunAsync(store, owner, noteId, firstRequestId, new { value = 0 }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, firstRequestId, clock, "first"));
        });
        var firstBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == firstRequestId);
        var firstCreatedAt = firstBefore.CreatedAt;
        var firstFingerprint = firstBefore.Fingerprint;
        // Move the clock past the first write before seeding so the seeded rows and the new
        // write are unambiguously newer. Otherwise the first and new rows share completed_at
        // and the request-id tie-break can fold the new row instead of the intended oldest.
        clock.Advance(TimeSpan.FromDays(30));
        await SeedOperationsAsync(database, owner, noteId, 49_999, retained: true,
            clock.GetUtcNow());
        Assert.Equal(50_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.Equal(50_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner && x.ResponseJson != null));

        var newRequestId = Guid.NewGuid();
        var accepted = await RunAsync(store, owner, noteId, newRequestId,
            new { value = "new" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, newRequestId, clock, "new"));
            });
        Assert.Equal("new", accepted.Result);
        Assert.Equal(2, calls);
        Assert.Equal(50_001, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.Equal(50_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner && x.ResponseJson != null));

        var folded = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == firstRequestId);
        Assert.Equal("completed", folded.State);
        Assert.Null(folded.ResponseJson);
        Assert.NotNull(folded.ResponsePurgedAt);
        Assert.Equal(firstCreatedAt, folded.CreatedAt);
        Assert.Equal(firstFingerprint, folded.Fingerprint);

        // The newest receipt stays replayable byte-for-byte and does not run the mutation again.
        var newestReplay = await RunAsync(store, owner, noteId, newRequestId, new { value = "new" },
            _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, newRequestId, clock, "must not run"));
            });
        Assert.Equal("new", newestReplay.Result);
        Assert.True(newestReplay.Receipt.Replayed);
        Assert.Contains("已幂等重放", newestReplay.Receipt.Message);
        Assert.Equal(2, calls);

        var replay = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(store, owner, noteId, firstRequestId, new { value = 0 }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, firstRequestId, clock,
                    "must not run"));
            }));
        Assert.Equal(40901, replay.ErrorCode);
        Assert.Equal("applied", replay.Receipt.Status);
        Assert.Contains("不再保留", replay.Message);
        Assert.Equal(2, calls);

        var status = await store.GetAsync(owner, noteId, firstRequestId, default);
        Assert.Equal("succeeded", status.State);
        Assert.Equal("applied", status.Receipt.Status);
        Assert.Contains("不再保留", status.Receipt.Message);
    }

    [SkippableFact]
    public async Task HistoricalOverCapacityCompletionReopensFailClosedAndFoldsWithoutWriting()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_over_cap_restart");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = new NoteMcpOperationOptions();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var oldestRequestId = Guid.NewGuid();
        var newestRequestId = Guid.NewGuid();
        var calls = 0;
        var writer = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);

        await RunAsync(writer, owner, noteId, oldestRequestId, new { value = "oldest" }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, oldestRequestId, clock, "oldest"));
        });
        clock.Advance(TimeSpan.FromSeconds(1));
        await RunAsync(writer, owner, noteId, newestRequestId, new { value = "newest" }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, newestRequestId, clock, "newest"));
        });
        var oldestBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == oldestRequestId);
        var oldestCreatedAt = oldestBefore.CreatedAt;
        var oldestFingerprint = oldestBefore.Fingerprint;
        clock.Advance(TimeSpan.FromDays(30));

        // Pre-e377 code committed the 50,001st full response and then exited before its
        // best-effort cleanup transaction. These newer seeded rows reproduce that ledger.
        await SeedOperationsAsync(database, owner, noteId, 49_999, retained: true,
            clock.GetUtcNow());
        Assert.Equal(50_001, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.Equal(50_001, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner && x.ResponseJson != null));

        // The first replay after restart uses a ledger whose repair write fails. The over-cap
        // body must still fail closed and must not be handed back from stale metadata.
        var failingReader = new NoteMcpOperationStore(
            new PurgeFailingLedger(new PostgresNoteMcpOperationLedger(options, limits)), clock,
            limits: limits);
        var blocked = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(failingReader, owner, noteId, oldestRequestId, new { value = "oldest" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, oldestRequestId, clock,
                    "must not run"));
            }));
        Assert.Equal(40901, blocked.ErrorCode);
        Assert.Contains("不再保留", blocked.Message);
        Assert.Equal(2, calls);
        var stillOverCap = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == oldestRequestId);
        Assert.Equal("completed", stillOverCap.State);
        Assert.NotNull(stillOverCap.ResponseJson);
        Assert.Null(stillOverCap.ResponsePurgedAt);
        Assert.Equal(oldestCreatedAt, stillOverCap.CreatedAt);
        Assert.Equal(oldestFingerprint, stillOverCap.Fingerprint);

        // A healthy restart repeats the replay: it still deduplicates the identity, folds the
        // over-cap body and never executes the mutation a second time.
        var restarted = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);
        var blockedAgain = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(restarted, owner, noteId, oldestRequestId, new { value = "oldest" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, oldestRequestId, clock,
                    "must not run"));
            }));
        Assert.Equal(40901, blockedAgain.ErrorCode);
        Assert.Contains("不再保留", blockedAgain.Message);
        Assert.Equal(2, calls);
        var folded = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == oldestRequestId);
        Assert.Equal("completed", folded.State);
        Assert.Null(folded.ResponseJson);
        Assert.NotNull(folded.ResponsePurgedAt);
        Assert.Equal(oldestCreatedAt, folded.CreatedAt);
        Assert.Equal(oldestFingerprint, folded.Fingerprint);
        Assert.Equal(50_001, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.Equal(50_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner && x.ResponseJson != null));

        // The row at the retention boundary remains byte-for-byte replayable.
        var newestReplay = await RunAsync(restarted, owner, noteId, newestRequestId,
            new { value = "newest" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, newestRequestId, clock,
                    "must not run"));
            });
        Assert.True(newestReplay.Receipt.Replayed);
        Assert.Equal("newest", newestReplay.Result);
        Assert.Equal(2, calls);

        var status = await restarted.GetAsync(owner, noteId, oldestRequestId, default);
        Assert.Equal("succeeded", status.State);
        Assert.Equal("applied", status.Receipt.Status);
        Assert.Contains("不再保留", status.Receipt.Message);
    }

    [SkippableFact]
    public async Task CompletionCommitFailureKeepsSingleExecutionAndReconciliation()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_completion_failure");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = new NoteMcpOperationOptions();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var healthy = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calls = 0;

        // The completion committed, but the caller lost the acknowledgement. The mutation ran
        // once; reconciling the original identity returns the committed response instead of
        // running the action again.
        var committedRequestId = Guid.NewGuid();
        var committedStore = new NoteMcpOperationStore(
            new CompletionFailingLedger(
                new PostgresNoteMcpOperationLedger(options, limits), afterUpdate: true),
            clock, limits: limits);
        var committedError = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(committedStore, owner, noteId, committedRequestId,
                new { value = "committed" }, _ =>
                {
                    calls++;
                    return Task.FromResult(Result(owner, noteId, committedRequestId, clock,
                        "committed"));
                }));
        Assert.Equal(40901, committedError.ErrorCode);
        Assert.Contains("完成记账未确认", committedError.Message);
        Assert.Equal(1, calls);
        var committedRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == committedRequestId);
        Assert.Equal("completed", committedRow.State);
        Assert.NotNull(committedRow.ResponseJson);
        var committedCreatedAt = committedRow.CreatedAt;
        var committedFingerprint = committedRow.Fingerprint;

        var reconciled = await RunAsync(healthy, owner, noteId, committedRequestId,
            new { value = "committed" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, committedRequestId, clock,
                    "must not run"));
            });
        Assert.True(reconciled.Receipt.Replayed);
        Assert.Equal("committed", reconciled.Result);
        Assert.Equal(1, calls);
        var status = await healthy.GetAsync(owner, noteId, committedRequestId, default);
        Assert.Equal("succeeded", status.State);
        var reconciledRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == committedRequestId);
        Assert.Equal(committedCreatedAt, reconciledRow.CreatedAt);
        Assert.Equal(committedFingerprint, reconciledRow.Fingerprint);

        // The completion never committed. The durable pending identity still prevents a second
        // mutation and reports an unconfirmed outcome on retry.
        var pendingRequestId = Guid.NewGuid();
        var pendingStore = new NoteMcpOperationStore(
            new CompletionFailingLedger(
                new PostgresNoteMcpOperationLedger(options, limits), afterUpdate: false),
            clock, limits: limits);
        var pendingError = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(pendingStore, owner, noteId, pendingRequestId,
                new { value = "pending" }, _ =>
                {
                    calls++;
                    return Task.FromResult(Result(owner, noteId, pendingRequestId, clock,
                        "executed-once"));
                }));
        Assert.Equal(40901, pendingError.ErrorCode);
        Assert.Contains("完成记账未确认", pendingError.Message);
        Assert.Equal(2, calls);
        var pendingRow = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == pendingRequestId);
        Assert.Equal("pending", pendingRow.State);
        Assert.Null(pendingRow.ResponseJson);

        var pendingRetry = await Assert.ThrowsAsync<NativeNoteMcpOperationException>(() =>
            RunAsync(healthy, owner, noteId, pendingRequestId, new { value = "pending" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, pendingRequestId, clock,
                    "must not run"));
            }));
        Assert.Equal(40901, pendingRetry.ErrorCode);
        Assert.Equal("unknown", pendingRetry.Receipt.Status);
        Assert.Equal(2, calls);
    }

    [SkippableFact]
    public async Task TwoHundredThousandIdentitiesKeepReplayAndRejectOnlyNewIdentity()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_identity_200k");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = new NoteMcpOperationOptions();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var existingRequestId = Guid.NewGuid();
        var calls = 0;
        var store = new NoteMcpOperationStore(
            new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);

        await RunAsync(store, owner, noteId, existingRequestId, new { value = "existing" }, _ =>
        {
            calls++;
            return Task.FromResult(Result(owner, noteId, existingRequestId, clock, "existing"));
        });
        var existingBefore = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == existingRequestId);
        var existingFirstWriteAt = existingBefore.CreatedAt;
        await SeedOperationsAsync(database, owner, noteId, 199_998, retained: false,
            clock.GetUtcNow());
        Assert.Equal(199_999, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));

        var lastSlotRequestId = Guid.NewGuid();
        var lastSlot = await RunAsync(store, owner, noteId, lastSlotRequestId,
            new { value = "last-slot" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, lastSlotRequestId, clock,
                    "last-slot"));
            });
        Assert.Equal("last-slot", lastSlot.Result);
        Assert.Equal(2, calls);
        Assert.Equal(200_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));

        var replay = await RunAsync(store, owner, noteId, existingRequestId,
            new { value = "existing" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, existingRequestId, clock,
                    "must not run"));
            });
        Assert.True(replay.Receipt.Replayed);
        Assert.Equal("existing", replay.Result);
        Assert.Equal(2, calls);
        var existingAfter = await database.Db.NoteMcpOperations.AsNoTracking()
            .SingleAsync(x => x.OwnerId == owner && x.RequestId == existingRequestId);
        Assert.Equal(existingFirstWriteAt, existingAfter.CreatedAt);
        Assert.NotNull(existingAfter.Fingerprint);

        var rejectedRequestId = Guid.NewGuid();
        var rejected = await Assert.ThrowsAsync<DomainException>(() =>
            RunAsync(store, owner, noteId, rejectedRequestId, new { value = "too-many" }, _ =>
            {
                calls++;
                return Task.FromResult(Result(owner, noteId, rejectedRequestId, clock,
                    "must not run"));
            }));
        Assert.Equal(40901, rejected.ErrorCode);
        Assert.Contains("容量上限", rejected.Message);
        Assert.Equal(2, calls);
        Assert.Equal(200_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
        Assert.False(await database.Db.NoteMcpOperations.AsNoTracking()
            .AnyAsync(x => x.OwnerId == owner && x.RequestId == rejectedRequestId));
    }

    [SkippableFact]
    public async Task TwoHundredThousandCapacityIsAtomicAcrossConcurrentInstances()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_mcp_idempotency_identity_200k_atomic");
        await database.MigrateAsync();
        var options = Options(database.ConnectionString);
        var limits = new NoteMcpOperationOptions();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calls = 0;
        var firstRequestId = Guid.NewGuid();
        var secondRequestId = Guid.NewGuid();

        await SeedOperationsAsync(database, owner, noteId, 199_999, retained: false,
            clock.GetUtcNow());

        async Task<string> AttemptAsync(Guid requestId, string value)
        {
            var store = new NoteMcpOperationStore(
                new PostgresNoteMcpOperationLedger(options, limits), clock, limits: limits);
            try
            {
                await RunAsync(store, owner, noteId, requestId, new { value }, _ =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(Result(owner, noteId, requestId, clock, value));
                });
                return "inserted";
            }
            catch (DomainException error) when (error.ErrorCode == 40901)
            {
                return "capacity";
            }
        }

        var outcomes = await Task.WhenAll(
            AttemptAsync(firstRequestId, "first"),
            AttemptAsync(secondRequestId, "second"));
        Assert.Equal(1, outcomes.Count(item => item == "inserted"));
        Assert.Equal(1, outcomes.Count(item => item == "capacity"));
        Assert.Equal(1, calls);
        Assert.Equal(200_000, await database.Db.NoteMcpOperations
            .CountAsync(x => x.OwnerId == owner));
    }

    private static async Task SeedOperationsAsync(TempMigrationDatabase database, Guid owner,
        Guid noteId, int count, bool retained, DateTimeOffset anchor)
    {
        var responseJson = retained ? "{}" : null;
        await database.Db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "note_mcp_operations"
                ("owner_id", "request_id", "note_id", "operation", "operation_id",
                 "fingerprint", "state", "response_json", "created_at", "completed_at")
            SELECT {owner},
                   ('00000000-0000-4000-8000-' || lpad(i::text, 12, '0'))::uuid,
                   {noteId}, 'seed_operation', 'nop_seed', repeat('a', 64),
                   'completed', {responseJson}::text,
                   {anchor} - make_interval(secs => i),
                   {anchor} - make_interval(secs => i)
            FROM generate_series(1, {count}) AS i
            """);
    }

    private sealed class InsertBarrier(int participants)
    {
        private readonly TaskCompletionSource _released = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public async Task WaitAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _arrivals) == participants)
                _released.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
    }

    private sealed class InsertBarrierLedger(INoteMcpOperationLedger inner,
        InsertBarrier barrier) : INoteMcpOperationLedger
    {
        public async Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
        {
            await barrier.WaitAsync(ct);
            return await inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);
        }

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
            CancellationToken ct) => inner.BeginRetainedUsageSnapshotAsync(owner, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson,
            string receiptStatus, Guid? revision, string message, DateTimeOffset completedAt,
            CancellationToken ct) => inner.CompleteAsync(owner, requestId, responseJson,
            receiptStatus, revision, message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => inner.PurgeResponsesAsync(owner, now, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private sealed class PurgeFailingLedger(INoteMcpOperationLedger inner)
        : INoteMcpOperationLedger
    {
        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
            CancellationToken ct) => inner.BeginRetainedUsageSnapshotAsync(owner, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson,
            string receiptStatus, Guid? revision, string message, DateTimeOffset completedAt,
            CancellationToken ct) => inner.CompleteAsync(owner, requestId, responseJson,
            receiptStatus, revision, message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => throw new InvalidOperationException("synthetic purge failure");

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => throw new InvalidOperationException("synthetic purge failure");
    }

    private sealed class CompletionFailingLedger(INoteMcpOperationLedger inner, bool afterUpdate)
        : INoteMcpOperationLedger
    {
        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
            CancellationToken ct) => inner.BeginRetainedUsageSnapshotAsync(owner, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public async Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner,
            Guid requestId, string responseJson,
            string receiptStatus, Guid? revision, string message, DateTimeOffset completedAt,
            CancellationToken ct)
        {
            if (!afterUpdate)
                throw new InvalidOperationException("synthetic completion failure");
            await inner.CompleteAsync(owner, requestId, responseJson, receiptStatus, revision,
                message, completedAt, ct);
            throw new InvalidOperationException("synthetic completion acknowledgement failure");
        }

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => inner.PurgeResponsesAsync(owner, now, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private sealed class OwnerFailingLedger(INoteMcpOperationLedger inner, Guid failingOwner)
        : INoteMcpOperationLedger
    {
        public bool Fail { get; set; } = true;

        public Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
            int maxIdentityRowsPerOwner, CancellationToken ct)
            => inner.TryInsertAsync(row, maxIdentityRowsPerOwner, ct);

        public Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
            CancellationToken ct) => inner.FindAsync(owner, requestId, ct);

        public Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
            CancellationToken ct) => inner.BeginRetainedUsageSnapshotAsync(owner, ct);

        public Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
            DateTimeOffset now, CancellationToken ct)
            => inner.IsResponseRetainedAsync(owner, requestId, now, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
            string responseJson, string receiptStatus, Guid? revision, string message,
            DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAsync(owner, requestId, responseJson, receiptStatus, revision,
                message, completedAt, ct);

        public Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
            Guid owner, Guid requestId, Guid noteId, string receiptStatus,
            Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
            => inner.CompleteAndPurgeNoteAsync(owner, requestId, noteId, receiptStatus,
                revision, message, completedAt, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
            Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
            => inner.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, now, ct);

        public Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
            string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
            => inner.FailAsync(owner, requestId, state, errorCode, errorMessage, completedAt, ct);

        public Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(
            DateTimeOffset now, int maxOwners, CancellationToken ct)
            => inner.FindOwnersNeedingMaintenanceAsync(now, maxOwners, ct);

        public Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
            DateTimeOffset now, CancellationToken ct)
            => Fail && owner == failingOwner
                ? throw new InvalidOperationException("synthetic owner sweep failure")
                : inner.PurgeResponsesAsync(owner, now, ct);

        public Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
            CancellationToken ct) => inner.PurgeResponseAsync(owner, requestId, now, ct);
    }

    private static (NoteMcpOperationRetentionSweeper Sweeper, ServiceProvider Services)
        BuildRetentionSweeper(DbContextOptions<PimDbContext> options,
            NoteMcpOperationOptions limits, TimeProvider clock,
            Func<INoteMcpOperationLedger, INoteMcpOperationLedger>? decorate = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<INoteMcpOperationLedger>(_ =>
        {
            INoteMcpOperationLedger ledger =
                new PostgresNoteMcpOperationLedger(options, limits);
            return decorate?.Invoke(ledger) ?? ledger;
        });
        var provider = services.BuildServiceProvider();
        var sweeper = new NoteMcpOperationRetentionSweeper(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<NoteMcpOperationRetentionSweeper>.Instance, clock);
        return (sweeper, provider);
    }

    private static NoteMcpOperationStore Store(DbContextOptions<PimDbContext> options,
        TimeProvider clock, int? maxIdentityRowsPerOwner = null)
        => new(new PostgresNoteMcpOperationLedger(options, RetentionLimits), clock,
            maxIdentityRowsPerOwner: maxIdentityRowsPerOwner, limits: RetentionLimits);

    private static DbContextOptions<PimDbContext> Options(string connectionString)
        => new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(connectionString).Options;

    private static Task<NativeNoteMcpOperationResultDto<string>> RunAsync(
        NoteMcpOperationStore store, Guid owner, Guid noteId, Guid requestId,
        object fingerprintInput,
        Func<CancellationToken, Task<NativeNoteMcpOperationResultDto<string>>> action)
        => store.RunAsync(owner, requestId, noteId, "test_operation", fingerprintInput, action,
            CancellationToken.None);

    private static NativeNoteMcpOperationResultDto<string> Result(Guid owner, Guid noteId,
        Guid requestId, TimeProvider clock, string value)
        => new(
            new NativeNoteMcpReceiptDto(
                NoteMcpOperationStore.BuildOperationId(owner, "test_operation", requestId),
                "test_operation", noteId, null, "applied", false, clock.GetUtcNow(), "ok"),
            value);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
