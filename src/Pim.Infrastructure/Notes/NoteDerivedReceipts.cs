using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Core.Ai;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteDerivedReceiptContext(
    IReadOnlyDictionary<Guid, AiRequestLogEntity> LogsById,
    IReadOnlyDictionary<Guid, IReadOnlyList<AiRequestLogEntity>> LogsByRequestId,
    IReadOnlyDictionary<string, NoteDerivedVersionDto> VersionsByStep,
    IReadOnlyDictionary<Guid, AiCallAudioEntity> AudioByLogId,
    NoteAsrState? Asr,
    NoteAsrAttemptEntity? Attempt,
    AiModelProfileEntity? AsrModel,
    IReadOnlyDictionary<int, NoteAsrSegmentEvidenceEntity> AcceptedEvidence);

internal static class NoteDerivedReceipts
{
    internal static bool IsSingleCall(string planVersion, NoteDerivedStepState step) =>
        step.SingleCall || string.Equals(planVersion, "note-derived-v9", StringComparison.Ordinal) &&
        step.Kind == NoteDerivedStepKind.RecordSynthesis &&
        (step.Images.Count > 0 || step.Audio.Count > 0);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static NoteDerivedTaskReceiptDto Build(
        NoteDerivedTaskState state,
        IReadOnlyList<NoteDerivedActualImage> actualImages,
        IReadOnlySet<Guid> completedTranscriptReceiptIds,
        NoteDerivedReceiptContext context,
        IReadOnlyList<NoteDerivedIssueDto> issues)
    {
        var allIssues = NoteDerivedCoverage.DistinctIssues(issues);
        var verifications = new Dictionary<string, StepVerification>(StringComparer.Ordinal);
        var evidence = new List<NoteDerivedEvidence>();
        var audioBatched = state.Steps.Any(x =>
            x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        var textBatched = state.Steps.Any(x => x.Kind == NoteDerivedStepKind.TextEvidence);

        foreach (var step in state.Steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var verification = VerifyVisionStep(state, step, context, actualImages, allIssues);
            verifications[step.Key] = verification;
            if (verification.Binding is { Verified: true, AiCallLogId: { } logId } &&
                context.LogsById.TryGetValue(logId, out var log) &&
                !string.IsNullOrWhiteSpace(log.ResponseText))
                evidence.Add(new(step.Key, logId, log.ResponseText, step.Images));
        }

        foreach (var step in state.Steps.Where(x =>
                     x.Kind == NoteDerivedStepKind.AudioBatchEvidence)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var verification = VerifyAudioBatchStep(state, step, context, allIssues);
            verifications[step.Key] = verification;
            if (verification.Binding is { Verified: true, AiCallLogId: { } logId } &&
                context.LogsById.TryGetValue(logId, out var log) &&
                !string.IsNullOrWhiteSpace(log.ResponseText))
                evidence.Add(new(step.Key, logId, log.ResponseText, []));
        }

        foreach (var step in state.Steps.Where(x =>
                     x.Kind == NoteDerivedStepKind.TextEvidence)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var verification = VerifyTextBatchStep(state, step, context, allIssues);
            verifications[step.Key] = verification;
            if (verification.Binding is { Verified: true, AiCallLogId: { } logId } &&
                context.LogsById.TryGetValue(logId, out var log) &&
                !string.IsNullOrWhiteSpace(log.ResponseText))
                evidence.Add(new(step.Key, logId, log.ResponseText, []));
        }

        var visionComplete = state.Steps
            .Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence)
            .All(x => verifications.TryGetValue(x.Key, out var verified) &&
                verified.Binding is { Verified: true });
        if (!visionComplete)
            AddIssue(allIssues, "vision_evidence_incomplete",
                "视觉来源没有全部形成可核验的实际输入、输出与图片绑定；完整记录不得标记完成");
        var audioComplete = state.Steps
            .Where(x => x.Kind == NoteDerivedStepKind.AudioBatchEvidence)
            .All(x => verifications.TryGetValue(x.Key, out var verified) &&
                verified.Binding is { Verified: true });
        if (!audioComplete)
            AddIssue(allIssues, "audio_batch_evidence_incomplete",
                "录音批次没有全部形成可核验的实际输入、输出与审计绑定；完整记录不得标记完成");
        var textComplete = state.Steps
            .Where(x => x.Kind == NoteDerivedStepKind.TextEvidence)
            .All(x => verifications.TryGetValue(x.Key, out var verified) &&
                verified.Binding is { Verified: true });
        if (!textComplete)
            AddIssue(allIssues, "text_batch_evidence_incomplete",
                "超限正文批次没有全部形成可核验的原文范围、实际请求与输出绑定；完整记录不得标记完成");

        var record = state.Steps.SingleOrDefault(x => x.Kind == NoteDerivedStepKind.RecordSynthesis);
        if (record is not null)
        {
            var directMultimodal = IsSingleCall(state.Plan.PlanVersion, record);
            var prompt = NoteDerivedPrompts.Record(state.Plan.Input, evidence, audioBatched,
                directMultimodal, textBatched,
                NoteDerivedPrompts.UsesCompactImageInventory(state.Plan.PlanVersion));
            verifications[record.Key] = VerifyTextStep(state, record, context, allIssues, prompt, null,
                actualImages);
        }

        var analysis = state.Steps.SingleOrDefault(x => x.Kind == NoteDerivedStepKind.AnalysisSynthesis);
        if (analysis is not null)
        {
            context.VersionsByStep.TryGetValue(NoteDerivedPrompts.RecordKey, out var recordVersion);
            string? prompt = null;
            if (recordVersion is null || string.IsNullOrWhiteSpace(recordVersion.ContentMarkdown))
                AddIssue(allIssues, "analysis_record_missing",
                    "独立分析缺少可读取的固定完整记录版本，无法核验实际组装输入",
                    stepKey: analysis.Key);
            else
                prompt = NoteDerivedPrompts.Analysis(state.Plan.Input, recordVersion.VersionId,
                    recordVersion.ContentMarkdown, evidence, audioBatched,
                    NoteDerivedPrompts.IncludesRecommendations(state.Plan.PlanVersion), textBatched,
                    NoteDerivedPrompts.UsesCompactImageInventory(state.Plan.PlanVersion));
            verifications[analysis.Key] = VerifyTextStep(state, analysis, context, allIssues, prompt,
                recordVersion?.VersionId, actualImages);
        }

        var transcriptVerifications = new Dictionary<int, StepVerification>();
        foreach (var transcript in state.Plan.Input.Transcripts.OrderBy(x => x.Ordinal))
            transcriptVerifications[transcript.Ordinal] =
                VerifyTranscript(state, transcript, context, allIssues);

        var recordBinding = record is null ? null :
            verifications.GetValueOrDefault(record.Key)?.Binding;
        var analysisBinding = analysis is null ? null :
            verifications.GetValueOrDefault(analysis.Key)?.Binding;
        var recordIssues = record is null
            ? new List<NoteDerivedIssueDto>()
            : IssuesForStep(allIssues, record.Key);
        var analysisIssues = analysis is null
            ? new List<NoteDerivedIssueDto>()
            : IssuesForStep(allIssues, analysis.Key);

        var sources = new List<NoteDerivedSourceReceiptDto>();
        foreach (var block in state.Plan.Input.TextBlocks.OrderBy(x => x.Ordinal))
        {
            var sourceIssues = IssuesForSource(allIssues, block.BlockId.ToString("D"), "document.md",
                    "markdown_")
                .Concat(recordIssues)
                .ToList();
            var bindings = Bindings(recordBinding);
            sources.Add(new(
                $"text:{block.BlockId:D}",
                NoteDerivedSourceKind.TextBlock,
                block.Ordinal,
                block.BlockId,
                null,
                null,
                Digest(block.Text),
                Encoding.UTF8.GetByteCount(block.Text),
                block.Text.Length,
                null,
                SourceStatus(sourceIssues, bindings),
                bindings,
                Distinct(sourceIssues)));
        }

        if (textBatched && state.Plan.Input.DocumentSha256 is { } documentSha256)
        {
            var documentSteps = state.Steps
                .Where(step => step.Kind == NoteDerivedStepKind.TextEvidence)
                .OrderBy(step => step.Key, StringComparer.Ordinal)
                .ToArray();
            var documentBindings = documentSteps
                .Select(step => verifications.GetValueOrDefault(step.Key)?.Binding)
                .Where(binding => binding is not null)
                .Cast<NoteDerivedReceiptBindingDto>()
                .ToArray();
            var documentIssues = documentSteps
                .SelectMany(step => verifications.GetValueOrDefault(step.Key)?.Issues ?? [])
                .Concat(recordIssues)
                .ToArray();
            sources.Add(new(
                "document.md",
                NoteDerivedSourceKind.DocumentMarkdown,
                0,
                null,
                "document.md",
                documentSha256,
                documentSha256,
                Encoding.UTF8.GetByteCount(state.Plan.Input.NoteMarkdown),
                state.Plan.Input.NoteMarkdown.Length,
                null,
                SourceStatus(documentIssues, documentBindings),
                documentBindings,
                Distinct(documentIssues)));
        }

        foreach (var transcript in state.Plan.Input.Transcripts.OrderBy(x => x.Ordinal))
        {
            var stepKey = $"asr:{transcript.Ordinal + 1:D5}";
            var verification = transcriptVerifications[transcript.Ordinal];
            var sourceIssues = IssuesForSource(allIssues, null, transcript.SourcePath, "asr_")
                .Concat(verification.Issues)
                .Concat(recordIssues)
                .ToList();
            var bindings = Bindings(verification.Binding, recordBinding);
            sources.Add(new(
                $"asr:{transcript.Ordinal:D5}",
                NoteDerivedSourceKind.TranscriptSegment,
                transcript.Ordinal,
                null,
                transcript.SourcePath,
                transcript.SourceSha256,
                Digest(transcript.Text),
                44 + transcript.Samples * 2,
                transcript.Text.Length,
                transcript.ReceiptKind,
                SourceStatus(sourceIssues, bindings),
                bindings,
                Distinct(sourceIssues)));
        }

        var batches = new List<NoteDerivedBatchReceiptDto>();
        foreach (var step in state.Steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence ||
                     x.Kind == NoteDerivedStepKind.RecordSynthesis && x.Images.Count > 0)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var verification = verifications[step.Key];
            var rows = verification.Binding?.AiCallLogId is { } logId
                ? actualImages.Where(x => x.LogId == logId).OrderBy(x => x.Index).ToArray()
                : [];
            var binding = verification.Binding;
            var log = binding?.AiCallLogId is { } actualLogId
                ? context.LogsById.GetValueOrDefault(actualLogId)
                : null;
            var bodyReceipt = ReadVisionBodyReceipt(log?.MetadataJson);
            var estimatorIds = step.Images.Select(image => image.View?.ImageTokenEstimatorId)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal).ToArray();
            long? estimatedImageTokens = step.Images.All(image =>
                image.View?.EstimatedImageTokens is not null)
                ? step.Images.Sum(image => image.View!.EstimatedImageTokens)
                : null;
            batches.Add(new(
                step.Key,
                StepStatus(step, verification),
                step.Images.OrderBy(x => x.Ordinal).Select(ImageSourceId)
                    .Distinct(StringComparer.Ordinal).ToArray(),
                step.Images.Count,
                rows.Length,
                binding,
                Distinct(verification.Issues),
                estimatorIds.Length == 1 ? estimatorIds[0] : null,
                estimatedImageTokens,
                log?.PromptTokens,
                log?.CompletionTokens,
                log?.TotalTokens,
                bodyReceipt.Bytes,
                bodyReceipt.Sha256));
        }

        foreach (var image in state.Plan.Input.Images.OrderBy(x => x.Ordinal))
        {
            var imageSteps = state.Steps.Where(step =>
                    (step.Kind == NoteDerivedStepKind.ImageEvidence ||
                        step.Kind == NoteDerivedStepKind.RecordSynthesis && step.Images.Count > 0) &&
                    step.Images.Any(view => view.Ordinal == image.Ordinal))
                .ToArray();
            var imageBindings = imageSteps.Select(step => verifications[step.Key].Binding)
                .Where(binding => binding is not null).Cast<NoteDerivedReceiptBindingDto>().ToArray();
            var imageIssues = allIssues.Where(issue => issue.BlockId is { } issueBlockId
                    ? string.Equals(issueBlockId, image.BlockId, StringComparison.Ordinal)
                    : issue.SourcePath == image.Path)
                .Concat(imageSteps.SelectMany(step => verifications[step.Key].Issues))
                .ToArray();
            Guid? blockId = image.BlockId is { } blockText &&
                Guid.TryParseExact(blockText, "D", out var parsedBlockId) ? parsedBlockId : null;
            sources.Add(new(
                ImageSourceId(image),
                image.Kind == "Photo" ? NoteDerivedSourceKind.Photo : NoteDerivedSourceKind.InkPreview,
                image.Ordinal,
                blockId,
                image.Path,
                image.Sha256,
                null,
                image.SizeBytes,
                null,
                null,
                SourceStatus(imageIssues, imageBindings),
                imageBindings,
                Distinct(imageIssues),
                image.Views.Select(view => new NoteDerivedImageViewReceiptDto(
                    view.ViewId, view.Kind, view.RegionX, view.RegionY, view.RegionWidth,
                    view.RegionHeight, view.WidthPixels, view.HeightPixels, view.ContentType,
                    view.SizeBytes, view.Sha256, view.ImageTokenEstimatorId,
                    view.EstimatedImageTokens, view.SourceSha256,
                    view.InkRevisionSha256, view.AdapterPolicyRevision)).ToArray(),
                image.ContentType,
                image.EncodedOrigin,
                image.BeforeText,
                image.AfterText));
        }

        foreach (var step in state.Steps.Where(x =>
                     x.Kind == NoteDerivedStepKind.AudioBatchEvidence)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var verification = verifications[step.Key];
            var binding = verification.Binding;
            batches.Add(new(
                step.Key,
                StepStatus(step, verification),
                step.Audio.OrderBy(x => x.Ordinal).Select(AudioSourceId).ToArray(),
                0,
                0,
                binding,
                Distinct(verification.Issues)));
        }

        foreach (var step in state.Steps.Where(x =>
                     x.Kind == NoteDerivedStepKind.TextEvidence)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var verification = verifications[step.Key];
            var sourceIds = step.TextRanges.Select(range =>
                $"document.md:{range.Start}:{range.Length}:{range.Sha256}").ToArray();
            var logId = verification.Binding?.AiCallLogId;
            var log = logId is { } actualLogId
                ? context.LogsById.GetValueOrDefault(actualLogId)
                : null;
            var bodyReceipt = ReadVisionBodyReceipt(log?.MetadataJson);
            batches.Add(new(
                step.Key,
                StepStatus(step, verification),
                sourceIds,
                0,
                0,
                verification.Binding,
                Distinct(verification.Issues),
                ProviderRequestBodyBytes: bodyReceipt.Bytes,
                ProviderRequestBodySha256: bodyReceipt.Sha256));
        }

        foreach (var audio in state.Plan.Input.Audio.OrderBy(x => x.Ordinal))
        {
            var audioSteps = state.Steps.Where(step =>
                    step.Kind is NoteDerivedStepKind.AudioBatchEvidence or
                        NoteDerivedStepKind.RecordSynthesis or
                        NoteDerivedStepKind.AnalysisSynthesis &&
                    step.Audio.Any(item => item.Ordinal == audio.Ordinal))
                .ToArray();
            var audioIssues = IssuesForSource(allIssues, null, audio.Path, "audio_")
                .Concat(audioSteps.SelectMany(step =>
                    verifications.GetValueOrDefault(step.Key)?.Issues ?? []))
                .ToArray();
            var audioBindings = audioSteps.Select(step =>
                    verifications.GetValueOrDefault(step.Key)?.Binding)
                .Where(binding => binding is not null)
                .Cast<NoteDerivedReceiptBindingDto>()
                .ToArray();
            sources.Add(new(
                AudioSourceId(audio),
                NoteDerivedSourceKind.AudioSegment,
                audio.Ordinal,
                null,
                audio.Path,
                audio.SourceSha256,
                null,
                audio.SizeBytes,
                null,
                null,
                SourceStatus(audioIssues, audioBindings),
                audioBindings,
                Distinct(audioIssues)));
        }

        var steps = state.Steps.OrderBy(x => x.Kind).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select(step =>
            {
                var verification = verifications.GetValueOrDefault(step.Key) ??
                    Pending(step, "step_receipt_missing", "步骤尚未形成可核验的回执");
                return new NoteDerivedStepReceiptDto(
                    step.Key,
                    NoteDerivedStore.DisplayKind(step.Kind),
                    StepStatus(step, verification),
                    step.Current.RequestId == Guid.Empty ? null : step.Current.RequestId,
                    step.Current.LogId,
                    verification.Binding?.EvidenceId,
                    verification.Binding,
                    Distinct(verification.Issues));
            }).ToArray();

        var planned = state.Plan.Steps.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var states = state.Steps.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var coverage = NoteDerivedCoverage.Reconcile(state.Plan.Input, planned, states, actualImages,
            completedTranscriptReceiptIds, allIssues);
        var consumed = sources.Count > 0 && sources.All(x => x.Status == "Consumed");
        var complete = consumed && coverage.Complete && steps.Length > 0 &&
            steps.All(x => x.Status == "Consumed") && batches.All(x => x.Status == "Consumed");
        return new(
            state.Request.TaskId,
            state.NoteId,
            state.Request.VersionId,
            state.Request.AsrTaskId,
            state.InputSha256,
            state.ManifestSha256,
            NoteDerivedStore.DescribePhase(state),
            complete,
            steps,
            sources,
            batches,
            Distinct(allIssues));
    }

    private static StepVerification VerifyVisionStep(NoteDerivedTaskState state,
        NoteDerivedStepState step,
        NoteDerivedReceiptContext context,
        IReadOnlyList<NoteDerivedActualImage> actualImages,
        ICollection<NoteDerivedIssueDto> allIssues)
    {
        var local = new List<NoteDerivedIssueDto>();
        if (step.Current.Status != "Succeeded")
            return NotSucceeded(step, "vision");

        var expectedPrompt = NoteDerivedPrompts.ImageEvidence(step.Key, step.Images);
        var expectedInput = VisionFingerprint(state, step, expectedPrompt);
        var expectedOutput = step.Current.ResultSha256;
        var log = FindLog(step.Current.LogId, step.Current.RequestId, context);
        if (log is null)
        {
            AddIssue(local, "vision_receipt_missing",
                "视觉步骤标记成功，但找不到与当前尝试对应的实际调用回执", stepKey: step.Key);
            var missing = EmptyBinding("VisionImage", step, expectedInput, expectedOutput);
            AddIssues(allIssues, local);
            return new(step, missing, local, false);
        }

        CheckCommonLog(local, log, state, step.Current.RequestId, NoteDerivedPrompts.VisionPurpose,
            "vision", step.Key);
        if (step.Current.LogId != log.Id)
            AddIssue(local, "vision_log_id_mismatch",
                "视觉步骤保存的调用记录标识与实际回执不一致", stepKey: step.Key);
        if (expectedInput is null || log.InputHash != expectedInput)
            AddIssue(local, "vision_input_mismatch",
                "视觉调用的实际输入指纹与固定提示、模型目标和图片清单不一致", stepKey: step.Key);
        if (!CompleteVisionWireMetadata(log.MetadataJson))
            AddIssue(local, "vision_wire_incomplete",
                "视觉回执缺少 providerAttempted、requestBodyCaptured、responseBodyComplete、imageInputsStored、实际 SDK 请求体摘要或图片 manifest 绑定证据",
                step.Key);
        if (string.IsNullOrWhiteSpace(log.ResponseText))
            AddIssue(local, "vision_output_missing", "视觉成功回执没有可核验正文", step.Key);
        else
        {
            var responseHash = Digest(log.ResponseText);
            if (log.OutputHash != responseHash)
                AddIssue(local, "vision_output_mismatch",
                    "视觉回执的输出摘要与保存正文不一致", stepKey: step.Key);
            if (expectedOutput != responseHash)
                AddIssue(local, "vision_result_mismatch",
                    "视觉步骤保存的结果摘要与实际回执正文不一致", stepKey: step.Key);
            var limit = step.MaxOutputCharacters > 0
                ? step.MaxOutputCharacters : NoteDerivedLimits.MaxEvidenceCharsPerStep;
            if (log.ResponseText.Length > limit)
                AddIssue(local, "vision_output_too_large",
                    "视觉证据超过本批字符预算；未截断", stepKey: step.Key);
        }
        if (!BatchMatchesExactly(step, log.Id, actualImages))
            AddIssue(local, "vision_batch_mismatch",
                "视觉批次的实际图片行与固定计划索引、名称、类型、字节数或 SHA-256 不一致",
                step.Key);

        var verified = local.Count == 0;
        var binding = new NoteDerivedReceiptBindingDto(
            "VisionImage",
            step.Key,
            step.Current.RequestId,
            log.Id,
            null,
            verified ? "Consumed" : "Gap",
            NoteDerivedPrompts.SourceObjectType,
            state.Request.TaskId.ToString("D"),
            log.SourceObjectType,
            log.SourceObjectId,
            expectedInput,
            log.InputHash,
            expectedOutput,
            log.OutputHash,
            verified);
        AddIssues(allIssues, local);
        return new(step, binding, local, verified);
    }

    private static StepVerification VerifyAudioBatchStep(NoteDerivedTaskState state,
        NoteDerivedStepState step,
        NoteDerivedReceiptContext context,
        ICollection<NoteDerivedIssueDto> allIssues)
    {
        var local = new List<NoteDerivedIssueDto>();
        if (step.Current.Status != "Succeeded")
            return NotSucceeded(step, "audio_batch");

        var batchIndex = AudioBatchIndex(step.Key);
        var batchCount = state.Steps.Count(x =>
            x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        var transcripts = state.Plan.Input.Transcripts
            .Where(x => step.TranscriptOrdinals.Contains(x.Ordinal));
        var expectedPrompt = NoteDerivedPrompts.AudioBatch(step.Key, batchIndex, batchCount,
            step.Audio, transcripts);
        var expectedInput = TextFingerprint(state, NoteDerivedPrompts.AudioBatchPurpose,
            expectedPrompt, step.Audio);
        var expectedOutput = step.Current.ResultSha256;
        var log = FindLog(step.Current.LogId, step.Current.RequestId, context);
        if (log is null)
        {
            AddIssue(local, "audio_batch_receipt_missing",
                "录音批次标记成功，但找不到与当前尝试对应的实际调用回执", stepKey: step.Key);
            var missing = EmptyBinding("AudioBatchEvidence", step, expectedInput, expectedOutput);
            AddIssues(allIssues, local);
            return new(step, missing, local, false);
        }

        AddIssues(local, ValidateAudioBatchReceipt(state, step, log));
        if (string.IsNullOrWhiteSpace(log.ResponseText))
            AddIssue(local, "audio_batch_output_missing",
                "录音批次成功回执没有可核验正文", stepKey: step.Key);
        else
        {
            var responseHash = Digest(log.ResponseText);
            if (log.OutputHash != responseHash)
                AddIssue(local, "audio_batch_output_mismatch",
                    "录音批次回执的输出摘要与保存正文不一致", stepKey: step.Key);
            if (expectedOutput != responseHash)
                AddIssue(local, "audio_batch_result_mismatch",
                    "录音批次步骤保存的结果摘要与实际回执正文不一致", stepKey: step.Key);
            var limit = step.MaxOutputCharacters > 0
                ? step.MaxOutputCharacters : NoteDerivedLimits.MaxEvidenceCharsPerStep;
            if (log.ResponseText.Length > limit)
                AddIssue(local, "audio_batch_output_too_large",
                    "录音批次输出超过本批字符预算；未截断", stepKey: step.Key);
        }

        var verified = local.Count == 0;
        var binding = new NoteDerivedReceiptBindingDto(
            "AudioBatchEvidence",
            step.Key,
            step.Current.RequestId,
            log.Id,
            null,
            verified ? "Consumed" : "Gap",
            NoteDerivedPrompts.SourceObjectType,
            state.Request.TaskId.ToString("D"),
            log.SourceObjectType,
            log.SourceObjectId,
            expectedInput,
            log.InputHash,
            expectedOutput,
            log.OutputHash,
            verified);
        AddIssues(allIssues, local);
        return new(step, binding, local, verified);
    }

    private static StepVerification VerifyTextBatchStep(NoteDerivedTaskState state,
        NoteDerivedStepState step,
        NoteDerivedReceiptContext context,
        ICollection<NoteDerivedIssueDto> allIssues)
    {
        var local = new List<NoteDerivedIssueDto>();
        if (step.Current.Status != "Succeeded")
            return NotSucceeded(step, "text_batch");

        AddIssues(local, ValidateTextBatchCoverage(state));
        if (local.Count > 0)
        {
            var missing = EmptyBinding("TextBatchEvidence", step, null,
                step.Current.ResultSha256);
            AddIssues(allIssues, local);
            return new(step, missing, local, false);
        }

        var expectedPrompt = NoteDerivedPrompts.TextBatch(step.Key, state.Plan.Input,
            step.TextRanges);
        var expectedInput = TextBatchInputFingerprint(state, step, expectedPrompt);
        var expectedOutput = step.Current.ResultSha256;
        var log = FindLog(step.Current.LogId, step.Current.RequestId, context);
        if (log is null)
        {
            AddIssue(local, "text_batch_receipt_missing",
                "正文批次标记成功，但找不到与当前尝试对应的实际调用回执", stepKey: step.Key);
            var missing = EmptyBinding("TextBatchEvidence", step, expectedInput, expectedOutput);
            AddIssues(allIssues, local);
            return new(step, missing, local, false);
        }

        AddIssues(local, ValidateTextBatchReceipt(state, step, log));
        if (string.IsNullOrWhiteSpace(log.ResponseText))
            AddIssue(local, "text_batch_output_missing",
                "正文批次成功回执没有可核验正文", stepKey: step.Key);
        else
        {
            var responseHash = Digest(log.ResponseText);
            if (log.OutputHash != responseHash || expectedOutput != responseHash)
                AddIssue(local, "text_batch_output_mismatch",
                    "正文批次保存的输出摘要与实际回执正文不一致", stepKey: step.Key);
            var limit = step.MaxOutputCharacters > 0
                ? step.MaxOutputCharacters : NoteDerivedLimits.MaxEvidenceCharsPerStep;
            if (log.ResponseText.Length > limit)
                AddIssue(local, "text_batch_output_too_large",
                    "正文批次输出超过为完整记录保留的证据预算；未截断", stepKey: step.Key);
        }

        var verified = local.Count == 0;
        var binding = new NoteDerivedReceiptBindingDto(
            "TextBatchEvidence",
            step.Key,
            step.Current.RequestId,
            log.Id,
            null,
            verified ? "Consumed" : "Gap",
            NoteDerivedPrompts.SourceObjectType,
            state.Request.TaskId.ToString("D"),
            log.SourceObjectType,
            log.SourceObjectId,
            expectedInput,
            log.InputHash,
            expectedOutput,
            log.OutputHash,
            verified);
        AddIssues(allIssues, local);
        return new(step, binding, local, verified);
    }

    /// <summary>
    /// Check the incoming result against the receipt and any existing checkpoint. Publication
    /// repeats the verification using the durable checkpoint alone.
    /// </summary>
    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateImageReceipt(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log,
        Guid? pendingLogId = null, string? pendingResultSha256 = null)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var expectedPrompt = NoteDerivedPrompts.ImageEvidence(step.Key, step.Images);
        var expectedInput = VisionFingerprint(state, step, expectedPrompt);
        CheckCommonLog(issues, log, state, step.Current.RequestId,
            NoteDerivedPrompts.VisionPurpose, "vision", step.Key);
        if ((step.Current.LogId ?? pendingLogId) != log.Id)
            AddIssue(issues, "vision_log_id_mismatch",
                "视觉步骤保存的调用记录标识与实际回执不一致", stepKey: step.Key);
        if (expectedInput is null || log.InputHash != expectedInput)
            AddIssue(issues, "vision_input_mismatch",
                "视觉调用的实际输入指纹与固定提示、模型目标和图片清单不一致", stepKey: step.Key);
        if (!CompleteVisionWireMetadata(log.MetadataJson))
            AddIssue(issues, "vision_wire_incomplete",
                "视觉回执缺少 providerAttempted、requestBodyCaptured、responseBodyComplete 或 imageInputsStored 证据",
                step.Key);
        if (string.IsNullOrWhiteSpace(log.ResponseText))
            AddIssue(issues, "vision_output_missing", "视觉成功回执没有可核验正文", stepKey: step.Key);
        else
        {
            var responseHash = Digest(log.ResponseText);
            if (log.OutputHash != responseHash)
                AddIssue(issues, "vision_output_mismatch",
                    "视觉回执的输出摘要与保存正文不一致", stepKey: step.Key);
            if ((pendingResultSha256 ?? step.Current.ResultSha256) != responseHash ||
                step.Current.ResultSha256 is { } checkpoint && checkpoint != responseHash)
                AddIssue(issues, "vision_result_mismatch",
                    "视觉步骤保存的结果摘要与实际回执正文不一致", stepKey: step.Key);
            var limit = step.MaxOutputCharacters > 0
                ? step.MaxOutputCharacters : NoteDerivedLimits.MaxEvidenceCharsPerStep;
            if (log.ResponseText.Length > limit)
                AddIssue(issues, "vision_output_too_large",
                    "视觉证据超过本批字符预算；未截断", stepKey: step.Key);
        }
        return issues;
    }

    /// <summary>
    /// Validates everything about a supposedly successful audio-batch receipt that must hold
    /// before any downstream synthesis call is allowed to consume it. The same checks power
    /// the public receipt verification, so a failure cannot be bypassed by retrying record.
    /// </summary>
    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateAudioBatchReceipt(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log,
        Guid? pendingLogId = null)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var batchIndex = AudioBatchIndex(step.Key);
        var batchCount = state.Steps.Count(x =>
            x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        var transcripts = state.Plan.Input.Transcripts
            .Where(x => step.TranscriptOrdinals.Contains(x.Ordinal));
        var expectedPrompt = NoteDerivedPrompts.AudioBatch(step.Key, batchIndex, batchCount,
            step.Audio, transcripts);
        var expectedInput = TextFingerprint(state, NoteDerivedPrompts.AudioBatchPurpose,
            expectedPrompt, step.Audio);
        CheckCommonLog(issues, log, state, step.Current.RequestId,
            NoteDerivedPrompts.AudioBatchPurpose, "audio_batch", step.Key,
            checkRequestBodyBudget: false);
        if ((step.Current.LogId ?? pendingLogId) != log.Id)
            AddIssue(issues, "audio_batch_log_id_mismatch",
                "录音批次保存的调用记录标识与实际回执不一致", stepKey: step.Key);
        if (log.InputHash != expectedInput)
            AddIssue(issues, "audio_batch_input_mismatch",
                "录音批次调用的实际输入指纹与固定提示、模型目标或音频清单不一致",
                step.Key);
        CheckAudioBatchWire(issues, log, state, step, step.Key);
        return issues;
    }

    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateTextBatchReceipt(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log,
        Guid? pendingLogId = null)
    {
        var issues = new List<NoteDerivedIssueDto>();
        AddIssues(issues, ValidateTextBatchCoverage(state));
        if (issues.Count > 0) return issues;
        var expectedPrompt = NoteDerivedPrompts.TextBatch(step.Key, state.Plan.Input,
            step.TextRanges);
        var expectedInput = TextBatchInputFingerprint(state, step, expectedPrompt);
        CheckCommonLog(issues, log, state, step.Current.RequestId,
            NoteDerivedPrompts.TextBatchPurpose, "text_batch", step.Key,
            checkRequestBodyBudget: false);
        if ((step.Current.LogId ?? pendingLogId) != log.Id)
            AddIssue(issues, "text_batch_log_id_mismatch",
                "正文批次保存的调用记录标识与实际回执不一致", stepKey: step.Key);
        if (log.InputHash != expectedInput)
            AddIssue(issues, "text_batch_input_mismatch",
                "正文批次实际输入指纹与固定 document.md 范围、摘要或模型目标不一致",
                step.Key);
        CheckTextBatchWire(issues, log, state, step);
        return issues;
    }

    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateTextBatchCoverage(
        NoteDerivedTaskState state)
    {
        var steps = state.Steps.Where(step => step.Kind == NoteDerivedStepKind.TextEvidence)
            .OrderBy(step => step.Key, StringComparer.Ordinal).ToArray();
        if (steps.Length == 0) return [];

        var input = state.Plan.Input;
        if (string.IsNullOrWhiteSpace(input.NoteMarkdown) ||
            !NoteMaterialManifestValidator.IsDigest(input.DocumentSha256 ?? string.Empty) ||
            Digest(input.NoteMarkdown) != input.DocumentSha256)
            return [new("text_source_manifest_invalid",
                "正文批次没有与固定 document.md 字节一致的来源摘要", "document.md")];

        var issues = new List<NoteDerivedIssueDto>();
        var ranges = steps.SelectMany(step => step.TextRanges.Select(range =>
                (Step: step, Range: range)))
            .OrderBy(item => item.Range.Start)
            .ThenBy(item => item.Range.Length)
            .ToArray();
        var coveredUntil = 0;
        foreach (var (step, range) in ranges)
        {
            if (range.Start < 0 || range.Length < 1 ||
                range.Start > input.NoteMarkdown.Length - range.Length)
            {
                AddIssue(issues, "text_batch_source_range_invalid",
                    "正文批次范围超出固定 document.md", step.Key);
                continue;
            }
            if (range.Start != coveredUntil)
                AddIssue(issues, "text_batch_source_coverage_gap",
                    "正文批次范围存在重叠或空洞，不能证明完整连续覆盖 document.md",
                    step.Key);
            var end = checked(range.Start + range.Length);
            if ((range.Start > 0 && range.Start < input.NoteMarkdown.Length &&
                 char.IsHighSurrogate(input.NoteMarkdown[range.Start - 1]) &&
                 char.IsLowSurrogate(input.NoteMarkdown[range.Start])) ||
                (end > 0 && end < input.NoteMarkdown.Length &&
                 char.IsHighSurrogate(input.NoteMarkdown[end - 1]) &&
                 char.IsLowSurrogate(input.NoteMarkdown[end])))
                AddIssue(issues, "text_batch_surrogate_split",
                    "正文批次边界拆开了 Unicode surrogate pair", step.Key);
            if (!NoteMaterialManifestValidator.IsDigest(range.Sha256) ||
                Digest(input.NoteMarkdown.Substring(range.Start, range.Length)) != range.Sha256)
                AddIssue(issues, "text_batch_range_hash_mismatch",
                    "正文批次范围摘要与冻结 document.md 原文字节不一致",
                    step.Key);
            coveredUntil = Math.Max(coveredUntil, end);
        }
        if (ranges.Length == 0 || coveredUntil != input.NoteMarkdown.Length)
            AddIssue(issues, "text_batch_source_coverage_incomplete",
                "正文批次没有覆盖固定 document.md 的全部 UTF-16 范围");
        return issues;
    }

    private static void CheckTextBatchWire(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log, NoteDerivedTaskState state, NoteDerivedStepState step)
    {
        var capabilities = state.Plan.Input.InputCapabilities;
        if (capabilities is null || capabilities.ApplicationRequestBodyCeilingBytes <= 0)
        {
            AddIssue(issues, "text_batch_wire_budget_unknown",
                "正文批次回执没有可用的 PIM 实际请求体 ceiling", step.Key);
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(log.MetadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !Flag(root, "providerAttempted") || !Flag(root, "requestBodyCaptured") ||
                !Flag(root, "responseBodyComplete"))
            {
                AddIssue(issues, "text_batch_wire_incomplete",
                    "正文批次回执缺少 providerAttempted、requestBodyCaptured 或 responseBodyComplete 证据",
                    step.Key);
                return;
            }
            var body = ReadVisionBodyReceipt(log.MetadataJson);
            var ceiling = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                    AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
            if (body.Bytes is not { } bytes || bytes <= 0 || bytes > ceiling ||
                body.Sha256 is null)
                AddIssue(issues, "text_batch_wire_body_unverifiable",
                    "正文批次实际序列化 SDK 请求体缺少有效字节数/SHA-256，或超过 profile/PIM ceiling",
                    step.Key);
            var prompt = NoteDerivedPrompts.TextBatch(step.Key, state.Plan.Input,
                step.TextRanges);
            if (!TextRequestSnapshotMatchesExactly(log.RequestMessagesJson, prompt))
                AddIssue(issues, "text_batch_wire_snapshot_mismatch",
                    "正文批次调用快照与固定原文范围、提示或消息数量不一致", step.Key);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
            InvalidDataException or ArgumentOutOfRangeException)
        {
            AddIssue(issues, "text_batch_wire_incomplete",
                "正文批次回执没有可核对的实际 SDK 请求体与消息快照", step.Key);
        }
    }

    private static bool TextRequestSnapshotMatchesExactly(string requestMessagesJson,
        string expectedPrompt)
    {
        try
        {
            using var document = JsonDocument.Parse(requestMessagesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() != 1)
                return false;
            var message = document.RootElement[0];
            return message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("role", out var role) &&
                role.ValueKind == JsonValueKind.String && role.GetString() == "user" &&
                message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String &&
                string.Equals(content.GetString(), expectedPrompt, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Validates a successful synthesis receipt before it may become a candidate version.
    /// Direct-send and recovery paths both call this so a receipt that was tampered with
    /// after the provider call cannot reach AppendGeneratedAsync.
    /// </summary>
    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateSynthesisReceipt(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log,
        string resultText, string? expectedInputHash, Guid? pendingLogId = null)
    {
        var issues = new List<NoteDerivedIssueDto>();
        AddIssues(issues, ValidateSynthesisReceiptIdentity(state, step, log, pendingLogId));
        if (expectedInputHash is null)
            AddIssue(issues, "synthesis_input_missing",
                "无法重建合成步骤的固定输入，不能证明实际发送内容", stepKey: step.Key);
        else if (log.InputHash != expectedInputHash)
            AddIssue(issues, "synthesis_input_mismatch",
                "合成调用的实际输入指纹与固定来源、固定记录版本或模型目标不一致",
                step.Key);
        if (string.IsNullOrWhiteSpace(log.ResponseText))
        {
            AddIssue(issues, "synthesis_output_missing",
                "合成成功回执没有可核验正文", stepKey: step.Key);
            return issues;
        }

        var outputLimit = step.MaxOutputCharacters > 0
            ? Math.Min(step.MaxOutputCharacters, NoteDerivedLimits.MaxDerivedContentCharacters)
            : NoteDerivedLimits.MaxDerivedContentCharacters;
        if (log.ResponseText.Length > outputLimit || resultText.Length > outputLimit)
            AddIssue(issues, "derived_content_too_large",
                $"合成输出超过本步骤 {outputLimit} 字符预算；未截断", stepKey: step.Key);

        var responseHash = Digest(log.ResponseText);
        if (log.OutputHash != responseHash)
            AddIssue(issues, "synthesis_output_mismatch",
                "合成回执的输出摘要与保存正文不一致", stepKey: step.Key);
        if (!string.Equals(log.ResponseText, resultText, StringComparison.Ordinal))
            AddIssue(issues, "synthesis_result_mismatch",
                "合成成功回执正文与本次结果不一致；不生成候选版本", stepKey: step.Key);
        if (step.Current.ResultSha256 is { } checkpoint && checkpoint != Digest(resultText))
            AddIssue(issues, "synthesis_step_result_mismatch",
                "步骤检查点保存的结果摘要与实际成功回执正文不一致", stepKey: step.Key);
        return issues;
    }

    /// <summary>
    /// Reuses the canonical receipt identity checks for synthesis receipts. Recovery may
    /// inspect a bound receipt before deciding whether its non-success status is replayable,
    /// so status verification is optional there; publish always requires success.
    /// </summary>
    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateSynthesisReceiptIdentity(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log,
        Guid? pendingLogId = null, bool requireSucceeded = true)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var purpose = step.Kind == NoteDerivedStepKind.RecordSynthesis
            ? NoteDerivedPrompts.RecordPurpose
            : NoteDerivedPrompts.AnalysisPurpose;
        CheckCommonLog(issues, log, state, step.Current.RequestId, purpose, "synthesis", step.Key,
            requireSucceeded);
        if ((step.Current.LogId ?? pendingLogId) != log.Id)
            AddIssue(issues, "synthesis_log_id_mismatch",
                "合成步骤保存的调用记录标识与实际回执不一致", stepKey: step.Key);
        return issues;
    }

    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateSynthesisImageReceipt(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log,
        IReadOnlyList<NoteDerivedActualImage> actualImages, Guid? pendingLogId = null)
    {
        var issues = new List<NoteDerivedIssueDto>();
        if (step.Kind != NoteDerivedStepKind.RecordSynthesis || step.Images.Count == 0)
        {
            AddIssue(issues, "synthesis_image_plan_invalid",
                "单次多模态图片回执没有对应的固定合成计划", step.Key);
            return issues;
        }

        CheckCommonLog(issues, log, state, step.Current.RequestId,
            NoteDerivedPrompts.RecordPurpose, "synthesis", step.Key,
            checkRequestBodyBudget: false);
        if ((step.Current.LogId ?? pendingLogId) != log.Id)
            AddIssue(issues, "synthesis_image_log_mismatch",
                "单次多模态图片日志与当前合成尝试不一致", step.Key);
        if (!BatchMatchesExactly(step, log.Id, actualImages))
            AddIssue(issues, "synthesis_image_manifest_mismatch",
                "单次多模态调用的实际 AiCallImages 与固定图片视图顺序、摘要、类型或字节数不一致",
                step.Key);
        if (!CompleteVisionWireMetadata(log.MetadataJson))
            AddIssue(issues, "synthesis_image_wire_incomplete",
                "单次多模态回执缺少真实 SDK body 长度、SHA-256 或图片 manifest 绑定证据",
                step.Key);
        else
            CheckRequestBodyBudget(issues, log, state, "synthesis_image", step.Key);

        var rows = actualImages.Where(image => image.LogId == log.Id)
            .OrderBy(image => image.Index)
            .Select(image => new AiCallImageEntity
            {
                Id = image.ImageId,
                LogId = image.LogId,
                Index = image.Index,
                Name = image.Name,
                ContentType = image.ContentType,
                SizeBytes = image.SizeBytes,
                Sha256 = image.Sha256,
                ObjectKey = image.Stored ? "stored" : null,
                ProviderKey = image.Stored ? "stored" : null
            }).ToArray();
        if (rows.Any(image => image.Id == Guid.Empty) ||
            !ImageRequestSnapshotMatchesExactly(log.RequestMessagesJson, rows))
            AddIssue(issues, "synthesis_image_snapshot_mismatch",
                "单次多模态审计快照中的 image_url 引用与实际持久化图片顺序或标识不一致",
                step.Key);
        if (rows.Length == step.Images.Count && rows.All(image => image.Id != Guid.Empty))
        {
            var expectedManifest = AiVisionMaterialService.MaterialBindingHash(log.InputHash, rows);
            if (!MetadataSha256Equals(log.MetadataJson, "visionMaterialManifestHash", expectedManifest) ||
                !MetadataSha256Equals(log.MetadataJson, "providerRequestImageManifestSha256",
                    expectedManifest))
                AddIssue(issues, "synthesis_image_manifest_binding_mismatch",
                    "实际 SDK body 摘要没有绑定这次合成请求的 AiCallImages manifest", step.Key);
        }
        return issues;
    }

    internal static string SynthesisInputFingerprint(NoteDerivedTaskState state,
        NoteDerivedStepState step, string prompt)
    {
        var purpose = step.Kind == NoteDerivedStepKind.RecordSynthesis
            ? NoteDerivedPrompts.RecordPurpose
            : NoteDerivedPrompts.AnalysisPurpose;
        var audioBatched = state.Steps.Any(x =>
            x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        IReadOnlyList<NoteDerivedAudioInput> audio = step.Audio.Count > 0
            ? step.Audio
            : audioBatched ? Array.Empty<NoteDerivedAudioInput>() : state.Plan.Input.Audio;
        return TextFingerprint(state, purpose, prompt, audio, step.Images);
    }

    internal static string AudioBatchInputFingerprint(NoteDerivedTaskState state,
        NoteDerivedStepState step, string prompt) =>
        TextFingerprint(state, NoteDerivedPrompts.AudioBatchPurpose, prompt,
            step.Audio);

    internal static string TextBatchInputFingerprint(NoteDerivedTaskState state,
        NoteDerivedStepState step, string prompt) =>
        TextFingerprint(state, NoteDerivedPrompts.TextBatchPurpose, prompt);

    private static void CheckAudioBatchWire(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log, NoteDerivedTaskState state, NoteDerivedStepState step,
        string stepKey)
    {
        if (step.Audio.Count is < 1 or > NoteDerivedAudioContext.MaxSlices)
        {
            AddIssue(issues, "audio_batch_wire_incomplete",
                "录音批次计划数量无效，不能证明实际发送内容", stepKey);
            return;
        }
        if (step.Audio.Sum(x => x.SizeBytes) > NoteDerivedAudioContext.MaxRawBatchBytes)
        {
            AddIssue(issues, "audio_batch_wire_too_large",
                "录音批次计划超过 PIM 原始媒体资源 ceiling，不能证明未超限发送", stepKey);
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(log.MetadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                AddIssue(issues, "audio_batch_wire_incomplete",
                    "录音批次回执的审计元数据不是对象，不能证明实际发送内容", stepKey);
                return;
            }
            if (!Flag(root, "providerAttempted") || !Flag(root, "requestBodyCaptured") ||
                !Flag(root, "responseBodyComplete"))
                AddIssue(issues, "audio_batch_wire_incomplete",
                    "录音批次回执缺少 providerAttempted、requestBodyCaptured 或 responseBodyComplete 证据",
                    stepKey);
            var encoding = root.TryGetProperty("audioEncoding", out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var referenced = root.TryGetProperty("audioInputsReferenced", out var count) &&
                count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var parsedCount)
                ? parsedCount : -1;
            var hashes = ReadAudioHashes(root);
            var expected = step.Audio.OrderBy(x => x.Ordinal)
                .Select(x => x.SourceSha256).ToArray();
            if (encoding != "sha256-reference" || referenced != expected.Length ||
                hashes is null || hashes.Length != expected.Length ||
                !hashes.SequenceEqual(expected))
                AddIssue(issues, "audio_batch_wire_mismatch",
                    "录音批次回执缺少与固定分片一致的数量、来源摘要或审计编码", stepKey);
            var owner = ParseGuid(root, "audioContextOwnerId");
            var note = ParseGuid(root, "audioContextNoteId");
            var version = ParseGuid(root, "audioContextSourceVersionId");
            if (owner != state.Owner || note != state.NoteId ||
                version != state.Request.VersionId)
                AddIssue(issues, "audio_batch_wire_identity_mismatch",
                    "录音批次的音频上下文没有绑定当前账号、笔记和固定材料版本", stepKey);
            var capabilities = state.Plan.Input.InputCapabilities;
            if (capabilities is null || capabilities.ApplicationRequestBodyCeilingBytes <= 0)
            {
                AddIssue(issues, "audio_batch_wire_budget_unknown",
                    "录音批次回执没有可用的 PIM 实际请求体 ceiling", stepKey);
            }
            else
            {
                var body = ReadVisionBodyReceipt(log.MetadataJson);
                var ceiling = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                    Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                        AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
                if (body.Bytes is not { } bytes || bytes <= 0 || body.Sha256 is null)
                    AddIssue(issues, "audio_batch_wire_incomplete",
                        "录音批次回执缺少实际 SDK 请求体长度或 SHA-256", stepKey);
                else if (bytes > ceiling)
                    AddIssue(issues, "audio_batch_request_body_budget_invalid",
                        $"录音批次实际 SDK 请求体为 {bytes} 字节，超过 profile/PIM ceiling {ceiling}",
                        stepKey);
            }
            if (!AudioRequestSnapshotMatchesExactly(log.RequestMessagesJson, expected.Length))
                AddIssue(issues, "audio_batch_wire_snapshot_mismatch",
                    "录音批次请求快照的 input_audio 数量、顺序或 data 引用与固定分片不一致", stepKey);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            AddIssue(issues, "audio_batch_wire_incomplete",
                "录音批次回执没有可核对的音频审计元数据", stepKey);
        }
    }

    /// <summary>
    /// Fail-closed check for synthesis calls that must not replay raw audio. Missing or
    /// mistyped audit fields are treated as unverifiable, never as zero audio.
    /// </summary>
    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateNoAudioWire(
        AiRequestLogEntity log, string stepKey)
    {
        var issues = new List<NoteDerivedIssueDto>();
        CheckNoAudioWire(issues, log, stepKey);
        return issues;
    }

    internal static IReadOnlyList<NoteDerivedIssueDto> ValidateSynthesisAudioWire(
        NoteDerivedTaskState state, NoteDerivedStepState step, AiRequestLogEntity log)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var audioBatched = state.Steps.Any(x =>
            x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        if (audioBatched)
        {
            // Once long audio is represented by batch evidence, every synthesis call must
            // prove it did not replay raw audio, regardless of any audio copied into the step.
            AddIssues(issues, ValidateNoAudioWire(log, step.Key));
            return issues;
        }
        var audio = step.Audio.Count > 0 ? step.Audio : state.Plan.Input.Audio;
        if (audio.Count > 0)
            CheckAudioWire(issues, log, state, audio, step.Key);
        return issues;
    }

    private static void CheckNoAudioWire(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log, string stepKey)
    {
        try
        {
            using var document = JsonDocument.Parse(log.MetadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                AddIssue(issues, "audio_replayed_in_synthesis",
                    "汇总或分析步骤的审计元数据不是对象，无法证明未重复携带原始音频", stepKey);
                return;
            }
            if (!Flag(root, "providerAttempted") || !Flag(root, "requestBodyCaptured") ||
                !Flag(root, "responseBodyComplete"))
            {
                AddIssue(issues, "audio_replay_unverifiable",
                    "汇总或分析回执缺少 providerAttempted、requestBodyCaptured 或 responseBodyComplete 证据，不能证明未重复携带原始音频",
                    stepKey);
                return;
            }
            if (!root.TryGetProperty("audioInputsReferenced", out var count) ||
                count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var referenced) ||
                referenced != 0)
            {
                AddIssue(issues, "audio_replayed_in_synthesis",
                    "汇总或分析回执没有显式记录 audioInputsReferenced=0，不能证明未重复携带原始音频",
                    stepKey);
                return;
            }
            if (root.TryGetProperty("audioInputsSha256", out var hashValues) &&
                (hashValues.ValueKind != JsonValueKind.Array ||
                 hashValues.GetArrayLength() != 0))
            {
                AddIssue(issues, "audio_replayed_in_synthesis",
                    "汇总或分析回执声明了音频来源摘要，与 audioInputsReferenced=0 矛盾",
                    stepKey);
                return;
            }
            var hasEncoding = root.TryGetProperty("audioEncoding", out var encoding);
            if (hasEncoding && encoding.ValueKind != JsonValueKind.Null)
            {
                AddIssue(issues, "audio_replayed_in_synthesis",
                    "汇总或分析回执仍声明音频编码，不能证明未重复携带原始音频", stepKey);
                return;
            }
            if (!RequestSnapshotHasNoAudioParts(log.RequestMessagesJson))
            {
                AddIssue(issues, "audio_replayed_in_synthesis",
                    "汇总或分析步骤重复携带了原始音频；长录音必须只引用批次证据", stepKey);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            AddIssue(issues, "audio_replay_unverifiable",
                "无法核对汇总步骤是否重复携带原始音频", stepKey);
        }
    }

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.True;

    private static Guid ParseGuid(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        Guid.TryParse(value.GetString(), out var parsed) ? parsed : Guid.Empty;

    private static int AudioBatchIndex(string key)
    {
        var separator = key.LastIndexOf(':');
        return separator >= 0 && int.TryParse(key[(separator + 1)..], out var number)
            ? Math.Max(0, number - 1) : 0;
    }

    /// <summary>
    /// Exact structural check for an audio request snapshot. Text content may mention
    /// reference-like strings; only real input_audio parts count. The part count, order,
    /// and data references must all match what the server intended to send.
    /// </summary>
    internal static bool AudioRequestSnapshotMatchesExactly(string requestMessagesJson,
        int expectedCount)
    {
        if (expectedCount < 0) return false;
        try
        {
            using var document = JsonDocument.Parse(requestMessagesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var index = 0;
            foreach (var message in document.RootElement.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object) return false;
                if (!message.TryGetProperty("content", out var content)) continue;
                if (content.ValueKind == JsonValueKind.String) continue;
                if (content.ValueKind != JsonValueKind.Array) return false;
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) return false;
                    var isAudioPart = part.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String &&
                        string.Equals(type.GetString(), "input_audio", StringComparison.Ordinal);
                    var hasAudio = part.TryGetProperty("input_audio", out var audio);
                    if (!isAudioPart && !hasAudio) continue;
                    if (!isAudioPart || !hasAudio || index >= expectedCount ||
                        audio.ValueKind != JsonValueKind.Object)
                        return false;
                    if (!audio.TryGetProperty("data", out var data) ||
                        data.ValueKind != JsonValueKind.String ||
                        !string.Equals(data.GetString(),
                            $"pim-ai-audio:{index + 1:D5}", StringComparison.Ordinal))
                        return false;
                    if (!audio.TryGetProperty("format", out var format) ||
                        format.ValueKind != JsonValueKind.String ||
                        !string.Equals(format.GetString(), "wav", StringComparison.Ordinal))
                        return false;
                    index++;
                }
            }
            return index == expectedCount;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool ImageRequestSnapshotMatchesExactly(string requestMessagesJson,
        IReadOnlyList<AiCallImageEntity> expected)
    {
        try
        {
            using var document = JsonDocument.Parse(requestMessagesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var index = 0;
            foreach (var message in document.RootElement.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object) return false;
                if (!message.TryGetProperty("content", out var content)) continue;
                if (content.ValueKind == JsonValueKind.String) continue;
                if (content.ValueKind != JsonValueKind.Array) return false;
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) return false;
                    var isImagePart = part.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String &&
                        string.Equals(type.GetString(), "image_url", StringComparison.Ordinal);
                    var hasImage = part.TryGetProperty("image_url", out var image);
                    if (!isImagePart && !hasImage) continue;
                    if (!isImagePart || !hasImage || index >= expected.Count ||
                        image.ValueKind != JsonValueKind.Object ||
                        !image.TryGetProperty("url", out var url) ||
                        url.ValueKind != JsonValueKind.String ||
                        url.GetString() != $"pim-ai-image:{expected[index].Id:D}")
                        return false;
                    index++;
                }
            }
            return index == expected.Count;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool MetadataSha256Equals(string metadataJson, string name, string expected)
    {
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                string.Equals(value.GetString(), expected, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool RequestSnapshotHasNoAudioParts(string requestMessagesJson)
    {
        try
        {
            using var document = JsonDocument.Parse(requestMessagesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (var message in document.RootElement.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object) return false;
                if (!message.TryGetProperty("content", out var content)) continue;
                if (content.ValueKind == JsonValueKind.String) continue;
                if (content.ValueKind != JsonValueKind.Array) return false;
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) return false;
                    if (part.TryGetProperty("input_audio", out _)) return false;
                    if (part.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String &&
                        string.Equals(type.GetString(), "input_audio", StringComparison.Ordinal))
                        return false;
                }
            }
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static StepVerification VerifyTextStep(NoteDerivedTaskState state,
        NoteDerivedStepState step,
        NoteDerivedReceiptContext context,
        ICollection<NoteDerivedIssueDto> allIssues,
        string? expectedPrompt,
        Guid? expectedRecordVersionId,
        IReadOnlyList<NoteDerivedActualImage> actualImages)
    {
        var local = new List<NoteDerivedIssueDto>();
        if (step.Current.Status != "Succeeded")
            return NotSucceeded(step, "synthesis");

        var purpose = step.Kind == NoteDerivedStepKind.RecordSynthesis
            ? NoteDerivedPrompts.RecordPurpose
            : NoteDerivedPrompts.AnalysisPurpose;
        var stage = step.Kind == NoteDerivedStepKind.RecordSynthesis
            ? "RecordSynthesis"
            : "AnalysisSynthesis";
        var expectedInput = expectedPrompt is null ? null :
            SynthesisInputFingerprint(state, step, expectedPrompt);
        var log = FindLog(step.Current.LogId, step.Current.RequestId, context);
        context.VersionsByStep.TryGetValue(step.Key, out var version);
        var structuredOutput = version is not null && IsStructuredVersion(step, version);
        var expectedOutput = structuredOutput
            ? step.Current.ResultSha256
            : version?.ContentSha256 ?? step.Current.ResultSha256;
        if (log is null)
        {
            AddIssue(local, "synthesis_receipt_missing",
                "合成步骤标记成功，但找不到与当前尝试对应的实际调用回执", stepKey: step.Key);
            var missing = EmptyBinding(stage, step, expectedInput, expectedOutput);
            AddIssues(allIssues, local);
            return new(step, missing, local, false);
        }

        CheckCommonLog(local, log, state, step.Current.RequestId, purpose, "synthesis", step.Key,
            checkRequestBodyBudget: step.Images.Count == 0);
        AddIssues(local, ValidateSynthesisAudioWire(state, step, log));
        if (step.Kind == NoteDerivedStepKind.RecordSynthesis && step.Images.Count > 0)
            AddIssues(local, ValidateSynthesisImageReceipt(state, step, log, actualImages));
        if (step.Current.LogId != log.Id)
            AddIssue(local, "synthesis_log_id_mismatch",
                "合成步骤保存的调用记录标识与实际回执不一致", stepKey: step.Key);
        if (expectedInput is null)
            AddIssue(local, "synthesis_input_missing",
                "无法重建合成步骤的固定输入，不能证明实际发送内容", stepKey: step.Key);
        else if (log.InputHash != expectedInput)
            AddIssue(local, "synthesis_input_mismatch",
                "合成调用的实际输入指纹与固定来源、固定记录版本或模型目标不一致",
                step.Key);
        if (version is null)
            AddIssue(local, "synthesis_result_version_missing",
                "合成步骤标记成功，但找不到对应固定结果版本", stepKey: step.Key);
        else
        {
            if (version.GenerationTaskId != state.Request.TaskId ||
                version.SourceVersionId != state.Request.VersionId ||
                version.InputSha256 != state.InputSha256 ||
                version.ManifestSha256 != state.ManifestSha256 ||
                version.AiCallLogId != log.Id ||
                version.ModelProfileId != state.Request.Consent.ModelId ||
                version.ModelRevision != state.Request.Consent.ModelRevision ||
                !string.Equals(version.ModelEndpoint, state.Request.Consent.Endpoint,
                    StringComparison.Ordinal))
                AddIssue(local, "synthesis_result_identity_mismatch",
                    "固定结果版本的来源、调用记录或模型目标与当前任务不一致",
                    step.Key);
            if (step.Kind == NoteDerivedStepKind.AnalysisSynthesis &&
                version.SourceCompleteRecordVersionId != expectedRecordVersionId)
                AddIssue(local, "analysis_record_binding_mismatch",
                    "独立分析结果没有绑定已核验的完整记录固定版本", step.Key);
            if (string.IsNullOrWhiteSpace(log.ResponseText) ||
                !StoredSynthesisMatchesResponse(state, step, version, log.ResponseText))
                AddIssue(local, "synthesis_result_mismatch",
                    "固定结果正文与实际成功回执正文不一致", step.Key);
            if (structuredOutput && version.ContentSha256 != Digest(version.ContentMarkdown))
                AddIssue(local, "synthesis_version_content_hash_mismatch",
                    "固定结果正文摘要与已保存正文不一致", step.Key);
        }
        if (string.IsNullOrWhiteSpace(log.ResponseText))
            AddIssue(local, "synthesis_output_missing", "合成成功回执没有可核验正文", step.Key);
        else
        {
            var responseHash = Digest(log.ResponseText);
            if (log.OutputHash != responseHash)
                AddIssue(local, "synthesis_output_mismatch",
                    "合成回执的输出摘要与保存正文不一致", stepKey: step.Key);
            if (expectedOutput != responseHash)
                AddIssue(local, structuredOutput
                        ? "synthesis_step_result_mismatch"
                        : "synthesis_result_hash_mismatch",
                    structuredOutput
                        ? "步骤检查点保存的结构化模型回执摘要与实际回执不一致"
                        : "固定结果版本摘要与实际成功回执正文不一致",
                    stepKey: step.Key);
        }

        var verified = local.Count == 0;
        var binding = new NoteDerivedReceiptBindingDto(
            stage,
            step.Key,
            step.Current.RequestId,
            log.Id,
            null,
            verified ? "Consumed" : "Gap",
            NoteDerivedPrompts.SourceObjectType,
            state.Request.TaskId.ToString("D"),
            log.SourceObjectType,
            log.SourceObjectId,
            expectedInput,
            log.InputHash,
            expectedOutput,
            log.OutputHash,
            verified);
        AddIssues(allIssues, local);
        return new(step, binding, local, verified);
    }

    private static bool StoredSynthesisMatchesResponse(NoteDerivedTaskState state,
        NoteDerivedStepState step,
        NoteDerivedVersionDto version, string response)
    {
        if (!IsStructuredVersion(step, version))
            return string.Equals(version.ContentMarkdown, response, StringComparison.Ordinal);

        try
        {
            if (step.Kind == NoteDerivedStepKind.RecordSynthesis)
            {
                var directMultimodal = IsSingleCall(state.Plan.PlanVersion, step);
                var singleCall = directMultimodal
                    ? NoteDerivedStructuredOutput.ParseSingleCall(response) : null;
                var record = singleCall?.Record ?? NoteDerivedStructuredOutput.ParseRecord(response);
                var recordMatches = string.Equals(version.ContentMarkdown, record.SummaryMarkdown,
                           StringComparison.Ordinal) &&
                       string.Equals(version.TitleSuggestion, record.Title, StringComparison.Ordinal) &&
                       (version.Tags ?? []).SequenceEqual(record.Tags) &&
                       version.Recommendations is { } recommendations &&
                       recommendations.SequenceEqual(record.Recommendations);
                if (!directMultimodal || !recordMatches) return recordMatches;

                var overview = singleCall!.Overview;
                return version.OverviewHeadline == overview.Headline &&
                       version.OverviewIntroduction == overview.Introduction &&
                       (version.OverviewModules ?? []).SequenceEqual(overview.Modules) &&
                       (version.Recommendations ?? []).SequenceEqual(overview.Recommendations ?? []);
            }

            if (step.Kind == NoteDerivedStepKind.AnalysisSynthesis)
            {
                var overview = NoteDerivedStructuredOutput.ParseOverview(response,
                    requireRecommendations: version.Recommendations is not null);
                return string.Equals(version.ContentMarkdown, overview.Markdown,
                           StringComparison.Ordinal) &&
                       string.Equals(version.OverviewHeadline, overview.Headline,
                           StringComparison.Ordinal) &&
                       string.Equals(version.OverviewIntroduction, overview.Introduction,
                           StringComparison.Ordinal) &&
                       (version.OverviewModules ?? []).SequenceEqual(overview.Modules) &&
                       (version.Recommendations is null
                           ? overview.Recommendations is null
                           : version.Recommendations.SequenceEqual(overview.Recommendations ?? []));
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }

        return false;
    }

    private static bool IsStructuredVersion(NoteDerivedStepState step,
        NoteDerivedVersionDto version) => step.Kind switch
    {
        NoteDerivedStepKind.RecordSynthesis => version.TitleSuggestion is not null ||
            version.Recommendations is not null,
        NoteDerivedStepKind.AnalysisSynthesis => version.OverviewModules is { Count: > 0 } ||
            version.OverviewHeadline is not null ||
            version.Recommendations is not null,
        _ => false
    };

    private static StepVerification VerifyTranscript(NoteDerivedTaskState state,
        NoteDerivedTranscriptInput transcript,
        NoteDerivedReceiptContext context,
        ICollection<NoteDerivedIssueDto> allIssues)
    {
        var stepKey = $"asr:{transcript.Ordinal + 1:D5}";
        var local = new List<NoteDerivedIssueDto>();
        var asrStep = context.Asr?.Steps.SingleOrDefault(x => x.Index == transcript.AsrSegmentIndex);
        if (transcript.EvidenceId is { } evidenceId)
        {
            if (!context.AcceptedEvidence.TryGetValue(transcript.AsrSegmentIndex, out var proof) ||
                proof.Id != evidenceId)
            {
                AddIssue(local, "asr_evidence_missing",
                    "ASR 片段缺少当前 owner、attempt 与固定来源对应的成功证据", stepKey: stepKey);
                var missing = EvidenceBinding(transcript, stepKey, null, null, null);
                AddIssues(allIssues, local);
                return new(new NoteDerivedStepState { Key = stepKey, Kind = NoteDerivedStepKind.RecordSynthesis },
                    missing, local, false);
            }

            var evidenceInput = EvidenceInputFingerprint(state, transcript, proof);
            var machineText = transcript.MachineText ?? transcript.Text;
            var evidenceOutput = Digest(machineText);
            if (proof.OwnerId != state.Owner || proof.TaskId != state.Request.AsrTaskId ||
                proof.VersionId != state.Request.VersionId ||
                context.Attempt is null || proof.AttemptId != context.Attempt.Id)
                AddIssue(local, "asr_owner_or_attempt_mismatch",
                    "ASR 证据不属于当前 owner、任务、固定版本或 attempt", stepKey);
            if (!NoteAsrAcceptedEvidence.MatchesStep(proof,
                    asrStep ?? throw new InvalidDataException("ASR step disappeared")) ||
                proof.RecordingId != transcript.RecordingId ||
                proof.RecordingSegment != transcript.RecordingSegment ||
                proof.ChunkIndex != transcript.ChunkIndex ||
                proof.SourceFileIndex != transcript.SourceFileIndex ||
                proof.SourceSha256 != transcript.SourceSha256 ||
                proof.SourceOffsetSamples != transcript.SourceOffsetSamples ||
                proof.Samples != transcript.Samples ||
                !string.Equals(proof.ResultText, machineText, StringComparison.Ordinal) ||
                !string.Equals(proof.ProviderHandle, transcript.ProviderHandle, StringComparison.Ordinal) ||
                !string.Equals(proof.ReceiptKind, transcript.ReceiptKind, StringComparison.Ordinal))
                AddIssue(local, "asr_evidence_mismatch",
                    "ASR 证据的分片身份、来源范围、提供方或结果与固定快照不一致",
                    stepKey);
            if (proof.ResultSha256 != evidenceOutput)
                AddIssue(local, "asr_output_mismatch",
                    "ASR 证据结果摘要与固定转写正文不一致", stepKey);
            var evidenceVerified = local.Count == 0;
            var evidenceBinding = EvidenceBinding(transcript, stepKey, proof.Id, evidenceInput,
                evidenceOutput, evidenceVerified ? "Consumed" : "Gap", proof.ResultSha256,
                evidenceVerified);
            AddIssues(allIssues, local);
            return new(new NoteDerivedStepState { Key = stepKey, Kind = NoteDerivedStepKind.RecordSynthesis },
                evidenceBinding, local, evidenceVerified);
        }

        var log = FindLog(transcript.LogId, asrStep?.Current.RequestId, context);
        if (log is null)
        {
            AddIssue(local, "asr_receipt_missing",
                "ASR 片段缺少当前 owner、任务、分片与提示词对应的成功回执",
                stepKey);
            var missing = EvidenceBinding(transcript, stepKey, null, null, null);
            AddIssues(allIssues, local);
            return new(new NoteDerivedStepState { Key = stepKey, Kind = NoteDerivedStepKind.RecordSynthesis },
                missing, local, false);
        }

        var expectedInput = AsrFingerprint(state, context.Asr, context.Attempt, context.AsrModel,
            asrStep, context.AudioByLogId.GetValueOrDefault(log.Id), log);
        var logMachineText = transcript.MachineText ?? transcript.Text;
        var expectedOutput = Digest(logMachineText);
        CheckAsrLog(local, log, state, transcript, asrStep, stepKey);
        var audio = context.AudioByLogId.GetValueOrDefault(log.Id);
        var expectedFormat = asrStep?.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat;
        var expectedName = NoteAsrProviderAudioReader.FileName(
            $"segment-{transcript.AsrSegmentIndex + 1:D5}", expectedFormat);
        if (audio is null)
            AddIssue(local, "asr_audio_missing",
                "ASR 成功回执没有唯一可核验的原音频记录", stepKey);
        else if (audio.LogId != log.Id || audio.Name != expectedName ||
                 audio.Format != expectedFormat || audio.SizeBytes <= 0 ||
                 expectedFormat == "wav" && audio.SizeBytes != 44 + transcript.Samples * 2)
            AddIssue(local, "asr_audio_mismatch",
                "ASR 音频记录的名称、格式或样本大小与固定片段不一致", stepKey);
        if (expectedInput is null)
            AddIssue(local, "asr_input_unverifiable",
                "ASR attempt 或原音频记录不完整，无法重建固定请求指纹", stepKey);
        else if (log.InputHash != expectedInput)
            AddIssue(local, "asr_input_mismatch",
                "ASR 实际输入指纹与固定分片、提示词、语言和模型目标不一致",
                stepKey);
        if (string.IsNullOrWhiteSpace(log.ResponseText))
            AddIssue(local, "asr_output_missing", "ASR 成功回执没有可核验正文", stepKey);
        else
        {
            if (!string.Equals(log.ResponseText, logMachineText, StringComparison.Ordinal))
                AddIssue(local, "asr_result_mismatch",
                    "ASR 成功回执正文与固定转写快照不一致", stepKey);
            if (log.OutputHash != expectedOutput)
                AddIssue(local, "asr_output_mismatch",
                    "ASR 成功回执输出摘要与固定转写正文不一致", stepKey);
        }
        var verified = local.Count == 0;
        var binding = EvidenceBinding(transcript, stepKey, null, expectedInput, expectedOutput,
            verified ? "Consumed" : "Gap", log.OutputHash, verified, log);
        AddIssues(allIssues, local);
        return new(new NoteDerivedStepState { Key = stepKey, Kind = NoteDerivedStepKind.RecordSynthesis },
            binding, local, verified);
    }

    private static void CheckCommonLog(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log,
        NoteDerivedTaskState state,
        Guid requestId,
        string purpose,
        string prefix,
        string stepKey,
        bool checkStatus = true,
        bool checkRequestBodyBudget = true)
    {
        if (log.UserId != state.Owner)
            AddIssue(issues, $"{prefix}_owner_mismatch",
                "实际调用回执不属于当前任务 owner", stepKey);
        if (log.ClientRequestId != requestId)
            AddIssue(issues, $"{prefix}_request_mismatch",
                "实际调用回执的 ClientRequestId 与当前步骤尝试不一致", stepKey);
        if (checkStatus && log.Status != "succeeded")
            AddIssue(issues, $"{prefix}_status_mismatch",
                "步骤标记成功，但实际调用回执不是成功状态", stepKey);
        if (log.Purpose != purpose)
            AddIssue(issues, $"{prefix}_purpose_mismatch",
                "实际调用用途与步骤类型不一致", stepKey);
        if (log.SourceObjectType != NoteDerivedPrompts.SourceObjectType ||
            log.SourceObjectId != state.Request.TaskId.ToString("D"))
            AddIssue(issues, $"{prefix}_source_mismatch",
                "实际调用来源对象不是当前派生任务", stepKey);
        if (log.ModelProfileId != state.Request.Consent.ModelId ||
            log.ModelRevision != state.Request.Consent.ModelRevision ||
            !string.Equals(log.ModelEndpoint, state.Request.Consent.Endpoint, StringComparison.Ordinal))
            AddIssue(issues, $"{prefix}_model_mismatch",
                "实际调用模型、revision 或目标地址与固定同意不一致", stepKey);
        if (checkRequestBodyBudget && log.Status == "succeeded")
            CheckRequestBodyBudget(issues, log, state, prefix, stepKey);
    }

    private static void CheckRequestBodyBudget(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log, NoteDerivedTaskState state, string prefix, string stepKey)
    {
        var capabilities = state.Plan.Input.InputCapabilities;
        var applicationLimit = capabilities?.ApplicationRequestBodyCeilingBytes is > 0
            ? capabilities.ApplicationRequestBodyCeilingBytes
            : AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes;
        var ceiling = Math.Min(applicationLimit,
            Math.Min(capabilities?.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
        var body = ReadVisionBodyReceipt(log.MetadataJson);
        if (body.Bytes is not { } bytes || body.Sha256 is null || bytes > ceiling)
            AddIssue(issues, $"{prefix}_request_body_budget_invalid",
                $"实际 SDK 请求体缺少有效字节数/SHA-256，或 {body.Bytes?.ToString() ?? "未知"} 字节超过 profile/PIM ceiling {ceiling}；不能核验本次派发正文",
                stepKey);
    }

    private static void CheckAsrLog(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log,
        NoteDerivedTaskState state,
        NoteDerivedTranscriptInput transcript,
        NoteAsrStep? asrStep,
        string stepKey)
    {
        if (log.UserId != state.Owner)
            AddIssue(issues, "asr_owner_mismatch", "ASR 回执不属于当前任务 owner", stepKey);
        if (asrStep is null || log.ClientRequestId != asrStep.Current.RequestId ||
            transcript.LogId != asrStep.Current.LogId)
            AddIssue(issues, "asr_request_mismatch",
                "ASR 回执的 ClientRequestId 或 LogId 与固定分片尝试不一致", stepKey);
        if (log.Status != "succeeded")
            AddIssue(issues, "asr_status_mismatch",
                "固定分片标记成功，但 ASR 回执不是成功状态", stepKey);
        if (log.Purpose != "ai.asr-call")
            AddIssue(issues, "asr_purpose_mismatch", "ASR 回执用途不是 ai.asr-call", stepKey);
        if (log.SourceObjectType != "native-note-asr-task" ||
            log.SourceObjectId != state.Request.AsrTaskId?.ToString("D"))
            AddIssue(issues, "asr_source_mismatch", "ASR 回执来源不是当前固定 ASR 任务", stepKey);
    }

    private static string? AsrFingerprint(NoteDerivedTaskState state, NoteAsrState? asr,
        NoteAsrAttemptEntity? attempt, AiModelProfileEntity? model, NoteAsrStep? step,
        AiCallAudioEntity? audio, AiRequestLogEntity log)
    {
        if (asr is null || audio is null || string.IsNullOrWhiteSpace(audio.Name) ||
            string.IsNullOrWhiteSpace(audio.Format) || string.IsNullOrWhiteSpace(audio.Sha256) ||
            asr.Request.Consent is not { } consent ||
            consent.ModelId == Guid.Empty || string.IsNullOrWhiteSpace(consent.Endpoint) ||
            string.IsNullOrWhiteSpace(consent.PresetId) || string.IsNullOrWhiteSpace(consent.PresetVersion))
            return null;

        string? promptRevision;
        string? promptSha256;
        if (log.ModelProfileId != consent.ModelId || log.ModelRevision != consent.ModelRevision ||
            log.ModelEndpoint != consent.Endpoint)
            return null;
        if (attempt is not null)
        {
            if (attempt.OwnerId != state.Owner || attempt.TaskId != asr.Request.TaskId ||
                attempt.VersionId != state.Request.VersionId || attempt.ModelId != consent.ModelId ||
                attempt.ModelRevision != consent.ModelRevision || attempt.Endpoint != consent.Endpoint ||
                attempt.PresetId != consent.PresetId || attempt.PresetVersion != consent.PresetVersion ||
                attempt.Language != asr.Request.Language)
                return null;
            promptRevision = attempt.PromptRevision;
            promptSha256 = attempt.PromptSha256;
        }
        else
        {
            // Legacy calls have no routing-attempt snapshot. A matching immutable profile
            // revision pins the prompt configuration; the reconstructed fingerprint must match.
            if (model is null || model.Id != consent.ModelId || model.Revision != consent.ModelRevision)
                return null;
            var prompt = AiAsrPromptTemplate.Normalize(model.AsrPrompt).Snapshot(asr.Request.Language);
            promptRevision = prompt.Revision;
            promptSha256 = prompt.Sha256;
        }
        if (string.IsNullOrWhiteSpace(promptRevision) || string.IsNullOrWhiteSpace(promptSha256))
            return null;

        var request = new
        {
            kind = "asr",
            ModelId = (Guid?)consent.ModelId,
            Language = asr.Request.Language,
            consent,
            Revision = promptRevision,
            promptSha256,
            audio.Name,
            audio.Format,
            audio.Sha256,
            size = audio.SizeBytes
        };
        var hasSourceProvenance = step is not null &&
            (NoteAsrPlan.RequiresSourceAudit(step) || step.ProviderAudioSha256 is not null ||
             step.DecoderVersion is not null || step.ProviderAudioFormat is not null);
        if (!hasSourceProvenance) return Hash(JsonSerializer.Serialize(request, Json));
        var providerAudioFormat = step?.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat;
        if (step is null || !NoteAsrPlan.IsProviderAudioFormat(providerAudioFormat) ||
            string.IsNullOrWhiteSpace(step.ProviderAudioSha256) ||
            step.ProviderAudioSha256 != audio.Sha256 ||
            !NoteMaterialManifestValidator.IsDigest(step.ProviderAudioSha256) ||
            string.IsNullOrWhiteSpace(step.DecoderVersion) ||
            NoteAsrPlan.RequiresSourceAudit(step) &&
            !NoteAsrPlan.HasCompleteSourceAuditMetadata(step))
            return null;

        var providerAudioSha256 = step.ProviderAudioSha256;
        var decoderVersion = step.DecoderVersion;
        var provenance = new NoteAsrAudioCallProvenance(asr.Request.VersionId, asr.InputSha256,
            step.Index, step.RecordingOffset, step.TimelineOffset, step.SourceOffset, step.Samples,
            providerAudioFormat, providerAudioSha256, decoderVersion,
            NoteAsrPlan.ToSourceSpans(step));
        return Hash(JsonSerializer.Serialize(new { request, noteAudioProvenance = provenance }, Json));
    }

    internal static string? VisionFingerprint(NoteDerivedTaskState state,
        NoteDerivedStepState step,
        string prompt)
    {
        var consent = new AiVisionDestinationConsent(state.Request.Consent.ModelId,
            state.Request.Consent.ModelRevision, state.Request.Consent.Endpoint, true);
        return Hash(JsonSerializer.Serialize(new
        {
            kind = "vision",
            sourceObjectType = NoteDerivedPrompts.SourceObjectType,
            sourceObjectId = state.Request.TaskId.ToString("D"),
            purpose = NoteDerivedPrompts.VisionPurpose,
            ModelId = (Guid?)state.Request.Consent.ModelId,
            SystemPrompt = (string?)null,
            Prompt = prompt,
            consent,
            images = step.Images.OrderBy(x => x.Ordinal).Select(x => new
            {
                Name = NoteDerivedPrompts.ImageName(x),
                x.Ordinal,
                x.BlockId,
                source = new { x.Path, x.ContentType, x.Sha256, size = x.SizeBytes },
                view = x.View
            })
        }, Json));
    }

    private static (long? Bytes, string? Sha256) ReadVisionBodyReceipt(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return (null, null);
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var root = document.RootElement;
            long? bytes = root.TryGetProperty("providerRequestBodyBytes", out var size) &&
                size.TryGetInt64(out var parsedSize) && parsedSize > 0 ? parsedSize : null;
            var sha256 = root.TryGetProperty("providerRequestBodySha256", out var digest) &&
                digest.ValueKind == JsonValueKind.String ? digest.GetString() : null;
            return (bytes, sha256 is not null && NoteMaterialManifestValidator.IsDigest(sha256)
                ? sha256 : null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string TextFingerprint(NoteDerivedTaskState state, string purpose, string prompt,
        IReadOnlyList<NoteDerivedAudioInput>? audio = null,
        IReadOnlyList<NoteDerivedImageInput>? images = null)
    {
        var consent = new AiVisionDestinationConsent(state.Request.Consent.ModelId,
            state.Request.Consent.ModelRevision, state.Request.Consent.Endpoint, true);
        if (images is { Count: > 0 })
            return Hash(JsonSerializer.Serialize(new
            {
                kind = "multimodal",
                sourceObjectType = NoteDerivedPrompts.SourceObjectType,
                sourceObjectId = state.Request.TaskId.ToString("D"),
                purpose,
                ModelId = (Guid?)state.Request.Consent.ModelId,
                SystemPrompt = (string?)null,
                Prompt = prompt,
                consent,
                audio = audio?.OrderBy(x => x.Ordinal).Select(x => AudioFingerprintItem(state, x)),
                images = images.OrderBy(x => x.Ordinal).Select(x => new
                {
                    Name = NoteDerivedPrompts.ImageName(x),
                    x.Ordinal,
                    x.BlockId,
                    source = new { x.Path, x.ContentType, x.Sha256, size = x.SizeBytes },
                    view = x.View
                })
            }, Json));
        if (audio is { Count: > 0 })
            return Hash(JsonSerializer.Serialize(new
            {
                kind = "audio",
                sourceObjectType = NoteDerivedPrompts.SourceObjectType,
                sourceObjectId = state.Request.TaskId.ToString("D"),
                purpose,
                ModelId = (Guid?)state.Request.Consent.ModelId,
                SystemPrompt = (string?)null,
                Prompt = prompt,
                consent,
                audio = audio.OrderBy(x => x.Ordinal).Select(x => AudioFingerprintItem(state, x))
            }, Json));
        return Hash(JsonSerializer.Serialize(new
        {
            kind = "text",
            sourceObjectType = NoteDerivedPrompts.SourceObjectType,
            sourceObjectId = state.Request.TaskId.ToString("D"),
            purpose,
            ModelId = (Guid?)state.Request.Consent.ModelId,
            SystemPrompt = (string?)null,
            Prompt = prompt,
            consent
        }, Json));
    }

    private static object AudioFingerprintItem(NoteDerivedTaskState state,
        NoteDerivedAudioInput audio) =>
        audio.SourceSpans is { Count: > 0 }
            ? new
            {
                audio.Name,
                ContentType = "audio/wav",
                audio.SourceSha256,
                audio.Sha256,
                size = audio.SizeBytes,
                OwnerId = state.Owner,
                NoteId = state.NoteId,
                SourceVersionId = state.Request.VersionId,
                audio.RecordingId,
                audio.RecordingSegment,
                audio.ChunkIndex,
                audio.FileIndex,
                audio.SourceOffsetSamples,
                audio.Samples,
                SourcePath = audio.Path,
                audio.RecordingOffsetSamples,
                audio.TimelineOffsetSamples,
                audio.SourceSpans
            }
            : new
            {
                audio.Name,
                ContentType = "audio/wav",
                audio.SourceSha256,
                audio.Sha256,
                size = audio.SizeBytes,
                OwnerId = state.Owner,
                NoteId = state.NoteId,
                SourceVersionId = state.Request.VersionId,
                audio.RecordingId,
                audio.RecordingSegment,
                audio.ChunkIndex,
                audio.FileIndex,
                audio.SourceOffsetSamples,
                audio.Samples,
                SourcePath = audio.Path
            };

    private static void CheckAudioWire(ICollection<NoteDerivedIssueDto> issues,
        AiRequestLogEntity log, NoteDerivedTaskState state,
        IReadOnlyList<NoteDerivedAudioInput> planned, string stepKey)
    {
        if (planned.Count == 0) return;
        try
        {
            using var document = JsonDocument.Parse(log.MetadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                AddIssue(issues, "audio_wire_incomplete",
                    "合成回执的审计元数据不是对象，不能证明实际发送内容", stepKey);
                return;
            }
            if (!Flag(root, "providerAttempted") || !Flag(root, "requestBodyCaptured") ||
                !Flag(root, "responseBodyComplete"))
            {
                AddIssue(issues, "audio_wire_incomplete",
                    "合成回执缺少 providerAttempted、requestBodyCaptured 或 responseBodyComplete 证据",
                    stepKey);
                return;
            }
            var encoding = root.TryGetProperty("audioEncoding", out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var referenced = root.TryGetProperty("audioInputsReferenced", out var count) &&
                count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var parsedCount)
                ? parsedCount : -1;
            var hashes = ReadAudioHashes(root);
            var expected = planned.OrderBy(x => x.Ordinal).Select(x => x.SourceSha256).ToArray();
            if (encoding != "sha256-reference" || referenced != planned.Count ||
                hashes is null || hashes.Length != expected.Length ||
                !hashes.SequenceEqual(expected))
                AddIssue(issues, "audio_wire_incomplete",
                    "合成回执缺少与固定录音清单一致的数量、来源摘要或审计编码证据", stepKey);
            var owner = root.TryGetProperty("audioContextOwnerId", out var ownerValue) &&
                ownerValue.ValueKind == JsonValueKind.String &&
                Guid.TryParse(ownerValue.GetString(), out var parsedOwner) ? parsedOwner : Guid.Empty;
            var note = root.TryGetProperty("audioContextNoteId", out var noteValue) &&
                noteValue.ValueKind == JsonValueKind.String &&
                Guid.TryParse(noteValue.GetString(), out var parsedNote) ? parsedNote : Guid.Empty;
            var version = root.TryGetProperty("audioContextSourceVersionId", out var versionValue) &&
                versionValue.ValueKind == JsonValueKind.String &&
                Guid.TryParse(versionValue.GetString(), out var parsedVersion) ? parsedVersion : Guid.Empty;
            if (owner != state.Owner || note != state.NoteId ||
                version != state.Request.VersionId)
                AddIssue(issues, "audio_wire_identity_mismatch",
                    "合成回执的音频上下文没有绑定当前账号、笔记和固定材料版本", stepKey);
            if (!AudioRequestSnapshotMatchesExactly(log.RequestMessagesJson, planned.Count))
                AddIssue(issues, "audio_wire_mismatch",
                    "合成回执请求快照的 input_audio 数量、顺序或 data 引用与固定录音清单不一致",
                    stepKey);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            AddIssue(issues, "audio_wire_incomplete",
                "合成回执没有可核对的音频审计元数据", stepKey);
        }
    }

    private static string[]? ReadAudioHashes(JsonElement root)
    {
        if (!root.TryGetProperty("audioInputsSha256", out var values) ||
            values.ValueKind != JsonValueKind.Array)
            return null;
        var hashes = new string[values.GetArrayLength()];
        var index = 0;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String) return null;
            var hash = value.GetString();
            if (hash is null) return null;
            hashes[index++] = hash;
        }
        return hashes;
    }

    private static string EvidenceInputFingerprint(NoteDerivedTaskState state,
        NoteDerivedTranscriptInput transcript,
        NoteAsrSegmentEvidenceEntity proof) =>
        Hash(JsonSerializer.Serialize(new
        {
            kind = "asr-segment-evidence",
            taskId = state.Request.AsrTaskId,
            proof.Id,
            proof.AttemptId,
            proof.SegmentIndex,
            proof.RecordingId,
            proof.RecordingSegment,
            proof.ChunkIndex,
            proof.SourceFileIndex,
            proof.SourceSha256,
            proof.SourceOffsetSamples,
            proof.Samples,
            proof.ReceiptKind,
            proof.ProviderHandle,
            transcriptPath = transcript.SourcePath
        }, Json));

    private static NoteDerivedReceiptBindingDto EvidenceBinding(
        NoteDerivedTranscriptInput transcript,
        string stepKey,
        Guid? evidenceId,
        string? expectedInput,
        string? expectedOutput,
        string status = "Gap",
        string? observedOutput = null,
        bool verified = false,
        AiRequestLogEntity? log = null) =>
        new(
            evidenceId is null ? "AsrReceipt" : "AsrEvidence",
            stepKey,
            log?.ClientRequestId ?? (evidenceId is null ? transcript.LogId : null),
            log?.Id,
            evidenceId,
            status,
            log is null ? "note-asr-segment-evidence" : "native-note-asr-task",
            log is null ? evidenceId?.ToString("D") : transcript.LogId is null
                ? null : "native-note-asr-task",
            log?.SourceObjectType,
            log?.SourceObjectId,
            expectedInput,
            log?.InputHash ?? (evidenceId is null ? null : expectedInput),
            expectedOutput,
            observedOutput,
            verified);

    private static AiRequestLogEntity? FindLog(Guid? logId, Guid? requestId,
        NoteDerivedReceiptContext context)
    {
        if (logId is { } id && context.LogsById.TryGetValue(id, out var byId)) return byId;
        if (requestId is not { } request || !context.LogsByRequestId.TryGetValue(request, out var rows))
            return null;
        return rows.OrderBy(x => x.UserId).ThenBy(x => x.Id).FirstOrDefault();
    }

    private static NoteDerivedReceiptBindingDto EmptyBinding(string stage,
        NoteDerivedStepState step,
        string? expectedInput,
        string? expectedOutput) =>
        new(stage, step.Key, step.Current.RequestId, step.Current.LogId, null, "Gap",
            NoteDerivedPrompts.SourceObjectType, null, null, null,
            expectedInput, null, expectedOutput, null, false);

    private static StepVerification NotSucceeded(NoteDerivedStepState step, string prefix)
    {
        var terminal = step.Current.Status is "Failed" or "Blocked" or "Unknown" or "Cancelled";
        var issues = terminal
            ? new List<NoteDerivedIssueDto>
            {
                new(step.Current.ErrorCode ?? $"{prefix}_step_failed",
                    step.Current.ErrorMessage ?? "步骤未成功，不能形成完整回执",
                    StepKey: step.Key)
            }
            : [];
        return new(step, null, issues, false);
    }

    private static StepVerification Pending(NoteDerivedStepState step, string code, string message) =>
        new(step, null,
            step.Current.Status is "Queued" or "Running"
                ? []
                : [new(code, message, StepKey: step.Key)],
            false);

    private static string StepStatus(NoteDerivedStepState step, StepVerification verification)
    {
        if (verification.Verified && verification.Binding is { Verified: true }) return "Consumed";
        if (step.Current.Status is "Queued" or "Running" && verification.Issues.Count == 0)
            return "Pending";
        return "Gap";
    }

    private static string SourceStatus(IReadOnlyCollection<NoteDerivedIssueDto> issues,
        IReadOnlyCollection<NoteDerivedReceiptBindingDto> bindings)
    {
        if (issues.Count > 0 || bindings.Any(x => !x.Verified)) return "Gap";
        if (bindings.Count > 0 && bindings.All(x => x.Verified)) return "Consumed";
        return "Pending";
    }

    private static IReadOnlyList<NoteDerivedReceiptBindingDto> Bindings(
        params NoteDerivedReceiptBindingDto?[] values) =>
        values.Where(x => x is not null).Cast<NoteDerivedReceiptBindingDto>().ToArray();

    private static IReadOnlyList<NoteDerivedIssueDto> IssuesForStep(
        IEnumerable<NoteDerivedIssueDto> issues, string stepKey) =>
        issues.Where(x => x.StepKey == stepKey).ToArray();

    private static IReadOnlyList<NoteDerivedIssueDto> IssuesForSource(
        IEnumerable<NoteDerivedIssueDto> issues,
        string? blockId,
        string? sourcePath,
        string codePrefix) =>
        issues.Where(x =>
            blockId is not null && x.BlockId == blockId ||
            sourcePath is not null && x.SourcePath == sourcePath ||
            x.Code.StartsWith(codePrefix, StringComparison.Ordinal)).ToArray();

    private static bool BatchMatchesExactly(NoteDerivedStepState step,
        Guid logId,
        IReadOnlyList<NoteDerivedActualImage> actual)
    {
        var expected = step.Images.OrderBy(x => x.Ordinal).ToArray();
        var rows = actual.Where(x => x.LogId == logId).OrderBy(x => x.Index).ToArray();
        if (rows.Length != expected.Length) return false;
        for (var index = 0; index < expected.Length; index++)
        {
            var row = rows[index];
            var image = expected[index];
            var view = image.View;
            if (row.Index != index || !row.Stored ||
                row.Name != NoteDerivedPrompts.ImageName(image) ||
                row.Sha256 != (view?.Sha256 ?? image.Sha256) ||
                row.SizeBytes != (view?.SizeBytes ?? image.SizeBytes) ||
                row.ContentType != (view?.ContentType ?? image.ContentType)) return false;
        }
        return true;
    }

    private static bool CompleteVisionWireMetadata(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return Flag(root, "providerAttempted") && Flag(root, "requestBodyCaptured") &&
                Flag(root, "responseBodyComplete") && Flag(root, "imageInputsStored") &&
                PositiveLong(root, "providerRequestBodyBytes") &&
                IsSha256Property(root, "providerRequestBodySha256") &&
                SameSha256(root, "visionMaterialManifestHash",
                    "providerRequestImageManifestSha256");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }

        static bool Flag(JsonElement root, string name) =>
            root.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.True;

        static bool PositiveLong(JsonElement root, string name) =>
            root.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt64(out var value) && value > 0;

        static bool SameSha256(JsonElement root, string leftName, string rightName) =>
            root.TryGetProperty(leftName, out var left) &&
            root.TryGetProperty(rightName, out var right) &&
            left.ValueKind == JsonValueKind.String &&
            right.ValueKind == JsonValueKind.String &&
            IsSha256(left.GetString()) && IsSha256(right.GetString()) &&
            string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);

        static bool IsSha256Property(JsonElement root, string name) =>
            root.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.String && IsSha256(item.GetString());

        static bool IsSha256(string? value)
        {
            if (value is null || value.Length != 64) return false;
            try
            {
                _ = Convert.FromHexString(value);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }

    private static void AddIssue(ICollection<NoteDerivedIssueDto> issues,
        string code,
        string message,
        string? stepKey = null)
    {
        if (issues.Any(x => x.Code == code && x.StepKey == stepKey)) return;
        issues.Add(new(code, message, StepKey: stepKey));
    }

    private static void AddIssues(ICollection<NoteDerivedIssueDto> target,
        IEnumerable<NoteDerivedIssueDto> source)
    {
        foreach (var issue in source) AddIssue(target, issue.Code, issue.Message, issue.StepKey);
    }

    private static IReadOnlyList<NoteDerivedIssueDto> Distinct(
        IEnumerable<NoteDerivedIssueDto> issues) =>
        NoteDerivedCoverage.DistinctIssues(issues);

    private static string ImageSourceId(NoteDerivedImageInput image) => $"image:{image.Ordinal:D4}";
    private static string AudioSourceId(NoteDerivedAudioInput audio) =>
        $"audio:{audio.RecordingId:D}:s{audio.RecordingSegment:D4}:c{audio.ChunkIndex:D6}:" +
        $"o{audio.RecordingOffsetSamples:D012}:t{audio.TimelineOffsetSamples:D012}:n{audio.Samples}";
    private static string Digest(string value) => Hash(value);
    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record StepVerification(
        NoteDerivedStepState Step,
        NoteDerivedReceiptBindingDto? Binding,
        IReadOnlyList<NoteDerivedIssueDto> Issues,
        bool Verified);
}
