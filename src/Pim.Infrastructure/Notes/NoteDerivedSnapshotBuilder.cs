using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteDerivedSnapshotBuild(
    NoteDerivedInputSnapshot Snapshot,
    bool AwaitingAsr);

/// <summary>
/// Rebuilds the exact derived source snapshot from the immutable material version. The service uses
/// this before every start; the worker reuses it to materialize transcripts once an ASR task becomes
/// complete, without ever sending provider calls while dependencies are pending.
/// </summary>
public sealed class NoteDerivedSnapshotBuilder(
    PimDbContext db,
    NoteMaterialUploadStore materials,
    NoteAsrTaskStore asrTasks,
    IOptions<NoteDerivedAudioContextOptions> audioOptions)
{
    internal async Task<NoteDerivedSnapshotBuild> BuildAsync(Guid owner,
        NoteMaterialVersionDto version, string inputSha, string manifestSha,
        Guid? asrTaskId, bool waitForAsr, bool allowIncompleteAsr, CancellationToken ct,
        bool allowAudioContext = false,
        NoteDerivedOrganizationConfiguration? organization = null,
        AiModelInputCapabilityDto? inputCapabilities = null)
    {
        using var document = JsonDocument.Parse(version.InputJson);
        var input = document.RootElement;
        var note = input.GetProperty("note");
        var noteTitle = note.GetProperty("title").GetString() ?? "未命名笔记";
        var textBlocks = new List<NoteDerivedTextInput>();
        var imageOccurrences = new List<(int Ordinal, Guid BlockId, string Path, string Kind,
            string ContentType, string? InkRevisionSha256, string? InkJson)>();
        var issues = new List<NoteDerivedIssueDto>();
        var blockOrdinal = 0;
        foreach (var block in note.GetProperty("blocks").EnumerateArray())
        {
            var ordinal = blockOrdinal++;
            var blockId = block.GetProperty("id").GetGuid();
            var kind = block.GetProperty("kind").GetString();
            if (kind == "markdown")
            {
                var text = block.GetProperty("text").GetString() ?? "";
                textBlocks.Add(new(ordinal, blockId, text));
                continue;
            }
            if (kind == "photo")
            {
                var assetId = block.GetProperty("assetId").GetGuid();
                var extension = block.GetProperty("mimeType").GetString() switch
                {
                    "image/jpeg" => "jpg",
                    "image/png" => "png",
                    "image/webp" => "webp",
                    _ => "bin"
                };
                imageOccurrences.Add((ordinal, blockId,
                    $"assets/{assetId:D}.{extension}", "Photo",
                    block.GetProperty("mimeType").GetString() ?? "application/octet-stream",
                    null, null));
                continue;
            }
            if (kind == "ink")
            {
                var ink = block.GetProperty("ink");
                var inkRevisionSha256 = NoteMaterialManifestValidator.Hash(ink.GetRawText());
                var path = $"assets/{blockId:D}-{inkRevisionSha256}.png";
                imageOccurrences.Add((ordinal, blockId, path, "InkPreview", "image/png",
                    inkRevisionSha256, ink.GetRawText()));
            }
        }

        var markdownFiles = version.Upload.Files.Where(x => x.Kind == "Markdown").ToArray();
        var noteMarkdown = "";
        if (markdownFiles.Length != 1)
        {
            issues.Add(new("markdown_file_missing",
                $"固定材料必须恰有一个 Markdown 文件，实际为 {markdownFiles.Length} 个"));
        }
        else
        {
            try
            {
                using var markdownBytes = new MemoryStream();
                await materials.ReadFileAsync(owner, version.Upload.VersionId, markdownFiles[0].Index,
                    markdownBytes, ct);
                noteMarkdown = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false,
                    throwOnInvalidBytes: true).GetString(markdownBytes.ToArray());
            }
            catch (DecoderFallbackException)
            {
                issues.Add(new("markdown_utf8_invalid", "固定 document.md 不是有效 UTF-8",
                    markdownFiles[0].Path));
            }
            catch (DomainException error)
            {
                issues.Add(new("markdown_unreadable",
                    "无法读取固定 document.md 或实际摘要已变化：" + error.Message,
                    markdownFiles[0].Path));
            }
            catch (IOException error)
            {
                issues.Add(new("markdown_unreadable",
                    "读取固定 document.md 时发生 I/O 错误：" + error.Message,
                    markdownFiles[0].Path));
            }
        }

        var images = new List<NoteDerivedImageInput>();
        var imageFiles = version.Upload.Files.Where(x => x.Kind is "Photo" or "InkPreview")
            .ToDictionary(x => x.Path, StringComparer.Ordinal);
        foreach (var occurrence in imageOccurrences.OrderBy(x => x.Ordinal))
        {
            var beforeText = textBlocks.Where(text => text.Ordinal < occurrence.Ordinal)
                .OrderByDescending(text => text.Ordinal).FirstOrDefault()?.Text;
            var afterText = textBlocks.Where(text => text.Ordinal > occurrence.Ordinal)
                .OrderBy(text => text.Ordinal).FirstOrDefault()?.Text;
            if (!imageFiles.TryGetValue(occurrence.Path, out var file))
            {
                issues.Add(new("image_missing", "固定原稿声明的图片不存在于材料清单",
                    occurrence.Path, occurrence.BlockId.ToString("D")));
                continue;
            }
            if (file.Kind != occurrence.Kind)
                issues.Add(new("image_kind_mismatch", "图片材料类型与固定正文块类型不一致",
                    occurrence.Path, occurrence.BlockId.ToString("D")));
            var source = new NoteDerivedImageInput(occurrence.Ordinal, file.Index, file.Path,
                file.Kind, file.Sha256, file.SizeBytes, occurrence.ContentType,
                occurrence.BlockId.ToString("D"), beforeText, afterText,
                occurrence.InkRevisionSha256);
            if (inputCapabilities?.Status == "documented" &&
                inputCapabilities.MaxImagePixels is > 0 &&
                !string.IsNullOrWhiteSpace(inputCapabilities.ImageTokenEstimatorId))
            {
                try
                {
                    var bytes = await materials.ReadImageBytesAsync(owner,
                        version.Upload.VersionId, file.Index, ct);
                    var adaptation = NoteDerivedImageAdapter.Build(file.Kind,
                        occurrence.ContentType, bytes, occurrence.InkJson, inputCapabilities);
                    images.Add(source with
                    {
                        WidthPixels = adaptation.WidthPixels,
                        HeightPixels = adaptation.HeightPixels,
                        EncodedOrigin = adaptation.EncodedOrigin,
                        Views = adaptation.Views.Select(view => view.View).ToArray()
                    });
                }
                catch (NoteDerivedImageAdaptationException error)
                {
                    issues.Add(new(error.Code, error.Message, occurrence.Path,
                        occurrence.BlockId.ToString("D")));
                }
                catch (DomainException error)
                {
                    issues.Add(new(error.ErrorCode == 40901 ? "image_source_mismatch" :
                        "image_unreadable", "无法读取固定图片来源：" + error.Message,
                        occurrence.Path, occurrence.BlockId.ToString("D")));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or
                    UnauthorizedAccessException)
                {
                    issues.Add(new("image_unreadable", "读取固定图片来源失败：" + error.Message,
                        occurrence.Path, occurrence.BlockId.ToString("D")));
                }
            }
            else
            {
                images.Add(source);
            }
        }
        var referencedPaths = imageOccurrences.Select(occurrence => occurrence.Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var file in imageFiles.Values.Where(file => !referencedPaths.Contains(file.Path)))
            issues.Add(new("image_unmapped", "图片文件未对应固定原稿中的照片/手写块", file.Path));

        var recordings = input.GetProperty("recordings").GetArrayLength();
        var audio = new List<NoteDerivedAudioInput>();
        NoteAsrState? persistedAsr = null;
        if (allowAudioContext && recordings > 0 && asrTaskId is { } audioTaskId)
            persistedAsr = await asrTasks.ReadAsync(owner, audioTaskId, ct);
        if (allowAudioContext && recordings > 0)
        {
            var audioBuild = await BuildAudioContextAsync(owner, version, persistedAsr, ct);
            audio.AddRange(audioBuild.Items);
            issues.AddRange(audioBuild.Issues);
        }
        var transcripts = new List<NoteDerivedTranscriptInput>();
        Guid? asrRevision = null;
        var awaitingAsr = false;
        if (recordings == 0)
        {
            if (asrTaskId is not null)
                issues.Add(new("asr_unexpected", "零录音材料不应绑定 ASR 任务，请移除后重试"));
        }
        else if (asrTaskId is null)
        {
            if (!allowAudioContext || audio.Count == 0)
                issues.Add(new("asr_required", "材料包含录音，必须先完成同一固定版本的 ASR 任务"));
        }
        else
        {
            var asr = persistedAsr ?? await asrTasks.ReadAsync(owner, asrTaskId.Value, ct);
            asr.Speakers = (await asrTasks.ReadSpeakersAsync(owner, asr.NoteId, ct)).ToList();
            asrRevision = asr.Revision;
            var sourceMatches = asr.Request.VersionId == version.Upload.VersionId &&
                asr.InputSha256 == inputSha && asr.ManifestSha256 == manifestSha;
            if (!sourceMatches)
                issues.Add(new("asr_source_mismatch", "ASR 任务不属于当前固定材料版本或摘要不一致"));
            var phase = NoteAsrTaskStore.Describe(asr).Phase;
            var actualSteps = asr.Steps.OrderBy(x => x.Index).ToArray();
            if (!allowAudioContext && phase != "Succeeded" && waitForAsr && sourceMatches &&
                phase is "Queued" or "Running")
                awaitingAsr = true;
            else if (!allowAudioContext && phase != "Succeeded" && !allowIncompleteAsr)
                issues.Add(new("asr_unavailable",
                    $"ASR 当前未提供可用结果，状态为 {phase}；整理链路不会以空转写继续，请恢复 ASR 后重试"));

            if (!awaitingAsr && phase == "Succeeded" && sourceMatches)
            {
                List<NoteAsrStep> expectedSteps;
                try
                {
                    expectedSteps = NoteAsrPlan.BuildPersistedPlan(version, asr);
                }
                catch (DomainException error)
                {
                    expectedSteps = [];
                    issues.Add(new("asr_plan_invalid", "无法从固定材料重建完整 ASR 片段计划：" + error.Message));
                }
                if (actualSteps.Length != expectedSteps.Count)
                    issues.Add(new("asr_segment_set_mismatch",
                        $"ASR 任务包含 {actualSteps.Length} 片，固定材料应有 {expectedSteps.Count} 片；禁止遗漏或复用其他片段"));
                for (var index = 0; index < Math.Min(actualSteps.Length, expectedSteps.Count); index++)
                {
                    var expected = expectedSteps[index];
                    var actual = actualSteps[index];
                    if (actual.Index != expected.Index ||
                        actual.RecordingId != expected.RecordingId ||
                        actual.RecordingSegment != expected.RecordingSegment ||
                        actual.ChunkIndex != expected.ChunkIndex ||
                        actual.FileIndex != expected.FileIndex ||
                        !string.Equals(actual.Path, expected.Path, StringComparison.Ordinal) ||
                        !string.Equals(actual.Sha256, expected.Sha256, StringComparison.Ordinal) ||
                        actual.SourceOffset != expected.SourceOffset ||
                        actual.RecordingOffset != expected.RecordingOffset ||
                        actual.TimelineOffset != expected.TimelineOffset ||
                        actual.Samples != expected.Samples ||
                        !NoteAsrPlan.SameSources(actual, expected))
                        issues.Add(new("asr_segment_plan_mismatch",
                            "ASR 片段身份、来源文件、偏移或样本范围与固定材料重建计划不一致",
                            actual.Path, StepKey: $"asr:{actual.Index:D5}"));
                }

                await AddTranscriptsAsync();
            }

            async Task AddTranscriptsAsync()
            {
                var requestIds = actualSteps.Select(x => x.Current.RequestId).ToArray();
                var logs = await db.AiRequestLogs.AsNoTracking()
                    .Where(x => x.UserId == owner && x.Purpose == "ai.asr-call" &&
                        x.SourceObjectType == "native-note-asr-task" &&
                        x.SourceObjectId == asrTaskId.Value.ToString() &&
                        x.ClientRequestId.HasValue && requestIds.Contains(x.ClientRequestId.Value))
                    .ToDictionaryAsync(x => x.ClientRequestId!.Value, ct);
                var proofAttempt = asr.AttemptId is { } attemptId
                    ? await db.NoteAsrAttempts.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct)
                    : null;
                var evidenceBySegment = proofAttempt is null
                    ? []
                    : await NoteAsrAcceptedEvidence.LoadAsync(db, owner, proofAttempt, asr, ct);
                var logIds = logs.Values.Select(x => x.Id).ToArray();
                var audioRows = await db.AiCallAudio.AsNoTracking()
                    .Where(x => logIds.Contains(x.LogId))
                    .ToListAsync(ct);
                var audioByLog = audioRows.GroupBy(x => x.LogId)
                    .ToDictionary(group => group.Key, group => group.ToArray());
                foreach (var step in actualSteps)
                {
                    var attempt = step.Current;
                    if (evidenceBySegment.TryGetValue(step.Index, out var proof))
                    {
                        if (proof.RecordingId != step.RecordingId ||
                            proof.RecordingSegment != step.RecordingSegment ||
                            proof.ChunkIndex != step.ChunkIndex ||
                            proof.SourceFileIndex != step.FileIndex ||
                            proof.SourceSha256 != step.Sha256 ||
                            proof.SourceOffsetSamples != step.SourceOffset ||
                            proof.Samples != step.Samples ||
                            string.IsNullOrWhiteSpace(proof.ResultText))
                        {
                            issues.Add(new("asr_evidence_mismatch",
                                "本地/Batch 成功证据与固定分片身份、来源或覆盖范围不一致",
                                step.Path, StepKey: $"asr:{step.Index:D5}"));
                            continue;
                        }
                        NoteAsrTranscriptProjection.EnsureCurrentFromAcceptedResult(step, proof.ResultText,
                            proof.CoverageJson, proof.Id, attempt.RequestId, proof.Id,
                            receiptKind: proof.ReceiptKind, providerHandle: proof.ProviderHandle);
                        transcripts.Add(new(transcripts.Count, step.Index, step.RecordingId,
                            step.RecordingSegment, step.ChunkIndex, step.FileIndex, step.Path,
                            step.Sha256, step.SourceOffset, step.Samples,
                            step.DisplayedTranscript ?? proof.ResultText, null,
                            proof.Id, proof.ReceiptKind, proof.ProviderHandle, step.RecordingOffset,
                            step.TimelineOffset, NoteAsrPlan.ToSourceSpans(step),
                            MachineText: proof.ResultText,
                            Sentences: NoteAsrTranscriptProjection.ToDerived(step, asr.Speakers)));
                        continue;
                    }
                    if (attempt.Status != "Succeeded" || attempt.LogId is null)
                    {
                        issues.Add(new("asr_segment_incomplete", "ASR 分片尚未成功完整",
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                    if (!logs.TryGetValue(attempt.RequestId, out var receipt) ||
                        receipt.Id != attempt.LogId || receipt.Status != "succeeded" ||
                        receipt.ResponseText is null ||
                        receipt.ModelProfileId != asr.Request.Consent?.ModelId ||
                        receipt.ModelRevision != asr.Request.Consent?.ModelRevision ||
                        !string.Equals(receipt.ModelEndpoint, asr.Request.Consent?.Endpoint,
                            StringComparison.Ordinal))
                    {
                        issues.Add(new("asr_receipt_mismatch",
                            "ASR 成功片段缺少可核对结果，或回执的类型、模型、revision、地址与固定任务不一致",
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                    if (!audioByLog.TryGetValue(receipt.Id, out var storedAudio) ||
                        storedAudio.Length != 1)
                    {
                        issues.Add(new("asr_audio_missing", "ASR 成功片段没有唯一可核对的原音频",
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                    var audio = storedAudio[0];
                    var expectedFormat = step.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat;
                    var expectedName = NoteAsrProviderAudioReader.FileName(
                        $"segment-{step.Index + 1:D5}", expectedFormat);
                    if (audio.Name != expectedName || audio.Format != expectedFormat ||
                        step.ProviderAudioSha256 is { } providerSha && providerSha != audio.Sha256)
                    {
                        issues.Add(new("asr_audio_mismatch",
                            "ASR 请求音频名称、格式、样本大小或 SHA-256 不一致",
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                    try
                    {
                        var expectedBytes = await NoteAsrProviderAudioReader.ReadPersistedAsync(owner,
                            version.Upload.VersionId, step, materials,
                            NoteAsrPlan.BudgetOrDefault(asr.SamplesPerCall), ct);
                        var expectedHash = Convert.ToHexString(SHA256.HashData(expectedBytes))
                            .ToLowerInvariant();
                        if (expectedBytes.Length != audio.SizeBytes ||
                            !string.Equals(expectedHash, audio.Sha256, StringComparison.Ordinal))
                        {
                            issues.Add(new("asr_audio_fingerprint_mismatch",
                                "ASR 请求片段摘要与固定材料重新生成的真实片段不一致",
                                step.Path, StepKey: $"asr:{step.Index:D5}"));
                            continue;
                        }
                    }
                    catch (DomainException error)
                    {
                        issues.Add(new("asr_audio_unreadable",
                            "无法从固定材料重新核对 ASR 片段：" + error.Message,
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                    NoteAsrTranscriptProjection.EnsureCurrentFromAcceptedResult(step, receipt.ResponseText,
                        MimoTranscriptParser.CreateCoverageJson(receipt.ResponseText,
                            step.Samples / (double)NoteAsrPlan.SampleRate), receipt.Id, attempt.RequestId,
                        logId: receipt.Id);
                    transcripts.Add(new(transcripts.Count, step.Index, step.RecordingId,
                        step.RecordingSegment, step.ChunkIndex, step.FileIndex, step.Path,
                        step.Sha256, step.SourceOffset, step.Samples,
                        step.DisplayedTranscript ?? receipt.ResponseText, receipt.Id,
                        RecordingOffsetSamples: step.RecordingOffset,
                        TimelineOffsetSamples: step.TimelineOffset,
                        SourceSpans: NoteAsrPlan.ToSourceSpans(step),
                        MachineText: receipt.ResponseText,
                        Sentences: NoteAsrTranscriptProjection.ToDerived(step, asr.Speakers)));
                }
            }

            if (!allowAudioContext && asr.Steps.Count == 0)
                issues.Add(new("asr_segment_missing", "ASR 任务没有可核对片段"));
        }

        var snapshot = new NoteDerivedInputSnapshot(owner, version.Upload.NoteId,
            version.Upload.VersionId, asrTaskId,
            asrRevision, inputSha, manifestSha, noteTitle, noteMarkdown, textBlocks, transcripts,
            images, issues)
        {
            Audio = audio,
            OrganizationMode = organization?.Mode ?? NoteOrganizationMode.Auto,
            OrganizationInstruction = organization?.Instruction ?? string.Empty,
            StructuredOutput = organization is not null,
            InputCapabilities = inputCapabilities,
            DocumentFileIndex = markdownFiles.Length == 1 ? markdownFiles[0].Index : null,
            DocumentSha256 = markdownFiles.Length == 1 ? markdownFiles[0].Sha256 : null
        };
        return new(snapshot, awaitingAsr);
    }

    private async Task<AudioBuild> BuildAudioContextAsync(Guid owner,
        NoteMaterialVersionDto version, NoteAsrState? persistedAsr, CancellationToken ct)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var items = new List<NoteDerivedAudioInput>();
        var files = version.Upload.Files.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var identities = new HashSet<(Guid RecordingId, long TimelineOffset, long Samples)>();
        var configured = audioOptions.Value;
        var maxBytes = Math.Clamp(configured.MaxTotalBytes, 1024,
            NoteDerivedAudioContextOptions.HardMaxTotalBytes);
        var maxSlices = NoteDerivedAudioContext.MaxSlices *
            Math.Clamp(configured.MaxBatches, 1, NoteDerivedAudioContextOptions.HardMaxBatches);
        long totalBytes = 0;
        var ordinal = 0;
        var sliceLimitReached = false;
        var overBudget = false;
        List<NoteAsrStep> steps;
        try
        {
            steps = persistedAsr is null
                ? NoteAsrPlan.Build(version)
                : NoteAsrPlan.BuildPersistedPlan(version, persistedAsr);
        }
        catch (DomainException error)
        {
            return new([], [new("audio_context_invalid",
                "无法从固定材料重建录音样本时间轴：" + error.Message)]);
        }

        foreach (var step in steps)
        {
            if (items.Count >= maxSlices)
            {
                sliceLimitReached = true;
                break;
            }
            var sources = NoteAsrPlan.SourcesOrLegacy(step);
            var sourceSpans = NoteAsrPlan.ToSourceSpans(step);
            var filesMatch = sources.All(source => files.TryGetValue(source.Path, out var file) &&
                file.Index == source.FileIndex && file.Kind == "AudioChunk" &&
                file.Sha256 == source.Sha256 &&
                System.IO.Path.GetExtension(file.Path).Equals(NoteAudioFormats.Extension(source.Format),
                    StringComparison.OrdinalIgnoreCase) &&
                NoteMaterialManifestValidator.IsDigest(file.Sha256));
            if (!filesMatch || sourceSpans.Count == 0)
            {
                issues.Add(new("audio_context_invalid",
                    "固定录音逻辑片段的来源文件、样本范围或摘要无效", step.Path));
                continue;
            }

            var size = NoteDerivedAudioContext.ByteSize(step.Samples);
            if (!identities.Add((step.RecordingId, step.TimelineOffset, step.Samples)))
            {
                issues.Add(new("audio_context_duplicate",
                    "固定录音上下文包含重复逻辑片段", step.Path));
                continue;
            }
            items.Add(new(ordinal++, step.RecordingId, step.RecordingSegment, step.ChunkIndex,
                step.FileIndex, step.Path, step.Sha256, step.SourceOffset, step.Samples, size,
                NoteDerivedAudioContext.Name(step.RecordingId, step.RecordingSegment,
                    step.ChunkIndex, step.SourceOffset, step.Samples),
                step.RecordingOffset, step.TimelineOffset, sourceSpans));
            totalBytes = checked(totalBytes + size);
            if (totalBytes > maxBytes)
            {
                overBudget = true;
                break;
            }
        }

        if (sliceLimitReached)
            issues.Add(new("audio_slice_limit",
                $"原始录音需要超过 {maxSlices} 个上下文片段；未截断、未发送"));
        if (overBudget)
            issues.Add(new("audio_total_budget_exceeded",
                $"原始录音上下文合计超过任务总预算 {maxBytes} 字节；未截断、未发送"));
        if (items.Count == 0 && issues.Count == 0)
            issues.Add(new("audio_context_unavailable",
                "固定材料包含录音，但没有可读取的原始音频上下文；未发送音频"));

        // Only read the fixed files after the metadata budget is known to be admissible.
        if (issues.Count == 0)
        {
            foreach (var path in items.SelectMany(x => x.SourceSpans ?? [])
                         .Select(x => x.SourcePath).Distinct(StringComparer.Ordinal))
            {
                var file = files[path];
                try
                {
                    await materials.VerifyAudioFileAsync(owner, version.Upload.VersionId,
                        file.Index, ct);
                }
                catch (DomainException error)
                {
                    issues.Add(new("audio_context_unreadable",
                        "无法读取固定原始录音，未发送音频上下文：" + error.Message, path));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or
                    UnauthorizedAccessException)
                {
                    issues.Add(new("audio_context_unreadable",
                        "无法读取固定原始录音，未发送音频上下文", path));
                }
            }
        }
        return new(items, NoteDerivedCoverage.DistinctIssues(issues));
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "application/octet-stream"
    };

    private sealed record AudioBuild(IReadOnlyList<NoteDerivedAudioInput> Items,
        IReadOnlyList<NoteDerivedIssueDto> Issues);
}
