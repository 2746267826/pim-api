using Pim.Core.Notes;
using Pim.Core.Notifications;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Notifications;
using Xunit;

namespace Pim.UnitTests.Notifications;

public sealed class NotificationCategoryTests
{
    [Fact]
    public void Q06CategoryKeys_AreStableExactStrings()
    {
        Assert.Equal("notes.summary_ready", NotificationCategoryKeys.NotesSummaryReady);
        Assert.Equal(
            "notes.transcription_attention",
            NotificationCategoryKeys.NotesTranscriptionAttention);
        Assert.Equal("notes.organizing_review", NotificationCategoryKeys.NotesOrganizingReview);
        Assert.Equal(
            "uploads.attention_digest",
            NotificationCategoryKeys.UploadsAttentionDigest);
        Assert.Equal(
            "notes.summary_ready,notes.transcription_attention," +
            "notes.organizing_review,uploads.attention_digest," +
            "calendar.task_completed,calendar.reminder_due,ai.usage.limit_reminder",
            string.Join(",", NotificationCategoryKeys.Required));
    }

    [Theory]
    [InlineData(
        NotificationEventTypes.NoteDerivedCompleted,
        NotificationCategoryKeys.NotesSummaryReady)]
    [InlineData(
        NotificationEventTypes.NoteTranscriptionAttention,
        NotificationCategoryKeys.NotesTranscriptionAttention)]
    [InlineData(
        NotificationEventTypes.NoteDerivedAttention,
        NotificationCategoryKeys.NotesOrganizingReview)]
    [InlineData(
        NotificationEventTypes.UploadAttentionDigest,
        NotificationCategoryKeys.UploadsAttentionDigest)]
    public void EventTypes_MapToStableCategoryKeys(string eventType, string expected)
    {
        Assert.Equal(expected, NotificationCategories.ForEventType(eventType));
    }

    [Fact]
    public void TaskAndCalendarEvents_MapToStableCategoryKeys()
    {
        Assert.Equal(
            NotificationCategoryKeys.CalendarTaskCompleted,
            NotificationCategories.ForEventType(NotificationEventTypes.TaskCompleted));
        Assert.Equal(
            NotificationCategoryKeys.CalendarReminderDue,
            NotificationCategories.ForEventType(NotificationEventTypes.CalendarReminderDue));
        Assert.Equal(
            NotificationEventTypes.Test,
            NotificationCategories.ForEventType(NotificationEventTypes.Test));
    }

    [Fact]
    public void UploadAttentionDigest_IsSupportedByItsUploadFailureProducer()
    {
        Assert.Contains(
            NotificationEventTypes.UploadAttentionDigest,
            NotificationEventTypes.All);
        Assert.Contains(
            NotificationCategoryKeys.UploadsAttentionDigest,
            NotificationCategories.ProducibleKeys);
        Assert.Contains(
            NotificationCategoryKeys.UploadsAttentionDigest,
            NotificationCategories.AllKeys);
    }

    [Fact]
    public void AiUsageReminder_MapsToItsOwnEnabledDeviceCategory()
    {
        Assert.Contains(NotificationEventTypes.AiUsageLimitReminder, NotificationEventTypes.All);
        Assert.Equal(NotificationCategoryKeys.AiUsageLimitReminder,
            NotificationCategories.ForEventType(NotificationEventTypes.AiUsageLimitReminder));
        Assert.Contains(NotificationCategoryKeys.AiUsageLimitReminder,
            NotificationCategories.ProducibleKeys);
        Assert.True(NotificationPreferencePolicy.IsCategoryEnabled(
            NotificationEventTypes.AiUsageLimitReminder,
            taskCompleted: false,
            noteTranscriptionCompleted: false,
            noteDerivedCompleted: false,
            calendarReminder: false));
    }

