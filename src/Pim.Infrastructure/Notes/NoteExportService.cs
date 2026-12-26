using System.Security.Cryptography;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;

namespace Pim.Infrastructure.Notes;

public sealed class NoteExportUnavailableException(string message) : Exception(message);

public sealed class NoteExportService(
    NoteMaterialUploadStore materials,
    NoteDerivedService derived,
    NoteDerivedSnapshotBuilder snapshots,
    NoteProcessingService processing,
    NoteAsrService asr,
    NoteAsrTaskStore asrTasks,
    ICurrentUserService user)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int AsrPageSize = 20;

    public async Task<NoteExportOptionsDto> OptionsAsync(Guid noteId, CancellationToken ct)
    {
        var snapshot = await ReadSnapshotAsync(noteId, ct);
        await VerifySnapshotAsync(snapshot, NoteExportSections.Ordered, ct);
        return new(noteId, snapshot.Title, snapshot.Version.Upload.VersionId, SnapshotId(snapshot),
            NoteExportSections.Ordered.Select(key => snapshot.Sections[key].Option).ToArray());
    }

    public async Task<NoteExportFile> ExportAsync(Guid noteId, NoteExportRequest? request,
        CancellationToken ct)
    {
        if (request is null)
            throw new DomainException(40001, "导出请求无效");
        var sections = ValidateRequest(request);
        var snapshot = await ReadSnapshotAsync(noteId, ct);
        if (!string.Equals(request.SnapshotId, SnapshotId(snapshot), StringComparison.Ordinal))
            throw Changed();
        foreach (var key in sections)
            if (!snapshot.Sections[key].Option.Available)
                throw new NoteExportUnavailableException(snapshot.Sections[key].Option.UnavailableReason
                    ?? "所选内容暂不可导出");

        var selected = sections.Select(key => snapshot.Sections[key].Content!).ToArray();
        var references = NoteExportRenderer.ImageReferences(selected);
        var fileByPath = snapshot.Version.Upload.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var images = new List<NoteExportImage>(references.Count);
        foreach (var path in references)
        {
            if (!IsSafeAssetPath(path) || !fileByPath.TryGetValue(path, out var file) ||
                file.Kind is not ("Photo" or "InkPreview"))
                throw new NoteExportUnavailableException("所选内容引用的图片资源缺失或无效，请先修复笔记材料");
            try
            {
                using var bytes = new MemoryStream(checked((int)Math.Min(file.SizeBytes, int.MaxValue)));
                await materials.ReadFileAsync(snapshot.Owner, snapshot.Version.Upload.VersionId,
                    file.Index, bytes, ct);
                images.Add(new(path, NoteMaterialUploadStore.ContentType(path), bytes.ToArray()));
            }
            catch (DomainException error) when (error.ErrorCode is 40401 or 40901)
            {
                throw new NoteExportUnavailableException("所选内容引用的图片资源无法读取，请刷新笔记后重试");
            }
            catch (IOException)
            {
                throw new NoteExportUnavailableException("所选内容引用的图片资源读取失败，请刷新笔记后重试");
            }
        }

        await VerifySnapshotAsync(snapshot, sections, ct);
        return NoteExportRenderer.Render(noteId, snapshot.Title, request.Format, selected, images);
    }

    private async Task<ExportSnapshot> ReadSnapshotAsync(Guid noteId, CancellationToken ct)
    {
        var owner = user.UserId ?? throw new DomainException(40101, "请先登录");
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        var version = await materials.GetCurrentAsync(owner, noteId, ct);
        var built = await snapshots.BuildAsync(owner, version,
            NoteMaterialManifestValidator.Hash(version.InputJson),
            NoteMaterialManifestValidator.Hash(version.ManifestJson),
            asrTaskId: null, waitForAsr: false, allowIncompleteAsr: true, ct, allowAudioContext: false);
        var title = built.Snapshot.NoteTitle;
        var sectionContent = new Dictionary<string, SectionSnapshot>(StringComparer.Ordinal)
        {
            [NoteExportSections.Original] = new(
                Available(NoteExportSections.Original, version.Upload.VersionId),
                new(NoteExportSections.Original, "原始笔记", built.Snapshot.NoteMarkdown, false, 0, 0))
        };

        var artifacts = await derived.ListArtifactsAsync(noteId, ct);
        var heads = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var (key, kind, displayTitle) in new[]
                 {
                     (NoteExportSections.Summary, NoteDerivedArtifactKind.CompleteRecord, "总结"),
                     (NoteExportSections.Overview, NoteDerivedArtifactKind.IndependentAnalysis, "概览")
                 })
        {
            var artifact = artifacts.SingleOrDefault(item => item.Kind == kind);
            var headVersionId = artifact?.HeadVersionId;
            heads[key] = headVersionId;
            if (artifact is null || headVersionId is null)
            {
                sectionContent[key] = new(Unavailable(key, "尚未生成当前采用的内容"), null);
                continue;
            }
            var versionContent = await derived.GetVersionAsync(artifact.ArtifactId, headVersionId.Value, ct);
            if (!versionContent.IsHead)
                throw Changed();
            if (versionContent.SourceVersionId != version.Upload.VersionId)
            {
                sectionContent[key] = new(Unavailable(key, "该内容基于旧材料版本，当前版本尚无可导出的整理结果"), null);
                continue;
            }
            sectionContent[key] = new(Available(key, headVersionId),
                new(key, displayTitle, versionContent.ContentMarkdown, false, 0, 0));
        }

        Guid? processingRevision = null;
        Guid? processingTaskId = null;
        var processingSnapshotPresent = true;
        Guid? asrTaskId = null;
        Guid? asrRevision = null;
        var sampleRate = 16_000;
        IReadOnlyList<NoteAsrSegmentDto> segments = [];
        try
        {
            var status = await processing.GetAsync(noteId, version.Upload.VersionId, ct);
            processingRevision = status.Asr.TaskCreated ? status.Asr.Revision : null;
            processingTaskId = status.Asr.TaskCreated ? status.Asr.TaskId : null;
            asrTaskId = processingTaskId;
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            processingSnapshotPresent = false;
        }
        if (asrTaskId is null)
            asrTaskId = (await asrTasks.TryReadInitialForVersionAsync(owner,
                version.Upload.VersionId, ct))?.Request.TaskId;
        if (asrTaskId is { } taskId)
        {
            var task = await asr.GetAsync(taskId, ct);
            if (task.NoteId != noteId || task.VersionId != version.Upload.VersionId)
                throw Changed();
            asrRevision = task.Revision;
            sampleRate = task.SampleRate;
            var result = new List<NoteAsrSegmentDto>(task.TotalSegments);
            for (var offset = 0; offset < task.TotalSegments; offset += AsrPageSize)
            {
                var page = await asr.SegmentsAsync(taskId, offset, AsrPageSize, ct);
                result.AddRange(page.Items);
            }
            segments = result;
        }

        var completedSegments = segments.Count(segment => segment.Status == "Succeeded" &&
            !string.IsNullOrWhiteSpace(segment.Transcript));
        if (completedSegments == 0)
        {
            sectionContent[NoteExportSections.Transcript] = new(
                Unavailable(NoteExportSections.Transcript, "尚未生成可导出的转写内容"), null);
        }
        else
        {
            var transcript = BuildTranscript(segments, sampleRate);
            sectionContent[NoteExportSections.Transcript] = new(
                Available(NoteExportSections.Transcript, asrTaskId, segments.Count,
                    completedSegments, segments.Count),
                new(NoteExportSections.Transcript, "转写", transcript,
                    completedSegments < segments.Count, completedSegments, segments.Count));
        }

        return new(owner, title, version, sectionContent, heads, processingSnapshotPresent,
            processingTaskId, processingRevision, asrTaskId, asrRevision);
    }

    private async Task VerifySnapshotAsync(ExportSnapshot snapshot, IReadOnlyList<string> sections,
        CancellationToken ct)
    {
        var current = await materials.GetCurrentAsync(snapshot.Owner, snapshot.Version.Upload.NoteId, ct);
        if (current.Upload.VersionId != snapshot.Version.Upload.VersionId)
            throw Changed();

        var artifacts = await derived.ListArtifactsAsync(snapshot.Version.Upload.NoteId, ct);
        foreach (var key in sections.Where(key => key is NoteExportSections.Summary or NoteExportSections.Overview))
        {
            var kind = key == NoteExportSections.Summary
                ? NoteDerivedArtifactKind.CompleteRecord
                : NoteDerivedArtifactKind.IndependentAnalysis;
            var head = artifacts.SingleOrDefault(item => item.Kind == kind)?.HeadVersionId;
            if (head != snapshot.Heads[key]) throw Changed();
        }
        if (sections.Contains(NoteExportSections.Transcript, StringComparer.Ordinal))
        {
            NoteProcessingStatusDto? currentProcessing = null;
            try
            {
                currentProcessing = await processing.GetAsync(snapshot.Version.Upload.NoteId,
                    snapshot.Version.Upload.VersionId, ct);
            }
            catch (DomainException error) when (error.ErrorCode == 40401)
            {
            }
            var currentProcessingTaskId = currentProcessing?.Asr.TaskCreated == true
                ? currentProcessing.Asr.TaskId
                : null;
            var currentProcessingRevision = currentProcessing?.Asr.TaskCreated == true
                ? currentProcessing.Asr.Revision
                : null;
            if ((currentProcessing is not null) != snapshot.ProcessingSnapshotPresent ||
                currentProcessingTaskId != snapshot.ProcessingTaskId ||
                currentProcessingRevision != snapshot.ProcessingRevision)
                throw Changed();

            var currentAsrTaskId = currentProcessingTaskId;
            if (currentAsrTaskId is null)
                currentAsrTaskId = (await asrTasks.TryReadInitialForVersionAsync(snapshot.Owner,
                    snapshot.Version.Upload.VersionId, ct))?.Request.TaskId;
            if (currentAsrTaskId != snapshot.AsrTaskId)
                throw Changed();

            if (snapshot.AsrTaskId is { } taskId)
            {
                var task = await asr.GetAsync(taskId, ct);
                if (task.Revision != snapshot.AsrRevision)
                    throw Changed();
            }
        }
    }

    private static IReadOnlyList<string> ValidateRequest(NoteExportRequest request)
    {
        if (request.Sections is null || request.Sections.Count is < 1 or > 4)
            throw new DomainException(40001, "至少选择一个板块，最多选择四个板块");
        if (string.IsNullOrEmpty(request.SnapshotId) || request.SnapshotId.Length != 64 ||
            request.SnapshotId.Any(character => !Uri.IsHexDigit(character)))
            throw new DomainException(40001, "导出快照标识无效，请重新读取可用内容");
        if (request.Sections.Any(section => !NoteExportSections.Ordered.Contains(section, StringComparer.Ordinal)) ||
            request.Sections.Distinct(StringComparer.Ordinal).Count() != request.Sections.Count)
            throw new DomainException(40001, "导出板块无效或重复");
        if (request.Format is not ("pdf" or "png" or "markdown"))
            throw new DomainException(40001, "导出格式只支持 pdf、png 或 markdown");
        return NoteExportSections.Ordered.Where(request.Sections.Contains).ToArray();
    }

    private static string SnapshotId(ExportSnapshot snapshot)
    {
        var identity = new
        {
            sourceVersionId = snapshot.Version.Upload.VersionId,
            summaryVersionId = snapshot.Heads[NoteExportSections.Summary],
            overviewVersionId = snapshot.Heads[NoteExportSections.Overview],
            snapshot.ProcessingSnapshotPresent,
            snapshot.ProcessingTaskId,
            snapshot.ProcessingRevision,
            snapshot.AsrTaskId,
            snapshot.AsrRevision
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity, Json)));
    }

    internal static string BuildTranscript(IReadOnlyList<NoteAsrSegmentDto> segments, int sampleRate)
    {
        var markdown = new System.Text.StringBuilder();
        foreach (var segment in segments.OrderBy(segment => segment.Index))
        {
            var sourceSpans = segment.SourceSpans ?? [];
            var start = sourceSpans.Count == 0
                ? segment.TimelineOffsetSamples
                : sourceSpans.Min(span => span.TimelineOffsetSamples);
            var end = sourceSpans.Count == 0
                ? start + segment.Samples
                : sourceSpans.Max(span => span.TimelineOffsetSamples + span.Samples);
            markdown.Append("### ").Append(FormatTime(start, sampleRate))
                .Append("–").AppendLine(FormatTime(end, sampleRate));
            if (!string.IsNullOrWhiteSpace(segment.Transcript)) markdown.AppendLine(segment.Transcript.Trim());
            else markdown.Append("> 转写未完成（").Append(segment.Status).AppendLine("）");
            markdown.AppendLine();
        }
        return markdown.ToString();
    }

    private static string FormatTime(long samples, int sampleRate)
    {
        if (sampleRate <= 0) sampleRate = 16_000;
        var duration = TimeSpan.FromSeconds((double)samples / sampleRate);
        return duration.TotalHours >= 1
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{(long)Math.Floor(duration.TotalHours):00}:{duration.Minutes:00}:{duration.Seconds:00}")
            : duration.ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsSafeAssetPath(string path) => path.StartsWith("assets/", StringComparison.Ordinal) &&
        !path.Split('/').Any(segment => segment is "." or "..") && !path.Contains('\\') &&
        !path.StartsWith("/", StringComparison.Ordinal);

    private static NoteExportSectionOptionDto Available(string key, Guid? versionId,
        int itemCount = 0, int completed = 0, int total = 0) =>
        new(key, true, null, versionId, total > 0 && completed < total, itemCount, completed, total);

    private static NoteExportSectionOptionDto Unavailable(string key, string reason) =>
        new(key, false, reason, null, false, 0, 0, 0);

    private static DomainException Changed() =>
        new(40901, "导出期间笔记内容发生变化，请重新读取后再生成");

    private sealed record SectionSnapshot(NoteExportSectionOptionDto Option, NoteExportSectionContent? Content);
    private sealed record ExportSnapshot(Guid Owner, string Title, NoteMaterialVersionDto Version,
        IReadOnlyDictionary<string, SectionSnapshot> Sections, IReadOnlyDictionary<string, Guid?> Heads,
        bool ProcessingSnapshotPresent, Guid? ProcessingTaskId, Guid? ProcessingRevision,
        Guid? AsrTaskId, Guid? AsrRevision);
}
