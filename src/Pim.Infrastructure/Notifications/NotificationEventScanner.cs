using System.Text.Json;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;

namespace Pim.Infrastructure.Notifications;

public sealed class NotificationEventScanner(
    PimDbContext db,
    NotificationEventWriter writer,
    NoteAsrTaskStore asrTasks,
    NoteDerivedStore derivedTasks,
    INoteDerivedNotificationReceiptVerifier derivedReceiptVerifier,
    NoteMaterialUploadStore materials,
    IOptions<NoteMaterialUploadOptions> noteOptions,
    TimeProvider clock,
    ILogger<NotificationEventScanner> logger)
{
    private const int ReminderBatchSize = 200;
    private const int NoteCatchUpDays = 7;
    private static readonly TimeSpan FirstRunLookback = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ScanOverlap = TimeSpan.FromSeconds(30);
    private string WatermarkPath =>
        Path.Combine(
            Path.GetFullPath(noteOptions.Value.StorageRoot),
            "notification-note-scan-watermark.txt");

    public async Task ScanDueRemindersAsync(CancellationToken ct)
    {
        // reminders 的领取用 NpgsqlCommand + FOR UPDATE SKIP LOCKED。SQLite 也是
        // “关系型”但不能强转成 NpgsqlConnection，因此按 provider 判断；生产部署为
        // PostgreSQL，非 PostgreSQL 测试/辅助上下文直接返回。
        if (!db.Database.IsNpgsql()) return;
        var now = clock.GetUtcNow();
        var due = new List<ReminderDueRow>();
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);
        await using (var command = new NpgsqlCommand("""
            SELECT id, user_id, title, body, related_object_type, scheduled_at
            FROM reminders
            WHERE deleted_at IS NULL
              AND status IN ('Open', 'Snoozed')
              AND scheduled_at <= @now
              AND (notified_scheduled_at IS NULL OR notified_scheduled_at <> scheduled_at)
            ORDER BY scheduled_at
            LIMIT @limit
            """, (NpgsqlConnection)connection))
        {
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("limit", ReminderBatchSize);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                due.Add(new ReminderDueRow(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        foreach (var reminder in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var outcome = await writer.TryEnqueueAsync(
                    reminder.UserId,
                    NotificationEventDrafts.ReminderDue(
                        reminder.Id,
                        reminder.ScheduledAt,
                        reminder.Title,
                        reminder.Body,
                        reminder.RelatedObjectType),
                    ct);
                if (outcome == NotificationEnqueueOutcome.Failed)
                {
                    logger.LogWarning(
                        "Reminder notification could not be persisted; it will be retried ({ReminderId})",
                        reminder.Id);
                    continue;
                }
                await using var mark = new NpgsqlCommand("""
                    UPDATE reminders
                    SET notified_scheduled_at = @scheduled_at
                    WHERE id = @id AND scheduled_at = @scheduled_at
                    """, (NpgsqlConnection)connection);
                mark.Parameters.AddWithValue("id", reminder.Id);
                mark.Parameters.AddWithValue("scheduled_at", reminder.ScheduledAt);
                await mark.ExecuteNonQueryAsync(ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(
                    "Reminder notification scan failed for {ReminderId} ({ErrorType})",
                    reminder.Id, error.GetType().Name);
            }
        }
    }

    public async Task ScanCompletedNotesAsync(CancellationToken ct)
    {
        var scanStartedAt = clock.GetUtcNow();
        var watermark = await ReadWatermarkAsync(scanStartedAt, ct);
        var catchUpFloor = scanStartedAt.AddDays(-NoteCatchUpDays);
        if (watermark < catchUpFloor) watermark = catchUpFloor;
        var failed = false;
        var transcriptionStates = new Dictionary<
            (Guid UserId, Guid VersionId),
            (NoteTranscriptionNotificationState State, DateTimeOffset UpdatedAt, Guid NoteId)>();

        foreach (var (owner, taskId) in asrTasks.Enumerate())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var state = await asrTasks.ReadAsync(owner, taskId, ct);
                var phase = NoteAsrTaskStore.Describe(state).Phase;
                var notificationState = phase switch
                {
                    "Succeeded" => NoteTranscriptionNotificationState.Succeeded,
                    "NeedsAttention" => NoteTranscriptionNotificationState.NeedsAttention,
                    _ => NoteTranscriptionNotificationState.Processing
                };
                var versionKey = (owner, state.Request.VersionId);
                if (!transcriptionStates.TryGetValue(versionKey, out var previous) ||
                    state.UpdatedAt > previous.UpdatedAt ||
                    state.UpdatedAt == previous.UpdatedAt &&
                    Priority(notificationState) > Priority(previous.State))
                    transcriptionStates[versionKey] = (notificationState, state.UpdatedAt, state.NoteId);

                var noteTitle = notificationState == NoteTranscriptionNotificationState.NeedsAttention
                    ? await ReadNoteTitleAsync(owner, state.Request.VersionId, ct)
                    : null;
                var draft = NotificationScanPolicy.ForTranscription(state, watermark, noteTitle);
                if (draft is null) continue;
                var outcome = await writer.TryEnqueueAsync(owner, draft, ct);
                failed |= outcome == NotificationEnqueueOutcome.Failed;
            }
            catch (Exception error)
                when (error is IOException or InvalidDataException
                    or UnauthorizedAccessException or DomainException or JsonException
                    or DbException)
            {
                failed = true;
                logger.LogWarning(
                    "Transcription completion scan will keep the watermark at task {TaskId} ({ErrorType})",
                    taskId, error.GetType().Name);
            }
        }

        foreach (var (key, transcription) in transcriptionStates)
        {
            if (transcription.State != NoteTranscriptionNotificationState.Succeeded) continue;
            await writer.ResolveTranscriptionAttentionAsync(
                key.UserId, transcription.NoteId, key.VersionId, ct);
        }

        foreach (var (owner, taskId) in derivedTasks.EnumerateTasks())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var state = await derivedTasks.ReadTaskAsync(owner, taskId, ct);
                var transcriptionState = transcriptionStates.TryGetValue(
                    (owner, state.Request.VersionId), out var transcription)
                        ? transcription.State
                        : NoteTranscriptionNotificationState.NotPresent;
                var phase = NoteDerivedStore.DescribePhase(state);
                var receiptComplete = phase != "Succeeded" ||
                    await derivedReceiptVerifier.HasCompleteReceiptAsync(owner, taskId, ct);
                var completionEligible = receiptComplete && state.Coverage.Complete;
                var hadAttentionEvent = phase == "Succeeded" && completionEligible &&
                    await writer.HasDerivedAttentionAsync(
                        owner, state.NoteId, state.Request.VersionId, taskId, ct);
                if (phase == "Succeeded" && completionEligible)
                {
                    await writer.ResolveDerivedAttentionAsync(
                        owner, state.NoteId, state.Request.VersionId, taskId, ct);
                    if (transcriptionState == NoteTranscriptionNotificationState.Succeeded)
                    {
                        await writer.UpdateSummaryAfterTranscriptionAsync(
                            owner, state.NoteId, state.Request.VersionId, taskId, ct);
                    }
                }
                var draft = NotificationScanPolicy.ForDerived(
                    state,
                    hadAttentionEvent ? DateTimeOffset.MinValue : watermark,
                    transcriptionState,
                    completionEligible,
                    state.Plan?.Input.NoteTitle);
                if (draft is null) continue;
                var outcome = await writer.TryEnqueueAsync(owner, draft, ct);
                failed |= outcome == NotificationEnqueueOutcome.Failed;
            }
            catch (Exception error)
                when (error is IOException or InvalidDataException
                    or UnauthorizedAccessException or DomainException or JsonException
                    or DbException)
            {
                failed = true;
                logger.LogWarning(
                    "Derived completion scan will keep the watermark at task {TaskId} ({ErrorType})",
                    taskId, error.GetType().Name);
            }
        }

        if (!failed)
            await WriteWatermarkAsync(scanStartedAt.Subtract(ScanOverlap), ct);
    }

    private async Task<string?> ReadNoteTitleAsync(Guid owner, Guid versionId, CancellationToken ct)
    {
        try
        {
            return await materials.GetVersionTitleAsync(owner, versionId, ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            return null;
        }
    }

    private static int Priority(NoteTranscriptionNotificationState state) => state switch
    {
        NoteTranscriptionNotificationState.NeedsAttention => 3,
        NoteTranscriptionNotificationState.Succeeded => 2,
        NoteTranscriptionNotificationState.Processing => 1,
        _ => 0
    };

    private async Task<DateTimeOffset> ReadWatermarkAsync(
        DateTimeOffset scanStartedAt,
        CancellationToken ct)
    {
        try
        {
            if (!File.Exists(WatermarkPath))
                return scanStartedAt.Subtract(FirstRunLookback);
            var raw = await File.ReadAllTextAsync(WatermarkPath, ct);
            return DateTimeOffset.TryParse(
                raw.Trim(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed.ToUniversalTime()
                : scanStartedAt.Subtract(FirstRunLookback);
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or FormatException)
        {
            logger.LogWarning(
                "Note notification scan watermark could not be read ({ErrorType})",
                error.GetType().Name);
            return scanStartedAt.Subtract(FirstRunLookback);
        }
    }

    private async Task WriteWatermarkAsync(DateTimeOffset watermark, CancellationToken ct)
    {
        var temp = WatermarkPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(WatermarkPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(
                temp,
                watermark.ToUniversalTime().ToString("O"),
                ct);
            File.Move(temp, WatermarkPath, overwrite: true);
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            logger.LogWarning(
                "Note notification scan watermark could not be saved ({ErrorType})",
                error.GetType().Name);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException)
            {
                // 临时水位文件残留不影响事件去重。
            }
        }
    }

    private sealed record ReminderDueRow(
        Guid Id,
        Guid UserId,
        string Title,
        string Body,
        string RelatedObjectType,
        DateTimeOffset ScheduledAt);
}