    [Fact]
    public void Q06AttentionCategories_ReuseExistingDevicePreferenceToggles()
    {
        Assert.False(NotificationPreferencePolicy.IsCategoryEnabled(
            NotificationEventTypes.NoteTranscriptionAttention,
            taskCompleted: true,
            noteTranscriptionCompleted: false,
            noteDerivedCompleted: true,
            calendarReminder: true));
        Assert.True(NotificationPreferencePolicy.IsCategoryEnabled(
            NotificationEventTypes.NoteTranscriptionAttention,
            taskCompleted: false,
            noteTranscriptionCompleted: true,
            noteDerivedCompleted: false,
            calendarReminder: false));

        Assert.False(NotificationPreferencePolicy.IsCategoryEnabled(
            NotificationEventTypes.NoteDerivedAttention,
            taskCompleted: true,
            noteTranscriptionCompleted: true,
            noteDerivedCompleted: false,
            calendarReminder: true));
        Assert.True(NotificationPreferencePolicy.IsCategoryEnabled(
            NotificationEventTypes.NoteDerivedCompleted,
            taskCompleted: false,
            noteTranscriptionCompleted: false,
            noteDerivedCompleted: true,
            calendarReminder: false));
    }

    [Fact]
    public void ScanPolicy_OnlyEmitsAttentionForTranscriptionAndSummaryForDerivedResults()
    {
        var now = DateTimeOffset.Parse("2026-11-28T00:00:00Z");
        var owner = Guid.NewGuid();
        var succeeded = AsrState(owner, "Succeeded", now);
        var needsAttention = AsrState(owner, "Failed", now);
        var derivedSucceeded = DerivedState(owner, "Succeeded", now);
        derivedSucceeded.Coverage = derivedSucceeded.Coverage with { Complete = true };
        var derivedAttention = DerivedState(owner, "Failed", now);
        var watermark = now.AddMinutes(-1);

        Assert.Null(NotificationScanPolicy.ForTranscription(succeeded, watermark));

        var attention = Assert.IsType<NotificationEventDraft>(
            NotificationScanPolicy.ForTranscription(needsAttention, watermark));
        Assert.Equal(NotificationEventTypes.NoteTranscriptionAttention, attention.EventType);
        Assert.Equal(
            NotificationCategoryKeys.NotesTranscriptionAttention,
            NotificationCategories.ForEventType(attention.EventType));

        var summary = Assert.IsType<NotificationEventDraft>(
            NotificationScanPolicy.ForDerived(
                derivedSucceeded,
                watermark,
                NoteTranscriptionNotificationState.Processing,
                completeResultValidated: true));
        Assert.Equal(NotificationEventTypes.NoteDerivedCompleted, summary.EventType);
        Assert.Equal(
            NotificationCategoryKeys.NotesSummaryReady,
            NotificationCategories.ForEventType(summary.EventType));
        Assert.Contains("仍在处理中", summary.Body, StringComparison.Ordinal);

        var complete = Assert.IsType<NotificationEventDraft>(
            NotificationScanPolicy.ForDerived(
                derivedSucceeded,
                watermark,
                NoteTranscriptionNotificationState.Succeeded,
                completeResultValidated: true));
        Assert.Equal(NotificationEventTypes.NoteDerivedCompleted, complete.EventType);
        Assert.Equal("笔记处理完成", complete.Title);
        Assert.Contains("均已完成", complete.Body, StringComparison.Ordinal);

        var noTranscription = Assert.IsType<NotificationEventDraft>(
            NotificationScanPolicy.ForDerived(
                derivedSucceeded,
                watermark,
                completeResultValidated: true));
        Assert.Contains("整理结果已生成", noTranscription.Body, StringComparison.Ordinal);

        var processing = Assert.IsType<NotificationEventDraft>(
            NotificationScanPolicy.ForDerived(
                derivedSucceeded,
                watermark,
                NoteTranscriptionNotificationState.Processing,
                completeResultValidated: true));
        Assert.Contains("仍在处理中", processing.Body, StringComparison.Ordinal);

        var review = Assert.IsType<NotificationEventDraft>(
            NotificationScanPolicy.ForDerived(derivedAttention, watermark));
        Assert.Equal(NotificationEventTypes.NoteDerivedAttention, review.EventType);
        Assert.Equal(
            NotificationCategoryKeys.NotesOrganizingReview,
            NotificationCategories.ForEventType(review.EventType));
    }

