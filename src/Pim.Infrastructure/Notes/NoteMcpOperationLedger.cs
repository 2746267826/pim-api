using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Notes;

internal static class NoteMcpOperationStates
{
    public const string Pending = "pending";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Unknown = "unknown";
}

/// <summary>
/// One durable request-id binding. <see cref="ResponseJson"/> is the only field that may be
/// cleared by retention; state, fingerprint and the composite identity remain until the owner's
/// hard capacity is reached, after which new identities fail closed instead of evicting any
/// existing identity.
/// </summary>
internal sealed record NoteMcpOperationRow(
    Guid OwnerId,
    Guid RequestId,
    Guid NoteId,
    string Operation,
    string OperationId,
    string Fingerprint,
    string State,
    string? ResponseJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ResponsePurgedAt,
    string? ReceiptStatus,
    Guid? Revision,
    string? Message,
    int? ErrorCode,
    string? ErrorMessage);

/// <summary>Hard per-owner capacity for permanent native-note request-id identities.</summary>
public sealed class NoteMcpOperationOptions
{
    /// <summary>e377 absolute per-owner identity safety cap.</summary>
    public const int DefaultMaxIdentityRowsPerOwner = 200_000;

    /// <summary>e377 full-response retention cap.</summary>
    public const int DefaultMaxCompletedResponsesPerOwner = 50_000;

    /// <summary>e377 full-response retention window.</summary>
    public const int DefaultResponseRetentionDays = 365;

    /// <summary>
    /// Maximum identity rows retained for one owner. Pending, failed, unknown and completed
    /// identities (including folded ones) all count. Once the cap is reached, new request ids
    /// are rejected before any mutation runs; existing request ids stay replayable/queryable.
    /// </summary>
    public int MaxIdentityRowsPerOwner { get; set; } = DefaultMaxIdentityRowsPerOwner;

    /// <summary>Maximum completed response bodies retained in full before folding.</summary>
    public int MaxCompletedResponsesPerOwner { get; set; } = DefaultMaxCompletedResponsesPerOwner;

    /// <summary>Full-response retention window before folding.</summary>
    public int ResponseRetentionDays { get; set; } = DefaultResponseRetentionDays;

    /// <summary>e394 level-2 warning: 80% of all identities, folded included.</summary>
    public int IdentityWarningThreshold =>
        (int)Math.Floor(MaxIdentityRowsPerOwner * 0.8);

    /// <summary>e394 level-1 warning: 80% of retained full response bodies.</summary>
    public int RetainedResponseWarningThreshold =>
        (int)Math.Floor(MaxCompletedResponsesPerOwner * 0.8);

    public bool IsValid() =>
        MaxIdentityRowsPerOwner is > 0 and <= DefaultMaxIdentityRowsPerOwner &&
        MaxCompletedResponsesPerOwner is > 0 and <= DefaultMaxCompletedResponsesPerOwner &&
        ResponseRetentionDays is > 0 and <= DefaultResponseRetentionDays;
}

internal enum NoteMcpOperationClaim
{
    Inserted,
    AlreadyExists,
    CapacityExceeded,
}

internal sealed record NoteMcpOperationClaimResult(
    NoteMcpOperationClaim Claim,
    long IdentityCount);

internal sealed record NoteMcpOperationCompletionResult(
    bool Completed,
    long RetainedResponsesBefore,
    long RetainedResponsesAfter);

internal sealed record NoteMcpOperationPurgeResult(
    long RetainedResponses,
    long FoldedResponses);