    [Fact]
    public void CompletedSummary_OpensTheNoteSummaryAndAttentionOpensProcessing()
    {
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var summary = NotificationEventDrafts.NoteDerivedCompleted(runId, noteId, versionId);
        var attention = NotificationEventDrafts.NoteDerivedAttention(
            runId, noteId, versionId, revision: Guid.NewGuid());

        Assert.Equal(
            $"/native-notes/processing?noteId={noteId:D}&runId={runId:D}",
            summary.DetailUrl);
        Assert.Equal(
            $"/native-notes/processing?noteId={noteId:D}&version={versionId:D}&runId={runId:D}",
            attention.DetailUrl);
    }

    [Fact]
    public void ScanPolicy_DoesNotReplayTasksAtOrBeforeTheWatermark()
    {
        var now = DateTimeOffset.Parse("2026-11-28T00:00:00Z");
        var owner = Guid.NewGuid();
        var asr = AsrState(owner, "Succeeded", now);
        var derived = DerivedState(owner, "Succeeded", now);

        Assert.Null(NotificationScanPolicy.ForTranscription(asr, now));
        Assert.Null(NotificationScanPolicy.ForDerived(derived, now.AddMinutes(1)));
        Assert.Null(NotificationScanPolicy.ForTranscription(asr, now.AddTicks(-1)));
        derived.Coverage = derived.Coverage with { Complete = true };
        Assert.NotNull(NotificationScanPolicy.ForDerived(
            derived, now.AddTicks(-1), completeResultValidated: true));
    }

    [Fact]
    public void ScanPolicy_AttentionDedupeKeyIsStablePerRevision()
    {
        var now = DateTimeOffset.Parse("2026-11-28T00:00:00Z");
        var owner = Guid.NewGuid();
        var first = AsrState(owner, "Failed", now);
        var second = AsrState(owner, "Failed", now);
        second.Request = first.Request;
        second.Revision = first.Revision;

        var left = NotificationScanPolicy.ForTranscription(first, now.AddMinutes(-1));
        var right = NotificationScanPolicy.ForTranscription(second, now.AddMinutes(-1));

        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.Equal(left.DedupeKey, right.DedupeKey);
    }

    internal static NoteAsrState AsrState(
        Guid owner,
        string stepStatus,
        DateTimeOffset updatedAt)
    {
        var taskId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        return new NoteAsrState
        {
            Owner = owner,
            Request = new StartNoteAsrRequest(taskId, owner, versionId, null),
            Fingerprint = "fingerprint",
            NoteId = Guid.NewGuid(),
            InputSha256 = "input",
            ManifestSha256 = "manifest",
            CreatedAt = updatedAt.AddMinutes(-1),
            UpdatedAt = updatedAt,
            Steps =
            [
                new NoteAsrStep
                {
                    Index = 0,
                    Path = "recordings/0.wav",
                    Sha256 = "sha",
                    Samples = 16000,
                    Attempts = [new NoteAsrAttempt { Status = stepStatus }]
                }
            ]
        };
    }

    internal static NoteDerivedTaskState DerivedState(
        Guid owner,
        string stepStatus,
        DateTimeOffset updatedAt)
    {
        var taskId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        return new NoteDerivedTaskState
        {
            Owner = owner,
            Request = new StartNoteDerivedTaskRequest(
                taskId,
                owner,
                versionId,
                null,
                new NoteDerivedGenerationConsent(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "https://example.invalid",
                    true)),
            Fingerprint = "fingerprint",
            NoteId = Guid.NewGuid(),
            InputSha256 = "input",
            ManifestSha256 = "manifest",
            CreatedAt = updatedAt.AddMinutes(-1),
            UpdatedAt = updatedAt,
            Plan = null!,
            Steps =
            [
                new NoteDerivedStepState
                {
                    Key = "complete-record",
                    Kind = NoteDerivedStepKind.RecordSynthesis,
                    Attempts = [new NoteDerivedAttemptState { Status = stepStatus }]
                }
            ]
        };
    }
}