internal interface INoteMcpOperationLedger
{
    /// <summary>
    /// Atomically inserts the pending marker unless the owner already owns this
    /// (owner, request id) pair or has reached the hard identity capacity. Capacity accounting
    /// is serialized per owner, so concurrent instances cannot exceed the cap.
    /// </summary>
    Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
        int maxIdentityRowsPerOwner, CancellationToken ct);

    Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId, CancellationToken ct);

    /// <summary>
    /// Takes the per-owner PostgreSQL advisory transaction lock, reads the committed number of
    /// retained full responses, and keeps the lock until the returned snapshot is disposed.
    /// The caller publishes the gauge while holding this snapshot, so a concurrent completion or
    /// fold on another API instance cannot commit between the re-read and the gauge set.
    /// </summary>
    Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
        CancellationToken ct);

    /// <summary>
    /// True only while the completed response is both inside the retention window and within
    /// the newest <see cref="NoteMcpOperationOptions.MaxCompletedResponsesPerOwner"/> retained
    /// bodies. Historical over-cap rows therefore fail closed before a repair write.
    /// </summary>
    Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId, DateTimeOffset now,
        CancellationToken ct);

    Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
        string responseJson,
        string receiptStatus, Guid? revision, string message, DateTimeOffset completedAt,
        CancellationToken ct);

    /// <summary>
    /// Completes a permanent-delete operation with a receipt-only response, then removes every
    /// other note-associated response and error while preserving request identities.
    /// </summary>
    Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(Guid owner,
        Guid requestId, Guid noteId, string receiptStatus,
        Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct);

    Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner, Guid noteId,
        Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct);

    Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
        string errorMessage, DateTimeOffset completedAt, CancellationToken ct);

    /// <summary>
    /// Clears replay response bodies only. Pending, failed, unknown and all identity rows are
    /// deliberately excluded so an old request id can never be treated as a new mutation.
    /// </summary>
    Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner, DateTimeOffset now,
        CancellationToken ct);

    /// <summary>
    /// Owners that need background maintenance: an expired completed response body, or a
    /// committed retained-count change whose level-1 gauge publication has not succeeded yet.
    /// Pending/failed/unknown identities are never selected for folding.
    /// </summary>
    Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(DateTimeOffset now,
        int maxOwners, CancellationToken ct);

    Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// PostgreSQL-backed ledger shared by every API instance. The composite primary key is the
/// single-winner authority for a pending marker; <c>ON CONFLICT DO NOTHING</c> makes concurrent
/// first attempts deterministic instead of relying on a process-local file lock.
/// </summary>
internal sealed class PostgresNoteMcpOperationLedger(
    DbContextOptions<PimDbContext> options,
    NoteMcpOperationOptions? limits = null)
    : INoteMcpOperationLedger
{
    private const int CapacityLockNamespace = 0x4E4D4350;
    private readonly NoteMcpOperationOptions _limits = limits ?? new();

    public async Task<NoteMcpOperationClaimResult> TryInsertAsync(NoteMcpOperationRow row,
        int maxIdentityRowsPerOwner, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIdentityRowsPerOwner);
        await using var db = new PimDbContext(options);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Serialize the count+insert pair for one owner. The count is a separate command
            // after the advisory lock is acquired, so its READ COMMITTED snapshot includes the
            // previous holder's committed identities.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT pg_advisory_xact_lock(
                    {CapacityLockNamespace}, hashtext({row.OwnerId.ToString("D")}))
                """, ct);
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "note_mcp_operations"
                    ("owner_id", "request_id", "note_id", "operation", "operation_id",
                     "fingerprint", "state", "created_at")
                SELECT {row.OwnerId}, {row.RequestId}, {row.NoteId}, {row.Operation},
                       {row.OperationId}, {row.Fingerprint}, {row.State}, {row.CreatedAt}
                WHERE (
                    SELECT count(*) FROM "note_mcp_operations"
                    WHERE "owner_id" = {row.OwnerId}
                ) < {maxIdentityRowsPerOwner}
                ON CONFLICT ("owner_id", "request_id") DO NOTHING
                """, ct);
            NoteMcpOperationClaim claim;
            if (affected == 1)
            {
                claim = NoteMcpOperationClaim.Inserted;
            }
            else
            {
                // A full ledger must not hide an existing request id: retries and lookups of old
                // identities remain valid even when no new identity can be admitted.
                var exists = await db.NoteMcpOperations.AsNoTracking()
                    .AnyAsync(x => x.OwnerId == row.OwnerId && x.RequestId == row.RequestId, ct);
                claim = exists
                    ? NoteMcpOperationClaim.AlreadyExists
                    : NoteMcpOperationClaim.CapacityExceeded;
            }
            var count = await db.NoteMcpOperations.AsNoTracking()
                .LongCountAsync(x => x.OwnerId == row.OwnerId, ct);
            await transaction.CommitAsync(ct);
            return new NoteMcpOperationClaimResult(claim, count);
        });
    }

    public async Task<NoteMcpOperationRow?> FindAsync(Guid owner, Guid requestId,
        CancellationToken ct)
    {
        await using var db = new PimDbContext(options);
        var entity = await db.NoteMcpOperations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OwnerId == owner && x.RequestId == requestId, ct);
        return entity is null ? null : Map(entity);
    }

    public async Task<INoteMcpOperationUsageSnapshot> BeginRetainedUsageSnapshotAsync(Guid owner,
        CancellationToken ct)
    {
        var db = new PimDbContext(options);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await connection.OpenAsync(ct);
            var transaction = (NpgsqlTransaction)await connection.BeginTransactionAsync(ct);
            try
            {
                await using (var lockCommand = new NpgsqlCommand(
                    "SELECT pg_advisory_xact_lock(@namespace, hashtext(@owner))",
                    connection, transaction))
                {
                    lockCommand.Parameters.AddWithValue("namespace", CapacityLockNamespace);
                    lockCommand.Parameters.AddWithValue("owner", owner.ToString("D"));
                    await lockCommand.ExecuteNonQueryAsync(ct);
                }

                await using var countCommand = new NpgsqlCommand("""
                    SELECT count(*)::bigint
                    FROM "note_mcp_operations"
                    WHERE "owner_id" = @owner
                      AND "state" = 'completed'
                      AND "response_json" IS NOT NULL
                    """, connection, transaction);
                countCommand.Parameters.AddWithValue("owner", owner);
                var retained = (long)(await countCommand.ExecuteScalarAsync(ct)
                    ?? throw new InvalidOperationException(
                        "Failed to read native-note MCP retained usage"));
                return new RetainedUsageSnapshot(db, transaction, owner, retained);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public async Task<NoteMcpOperationCompletionResult> CompleteAsync(Guid owner, Guid requestId,
        string responseJson,
        string receiptStatus, Guid? revision, string message, DateTimeOffset completedAt,
        CancellationToken ct)
    {
        await using var db = new PimDbContext(options);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockOwnerAsync(db, owner, ct);
            var before = await CountRetainedResponsesAsync(db, owner, ct);
            var affected = await db.NoteMcpOperations
                .Where(x => x.OwnerId == owner && x.RequestId == requestId &&
                            x.State == NoteMcpOperationStates.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, NoteMcpOperationStates.Completed)
                    .SetProperty(x => x.ResponseJson, responseJson)
                    .SetProperty(x => x.ReceiptStatus, receiptStatus)
                    .SetProperty(x => x.Revision, revision)
                    .SetProperty(x => x.Message, message)
                    .SetProperty(x => x.CompletedAt, completedAt)
                    .SetProperty(x => x.ResponsePurgedAt, (DateTimeOffset?)null), ct);
            // Completion and capacity/age folding are one durable boundary. A process exit
            // after this commit can no longer leave a 50,001st full response behind.
            if (affected == 1)
            {
                await FoldResponsesAsync(db, owner, completedAt, ct);
                // The completion changed the retained count. Mark the owner in the same
                // transaction so a failed gauge publication is retried by a later sweep even
                // when the account stays idle.
                await MarkUsagePublishPendingAsync(db, owner, completedAt, ct);
            }
            var after = await CountRetainedResponsesAsync(db, owner, ct);
            await transaction.CommitAsync(ct);
            return new NoteMcpOperationCompletionResult(affected == 1, before, after);
        });
    }

    public async Task<NoteMcpOperationCompletionResult> CompleteAndPurgeNoteAsync(
        Guid owner, Guid requestId, Guid noteId, string receiptStatus,
        Guid? revision, string message, DateTimeOffset completedAt, CancellationToken ct)
    {
        await using var db = new PimDbContext(options);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockOwnerAsync(db, owner, ct);
            var before = await CountRetainedResponsesAsync(db, owner, ct);

            await db.NoteMcpOperations
                .Where(row => row.OwnerId == owner && row.NoteId == noteId &&
                              row.RequestId != requestId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.NoteId, Guid.Empty)
                    .SetProperty(row => row.ResponseJson, (string?)null)
                    .SetProperty(row => row.ResponsePurgedAt, completedAt)
                    .SetProperty(row => row.Message, (string?)null)
                    .SetProperty(row => row.ErrorMessage, (string?)null)
                    .SetProperty(row => row.Revision, (Guid?)null)
                    .SetProperty(row => row.State,
                        row => row.State == NoteMcpOperationStates.Pending
                            ? NoteMcpOperationStates.Unknown
                            : row.State)
                    .SetProperty(row => row.ReceiptStatus,
                        row => row.State == NoteMcpOperationStates.Pending
                            ? NoteMcpOperationStates.Unknown
                            : row.ReceiptStatus)
                    .SetProperty(row => row.ErrorCode,
                        row => row.State == NoteMcpOperationStates.Pending
                            ? 40901
                            : row.ErrorCode)
                    .SetProperty(row => row.CompletedAt,
                        row => row.State == NoteMcpOperationStates.Pending
                            ? completedAt
                            : row.CompletedAt), ct);

            var operation = await db.NoteMcpOperations.SingleOrDefaultAsync(row =>
                row.OwnerId == owner && row.RequestId == requestId && row.NoteId == noteId &&
                (row.State == NoteMcpOperationStates.Pending ||
                 row.State == NoteMcpOperationStates.Unknown), ct);
            var completed = 0;
            if (operation is not null)
            {
                // Permanent deletion is the one mutation whose response must survive the
                // deletion it reports. Keep only a receipt envelope so replay/query can recover
                // success without retaining counts or any deleted note data.
                var receipt = new NativeNoteMcpReceiptDto(operation.OperationId,
                    operation.Operation, noteId, revision, receiptStatus, false, completedAt,
                    message);
                operation.State = NoteMcpOperationStates.Completed;
                operation.ResponseJson = JsonSerializer.Serialize(new { receipt },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                operation.ResponsePurgedAt = null;
                operation.ReceiptStatus = receiptStatus;
                operation.Revision = revision;
                operation.Message = message;
                operation.ErrorCode = null;
                operation.ErrorMessage = null;
                operation.CompletedAt = completedAt;
                completed = 1;
                await db.SaveChangesAsync(ct);
            }
            else
            {
                completed = await db.NoteMcpOperations.AnyAsync(row =>
                    row.OwnerId == owner && row.RequestId == requestId && row.NoteId == noteId &&
                    row.Operation == "permanently_delete_note" &&
                    row.State == NoteMcpOperationStates.Completed &&
                    row.ResponseJson != null && row.ResponsePurgedAt == null, ct)
                    ? 1 : 0;
            }

            var after = await CountRetainedResponsesAsync(db, owner, ct);
            if (after < before)
                await MarkUsagePublishPendingAsync(db, owner, completedAt, ct);
            await transaction.CommitAsync(ct);
            return new NoteMcpOperationCompletionResult(completed == 1, before, after);
        });
    }

    public async Task<NoteMcpOperationPurgeResult> PurgeNoteResponsesAsync(Guid owner,
        Guid noteId, Guid? exceptRequestId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = new PimDbContext(options);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockOwnerAsync(db, owner, ct);
            var before = await CountRetainedResponsesAsync(db, owner, ct);
            var query = db.NoteMcpOperations
                .Where(row => row.OwnerId == owner && row.NoteId == noteId);
            if (exceptRequestId is { } currentRequestId)
                query = query.Where(row => row.RequestId != currentRequestId);

            await query.ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.NoteId, Guid.Empty)
                .SetProperty(row => row.ResponseJson, (string?)null)
                .SetProperty(row => row.ResponsePurgedAt, now)
                .SetProperty(row => row.Message, (string?)null)
                .SetProperty(row => row.ErrorMessage, (string?)null)
                .SetProperty(row => row.Revision, (Guid?)null)
                .SetProperty(row => row.State,
                    row => row.State == NoteMcpOperationStates.Pending
                        ? NoteMcpOperationStates.Unknown
                        : row.State)
                .SetProperty(row => row.ReceiptStatus,
                    row => row.State == NoteMcpOperationStates.Pending
                        ? NoteMcpOperationStates.Unknown
                        : row.ReceiptStatus)
                .SetProperty(row => row.ErrorCode,
                    row => row.State == NoteMcpOperationStates.Pending
                        ? 40901
                        : row.ErrorCode)
                .SetProperty(row => row.CompletedAt,
                    row => row.State == NoteMcpOperationStates.Pending
                        ? now
                        : row.CompletedAt), ct);

            var after = await CountRetainedResponsesAsync(db, owner, ct);
            if (after < before)
                await MarkUsagePublishPendingAsync(db, owner, now, ct);
            await transaction.CommitAsync(ct);
            return new NoteMcpOperationPurgeResult(after, before - after);
        });
    }

    public async Task<bool> FailAsync(Guid owner, Guid requestId, string state, int errorCode,
        string errorMessage, DateTimeOffset completedAt, CancellationToken ct)
    {
        await using var db = new PimDbContext(options);
        var affected = await db.NoteMcpOperations
            .Where(x => x.OwnerId == owner && x.RequestId == requestId &&
                        x.State == NoteMcpOperationStates.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.State, state)
                .SetProperty(x => x.ReceiptStatus, state)
                .SetProperty(x => x.ErrorCode, errorCode)
                .SetProperty(x => x.ErrorMessage, errorMessage)
                .SetProperty(x => x.Message, errorMessage)
                .SetProperty(x => x.CompletedAt, completedAt), ct);
        return affected == 1;
    }

    public async Task<NoteMcpOperationPurgeResult> PurgeResponsesAsync(Guid owner,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var db = new PimDbContext(options);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockOwnerAsync(db, owner, ct);
            var folded = await FoldResponsesAsync(db, owner, now, ct);
            if (folded > 0)
                await MarkUsagePublishPendingAsync(db, owner, now, ct);
            var retained = await CountRetainedResponsesAsync(db, owner, ct);
            await transaction.CommitAsync(ct);
            return new NoteMcpOperationPurgeResult(retained, folded);
        });
    }

    public async Task<IReadOnlyList<Guid>> FindOwnersNeedingMaintenanceAsync(DateTimeOffset now,
        int maxOwners, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOwners);
        var cutoff = now - TimeSpan.FromDays(_limits.ResponseRetentionDays);
        await using var db = new PimDbContext(options);
        return await db.Database.SqlQuery<Guid>($"""
            SELECT "owner_id" AS "Value"
            FROM (
                SELECT "owner_id", 0 AS "priority", "requested_at" AS "sort_at"
                FROM "note_mcp_usage_publish_pending"
                UNION ALL
                SELECT "owner_id", 1 AS "priority", min("completed_at") AS "sort_at"
                FROM "note_mcp_operations"
                WHERE "state" = 'completed'
                  AND "response_json" IS NOT NULL
                  AND "completed_at" < {cutoff}
                GROUP BY "owner_id"
            ) AS "candidates"
            GROUP BY "owner_id"
            ORDER BY min("priority"), min("sort_at")
            LIMIT {maxOwners}
            """).ToListAsync(ct);
    }

    public async Task PurgeResponseAsync(Guid owner, Guid requestId, DateTimeOffset now,
        CancellationToken ct)
    {
        var cutoff = now - TimeSpan.FromDays(_limits.ResponseRetentionDays);
        await using var db = new PimDbContext(options);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockOwnerAsync(db, owner, ct);
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH ranked AS (
                    SELECT "request_id",
                           row_number() OVER (
                               ORDER BY "completed_at" DESC NULLS LAST,
                                        "created_at" DESC,
                                        "request_id" DESC) AS "position"
                    FROM "note_mcp_operations"
                    WHERE "owner_id" = {owner}
                      AND "state" = 'completed'
                      AND "response_json" IS NOT NULL
                )
                UPDATE "note_mcp_operations" AS target
                SET "response_json" = NULL, "response_purged_at" = {now}
                FROM ranked
                WHERE target."owner_id" = {owner}
                  AND target."request_id" = ranked."request_id"
                  AND target."request_id" = {requestId}
                  AND target."state" = 'completed'
                  AND target."response_json" IS NOT NULL
                  AND (target."completed_at" < {cutoff}
                       OR ranked."position" > {_limits.MaxCompletedResponsesPerOwner})
                """, ct);
            if (affected > 0)
                await MarkUsagePublishPendingAsync(db, owner, now, ct);
            await transaction.CommitAsync(ct);
        });
    }

    public async Task<bool> IsResponseRetainedAsync(Guid owner, Guid requestId,
        DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - TimeSpan.FromDays(_limits.ResponseRetentionDays);
        await using var db = new PimDbContext(options);
        var retained = await db.Database.SqlQuery<int>($"""
            SELECT CASE WHEN EXISTS (
                WITH ranked AS (
                    SELECT "request_id",
                           row_number() OVER (
                               ORDER BY "completed_at" DESC NULLS LAST,
                                        "created_at" DESC,
                                        "request_id" DESC) AS "position"
                    FROM "note_mcp_operations"
                    WHERE "owner_id" = {owner}
                      AND "state" = 'completed'
                      AND "response_json" IS NOT NULL
                )
                SELECT 1
                FROM "note_mcp_operations" AS candidate
                JOIN ranked ON ranked."request_id" = candidate."request_id"
                WHERE candidate."owner_id" = {owner}
                  AND candidate."request_id" = {requestId}
                  AND candidate."state" = 'completed'
                  AND candidate."response_json" IS NOT NULL
                  AND candidate."completed_at" >= {cutoff}
                  AND ranked."position" <= {_limits.MaxCompletedResponsesPerOwner}
            ) THEN 1 ELSE 0 END AS "Value"
            """).SingleAsync(ct);
        return retained == 1;
    }

    private Task<int> FoldResponsesAsync(PimDbContext db, Guid owner, DateTimeOffset now,
        CancellationToken ct)
    {
        var cutoff = now - TimeSpan.FromDays(_limits.ResponseRetentionDays);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH ranked AS (
                SELECT "request_id", "completed_at",
                       row_number() OVER (
                           ORDER BY "completed_at" DESC NULLS LAST,
                                    "created_at" DESC,
                                    "request_id" DESC) AS "position"
                FROM "note_mcp_operations"
                WHERE "owner_id" = {owner}
                  AND "state" = 'completed'
                  AND "response_json" IS NOT NULL
            )
            UPDATE "note_mcp_operations" AS target
            SET "response_json" = NULL, "response_purged_at" = {now}
            FROM ranked
            WHERE target."owner_id" = {owner}
              AND target."request_id" = ranked."request_id"
              AND (ranked."completed_at" < {cutoff}
                   OR ranked."position" > {_limits.MaxCompletedResponsesPerOwner})
            """, ct);
    }

    private static Task LockOwnerAsync(PimDbContext db, Guid owner, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT pg_advisory_xact_lock(
                {CapacityLockNamespace}, hashtext({owner.ToString("D")}))
            """, ct);

    private static Task<long> CountRetainedResponsesAsync(PimDbContext db, Guid owner,
        CancellationToken ct)
        => db.NoteMcpOperations.AsNoTracking().LongCountAsync(x =>
            x.OwnerId == owner && x.State == NoteMcpOperationStates.Completed &&
            x.ResponseJson != null, ct);

    private static Task MarkUsagePublishPendingAsync(PimDbContext db, Guid owner,
        DateTimeOffset requestedAt, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "note_mcp_usage_publish_pending" ("owner_id", "requested_at")
            VALUES ({owner}, {requestedAt})
            ON CONFLICT ("owner_id")
            DO UPDATE SET "requested_at" = EXCLUDED."requested_at"
            """, ct);

    private sealed class RetainedUsageSnapshot(PimDbContext db, NpgsqlTransaction transaction,
        Guid owner, long retainedResponses) : INoteMcpOperationUsageSnapshot
    {
        private bool _completed;

        public long RetainedResponses { get; } = retainedResponses;

        public async Task CompleteAsync(CancellationToken ct)
        {
            await using var delete = new NpgsqlCommand(
                "DELETE FROM note_mcp_usage_publish_pending WHERE owner_id = @owner",
                transaction.Connection, transaction);
            delete.Parameters.AddWithValue("owner", owner);
            await delete.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            _completed = true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_completed)
                {
                    // Rollback leaves the pending marker in place so the sweeper retries.
                    await transaction.RollbackAsync(CancellationToken.None);
                }
            }
            catch
            {
                // The connection may already be broken. Disposing it below still releases the
                // server-side session lock, so a failed cleanup must not mask the publish result.
            }
            finally
            {
                await transaction.DisposeAsync();
                await db.DisposeAsync();
            }
        }
    }

    private static NoteMcpOperationRow Map(NoteMcpOperationEntity entity)
        => new(entity.OwnerId, entity.RequestId, entity.NoteId, entity.Operation,
            entity.OperationId, entity.Fingerprint, entity.State, entity.ResponseJson,
            entity.CreatedAt, entity.CompletedAt, entity.ResponsePurgedAt,
            entity.ReceiptStatus, entity.Revision, entity.Message, entity.ErrorCode,
            entity.ErrorMessage);
}

internal interface INoteMcpOperationUsageSnapshot : IAsyncDisposable
{
    long RetainedResponses { get; }
    Task CompleteAsync(CancellationToken ct);
}
