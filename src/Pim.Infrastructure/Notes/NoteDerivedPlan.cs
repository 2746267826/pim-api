using System.Text;
using System.Text.Json;
using Pim.Core.Ai;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;

namespace Pim.Infrastructure.Notes;

internal sealed class NoteDerivedPlanner(NoteDerivedAudioContextOptions? audioContext = null)
    : INoteDerivedPlanner
{
    private readonly NoteDerivedAudioContextOptions _audio = audioContext ?? new();

    public NoteDerivedPlan Build(NoteDerivedInputSnapshot input)
    {
        ArgumentNullException.ThrowIfNull(input);
        input = input with { StructuredOutput = true };
        var issues = input.Issues.ToList();
        if (!HasComposedInputBudget(input, issues))
        {
            var blockedCoverage = new NoteDerivedCoverageDto(
                input.TextBlocks.Count, input.Transcripts.Count, 0,
                input.Images.Count(x => x.Kind == "Photo"), 0,
                input.Images.Count(x => x.Kind == "InkPreview"), 0,
                0, 0, false, NoteDerivedCoverage.DistinctIssues(issues));
            return new(NoteDerivedLimits.PlanVersion, input, [], blockedCoverage);
        }

        var steps = new List<NoteDerivedPlanStep>();
        var issueCountBeforeMediaPlanning = issues.Count;
        var batches = BuildImageBatches(input, issues);
        ValidateTranscripts(input.Transcripts, issues);
        ValidateAudio(input.Audio, input.InputCapabilities?.MaxBase64AudioPayloadBytes, issues);
        var imageInputs = batches.SelectMany(batch => batch).ToArray();
        if (issues.Count == issueCountBeforeMediaPlanning &&
            FitsCompleteRecordCall(input, imageInputs))
        {
            var prompt = NoteDerivedPrompts.Record(input, [], directMultimodal: true);
            steps.Add(new(NoteDerivedPrompts.RecordKey, NoteDerivedStepKind.RecordSynthesis,
                [], imageInputs, prompt.Length, input.Audio, SingleCall: true));
            var directCoverage = new NoteDerivedCoverageDto(
                input.TextBlocks.Count, input.Transcripts.Count, input.Transcripts.Count,
                input.Images.Count(x => x.Kind == "Photo"), 0,
                input.Images.Count(x => x.Kind == "InkPreview"), 0,
                imageInputs.Length > 0 ? 1 : 0, 0, false, NoteDerivedCoverage.DistinctIssues(issues));
            return new(NoteDerivedLimits.PlanVersion, input, steps, directCoverage);
        }
        foreach (var (index, images) in batches.Select((value, index) => (index, value)))
        {
            var key = NoteDerivedPrompts.ImageBatchKey(index);
            var prompt = NoteDerivedPrompts.ImageEvidence(key, images);
            steps.Add(new(key, NoteDerivedStepKind.ImageEvidence, [], images, prompt.Length));
        }

        var imageKeys = steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence)
            .Select(x => x.Key).ToArray();
        var audioBatchMode = input.Audio.Count > 0 && !FitsSingleAudioCall(input);
        var audioKeys = new List<string>();
        if (audioBatchMode)
        {
            var audioBatches = BuildAudioBatches(input, issues);
            var coveredTranscripts = audioBatches
                .SelectMany(x => x.TranscriptOrdinals ?? [])
                .ToHashSet();
            var unassigned = input.Transcripts
                .Where(x => !coveredTranscripts.Contains(x.Ordinal))
                .OrderBy(x => x.Ordinal)
                .ToArray();
            if (audioBatches.Count > 0 && unassigned.Length > 0)
            {
                issues.Add(new("audio_transcript_unassigned",
                    $"有 {unassigned.Length} 段成功 ASR 转写无法按录音与时间范围归入任何录音批次；未截断、未发送",
                    unassigned[0].SourcePath));
                audioBatches = [];
            }
            foreach (var batch in audioBatches)
            {
                audioKeys.Add(batch.Key);
                steps.Add(batch);
            }
        }
        var recordPrompt = NoteDerivedPrompts.Record(input, [], audioBatchMode,
            compactImageInventory: true);
        var analysisPrompt = NoteDerivedPrompts.Analysis(input, Guid.Empty, "", [],
            audioBatched: audioBatchMode, compactImageInventory: true);
        var textBatchMode = recordPrompt.Length > NoteDerivedLimits.MaxSynthesisInputChars ||
            !FitsSynthesisRequest(input, recordPrompt,
                audioBatchMode ? [] : input.Audio) ||
            analysisPrompt.Length > NoteDerivedLimits.MaxSynthesisInputChars ||
            !FitsSynthesisRequest(input, analysisPrompt,
                audioBatchMode ? [] : input.Audio);
        var textKeys = new List<string>();
        if (textBatchMode)
        {
            var availableTextBatchSteps = NoteDerivedLimits.MaxEvidenceSteps - steps.Count - 2;
            var textBatches = BuildTextBatches(input, issues, availableTextBatchSteps);
            foreach (var batch in textBatches)
            {
                textKeys.Add(batch.Key);
                steps.Add(batch);
            }
        }
        var usesTextEvidence = textKeys.Count > 0;
        if (!TryAllocateSynthesisOutputBudgets(input, steps, audioBatchMode,
                usesTextEvidence, out var synthesisOutputLimit))
        {
            var budgetIssueCode = steps.Any(step =>
                step.Kind == NoteDerivedStepKind.AudioBatchEvidence)
                ? "audio_evidence_budget_insufficient"
                : usesTextEvidence ? "text_evidence_output_budget_insufficient"
                : steps.Any(step => step.Kind == NoteDerivedStepKind.ImageEvidence)
                    ? "vision_evidence_output_budget_insufficient"
                    : "synthesis_output_budget_insufficient";
            issues.Add(new(budgetIssueCode,
                "固定材料批次无法为完整记录、独立分析及每个证据批次各保留至少 1000 字符的输出预算，未截断、未派发"));
            var blockedCoverage = new NoteDerivedCoverageDto(
                input.TextBlocks.Count, input.Transcripts.Count, 0,
                input.Images.Count(x => x.Kind == "Photo"), 0,
                input.Images.Count(x => x.Kind == "InkPreview"), 0,
                0, 0, false, NoteDerivedCoverage.DistinctIssues(issues));
            return new(NoteDerivedLimits.PlanVersion, input, [], blockedCoverage);
        }

        recordPrompt = NoteDerivedPrompts.Record(input, [], audioBatchMode,
            textBatched: usesTextEvidence, compactImageInventory: true);
        if (recordPrompt.Length > NoteDerivedLimits.MaxSynthesisInputChars ||
            !FitsSynthesisRequest(input, recordPrompt,
                audioBatchMode ? [] : input.Audio))
            issues.Add(new("record_input_too_large",
                $"完整记录基础输入为 {recordPrompt.Length} 字符，超过实际 SDK 或所选模型预算；未截断且不会发送",
                StepKey: NoteDerivedPrompts.RecordKey));
        steps.Add(new(NoteDerivedPrompts.RecordKey, NoteDerivedStepKind.RecordSynthesis,
            imageKeys.Concat(audioKeys).Concat(textKeys).ToArray(), [], recordPrompt.Length,
            audioBatchMode ? [] : input.Audio, MaxOutputCharacters: synthesisOutputLimit,
            SingleCall: false));

        analysisPrompt = NoteDerivedPrompts.Analysis(input, Guid.Empty, "", [], audioBatchMode,
            textBatched: usesTextEvidence, compactImageInventory: true);
        if (analysisPrompt.Length > NoteDerivedLimits.MaxSynthesisInputChars ||
            !FitsSynthesisRequest(input, analysisPrompt,
                audioBatchMode ? [] : input.Audio))
            issues.Add(new("analysis_input_too_large",
                $"独立分析基础输入为 {analysisPrompt.Length} 字符，超过实际 SDK 或所选模型预算；未截断且不会发送",
                StepKey: NoteDerivedPrompts.AnalysisKey));
        steps.Add(new(NoteDerivedPrompts.AnalysisKey, NoteDerivedStepKind.AnalysisSynthesis,
            [NoteDerivedPrompts.RecordKey], [], analysisPrompt.Length,
            audioBatchMode ? [] : input.Audio, MaxOutputCharacters: synthesisOutputLimit));

        if (steps.Count > NoteDerivedLimits.MaxEvidenceSteps)
            issues.Add(new("evidence_step_limit",
                $"派生出 {steps.Count} 个步骤，超过上限 {NoteDerivedLimits.MaxEvidenceSteps}；未截断材料"));

        issues = DistinctIssues(issues);
        var coverage = new NoteDerivedCoverageDto(
            input.TextBlocks.Count,
            input.Transcripts.Count,
            input.Transcripts.Count,
            input.Images.Count(x => x.Kind == "Photo"),
            0,
            input.Images.Count(x => x.Kind == "InkPreview"),
            0,
            steps.Count(x => x.Kind == NoteDerivedStepKind.ImageEvidence),
            0,
            false,
            issues);

        return new(NoteDerivedLimits.PlanVersion, input, steps, coverage);
    }

    private bool FitsCompleteRecordCall(NoteDerivedInputSnapshot input,
        IReadOnlyList<NoteDerivedImageInput> images)
    {
        var prompt = NoteDerivedPrompts.Record(input, [], directMultimodal: true);
        return FitsSynthesisRequest(input, prompt, input.Audio, images, MaxBatchBytes);
    }

    internal NoteDerivedPlan ReplanAfterUnsentSingleCallBodyRejection(
        NoteDerivedPlan plan, long? rejectedBodyBytes = null)
    {
        var singleCall = plan.Steps.SingleOrDefault(step =>
            step.Kind == NoteDerivedStepKind.RecordSynthesis && step.SingleCall);
        var capabilities = plan.Input.InputCapabilities;
        if (plan.Steps.Count != 1 || singleCall is null || capabilities is null ||
            capabilities.ApplicationRequestBodyCeilingBytes <= 1)
            return plan;

        // The transport check is authoritative. If the one full-record request is rejected
        // before provider dispatch, lower only this task's application budget below the
        // estimate so the frozen materials are rebuilt into evidence batches.
        var prompt = NoteDerivedPrompts.Record(plan.Input, [], directMultimodal: true);
        var estimatedBodyBytes = EstimateSdkBodyBytesWithEnvelopeReserve(prompt,
            singleCall.Images.Select(image => (image.View!.SizeBytes, image.View.ContentType))
                .ToArray(),
            (singleCall.Audio ?? []).Select(audio => audio.SizeBytes).ToArray());
        var rejectionThreshold = rejectedBodyBytes is > 0
            ? Math.Min(estimatedBodyBytes, rejectedBodyBytes.Value)
            : estimatedBodyBytes;
        var reducedApplicationCeiling = Math.Min(
            capabilities.ApplicationRequestBodyCeilingBytes, rejectionThreshold - 1);
        if (reducedApplicationCeiling <= 0) return plan;

        var narrowedInput = plan.Input with
        {
            InputCapabilities = capabilities with
            {
                ApplicationRequestBodyCeilingBytes = reducedApplicationCeiling
            }
        };
        return Build(narrowedInput);
    }

    internal static bool FitsTextRequest(NoteDerivedInputSnapshot input, string prompt)
    {
        var capabilities = input.InputCapabilities;
        if (capabilities?.ContextWindowTokens is not > 0 ||
            capabilities.EffectiveOutputTokens is not > 0 &&
                capabilities.ProviderMaxOutputTokens is not > 0 ||
            prompt.Length > NoteDerivedLimits.MaxSynthesisInputChars ||
            !AiModelTextTokenEstimator.TryEstimate(capabilities.TextTokenEstimatorId,
                prompt, out var textTokens))
            return false;

        try
        {
            var outputTokens = capabilities.EffectiveOutputTokens ??
                capabilities.ProviderMaxOutputTokens!.Value;
            var bodyBytes = EstimateSdkBodyBytesWithEnvelopeReserve(prompt, [], []);
            var bodyCeiling = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                    AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
            return checked(textTokens + outputTokens) <= capabilities.ContextWindowTokens.Value &&
                bodyBytes <= bodyCeiling;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static List<NoteDerivedPlanStep> BuildTextBatches(NoteDerivedInputSnapshot input,
        ICollection<NoteDerivedIssueDto> issues, int maxBatchCount)
    {
        if (string.IsNullOrWhiteSpace(input.NoteMarkdown) ||
            !IsLowerSha256(input.DocumentSha256 ?? string.Empty) ||
            NoteMaterialManifestValidator.Hash(input.NoteMarkdown) != input.DocumentSha256)
        {
            issues.Add(new("text_source_manifest_invalid",
                "固定 document.md 缺少有效文件摘要，无法建立正文分批来源回执；未截断、未发送",
                "document.md"));
            return [];
        }

        var result = new List<NoteDerivedPlanStep>();
        var offset = 0;
        while (offset < input.NoteMarkdown.Length)
        {
            if (result.Count >= maxBatchCount)
            {
                issues.Add(new("text_batch_step_limit",
                    $"固定 document.md 在 {maxBatchCount} 个可用正文批次后仍有 " +
                    $"{input.NoteMarkdown.Length - offset} 个 UTF-16 单元未覆盖；任务超过总步骤上限 " +
                    $"{NoteDerivedLimits.MaxEvidenceSteps}，未截断或派发正文批次",
                    "document.md"));
                return [];
            }

            var key = NoteDerivedPrompts.TextBatchKey(result.Count);
            var largestCandidate = Math.Min(input.NoteMarkdown.Length - offset,
                NoteDerivedLimits.MaxSynthesisInputChars);
            var low = 1;
            var high = largestCandidate;
            var bestLength = 0;
            while (low <= high)
            {
                var candidateLength = low + (high - low) / 2;
                if (SplitsSurrogatePair(input.NoteMarkdown, offset, candidateLength))
                    candidateLength--;
                if (candidateLength <= 0)
                {
                    low++;
                    continue;
                }

                var range = TextRange(input.NoteMarkdown, offset, candidateLength);
                var prompt = NoteDerivedPrompts.TextBatch(key, input, [range]);
                if (FitsTextRequest(input, prompt))
                {
                    bestLength = candidateLength;
                    low = candidateLength + 1;
                }
                else
                {
                    high = candidateLength - 1;
                }
            }

            if (bestLength == 0)
            {
                issues.Add(new("text_batch_input_budget",
                    $"document.md 从 UTF-16 偏移 {offset} 开始的下一个 Unicode 字符，连同来源身份、提示和输出预留后不能适配所选 profile 或 PIM 请求预算；未截断、未发送",
                    "document.md", StepKey: key));
                return [];
            }

            var accepted = TextRange(input.NoteMarkdown, offset, bestLength);
            var acceptedPrompt = NoteDerivedPrompts.TextBatch(key, input, [accepted]);
            result.Add(new(key, NoteDerivedStepKind.TextEvidence, [], [], acceptedPrompt.Length,
                TextRanges: [accepted]));
            offset = checked(offset + bestLength);
        }
        return result;
    }

    private static NoteDerivedTextRange TextRange(string text, int start, int length)
    {
        var content = text.Substring(start, length);
        return new(0, Guid.Empty, start, length, NoteMaterialManifestValidator.Hash(content));
    }

    private static bool SplitsSurrogatePair(string text, int start, int length)
    {
        var end = start + length;
        return end < text.Length && length > 0 &&
            char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]);
    }

    private static bool TryAllocateSynthesisOutputBudgets(NoteDerivedInputSnapshot input,
        List<NoteDerivedPlanStep> steps, bool audioBatched, bool textBatched,
        out int recordOutputLimit)
    {
        var evidenceSteps = steps.Where(step => step.Kind is
            NoteDerivedStepKind.ImageEvidence or NoteDerivedStepKind.AudioBatchEvidence or
            NoteDerivedStepKind.TextEvidence).ToArray();
        var upperBound = evidenceSteps.Length == 0
            ? Math.Min(NoteDerivedLimits.MaxDerivedContentCharacters,
                NoteDerivedLimits.MaxSynthesisInputChars)
            : NoteDerivedLimits.MaxEvidenceCharsPerStep;
        const int minimumOutputCharacters = 1_000;
        recordOutputLimit = 0;
        if (!SynthesisOutputBudgetFits(input, evidenceSteps, audioBatched, textBatched,
                minimumOutputCharacters))
            return false;

        var low = minimumOutputCharacters;
        var high = upperBound;
        while (low < high)
        {
            var candidate = low + (high - low + 1) / 2;
            if (SynthesisOutputBudgetFits(input, evidenceSteps, audioBatched, textBatched,
                    candidate))
                low = candidate;
            else
                high = candidate - 1;
        }

        recordOutputLimit = low;
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index].Kind is not (NoteDerivedStepKind.ImageEvidence or
                    NoteDerivedStepKind.AudioBatchEvidence or NoteDerivedStepKind.TextEvidence))
                continue;
            steps[index] = steps[index] with { MaxOutputCharacters = low };
        }
        return true;
    }

    private static bool SynthesisOutputBudgetFits(NoteDerivedInputSnapshot input,
        IReadOnlyList<NoteDerivedPlanStep> evidenceSteps, bool audioBatched, bool textBatched,
        int outputCharacters)
    {
        var output = new string('\uFFFF', outputCharacters);
        var evidence = evidenceSteps.Select(step => new NoteDerivedEvidence(step.Key,
            Guid.Empty, output, step.Images)).ToArray();
        var recordPrompt = NoteDerivedPrompts.Record(input, evidence,
            audioBatched: audioBatched, textBatched: textBatched,
            compactImageInventory: true);
        var analysisPrompt = NoteDerivedPrompts.Analysis(input, Guid.Empty, output, evidence,
            audioBatched: audioBatched, textBatched: textBatched,
            compactImageInventory: true);
        IReadOnlyList<NoteDerivedAudioInput> audio = audioBatched ? [] : input.Audio;
        return FitsSynthesisRequest(input, recordPrompt, audio) &&
            FitsSynthesisRequest(input, analysisPrompt, audio);
    }

    internal static bool FitsSynthesisRequest(NoteDerivedInputSnapshot input, string prompt,
        IReadOnlyList<NoteDerivedAudioInput> audio,
        IReadOnlyList<NoteDerivedImageInput>? images = null,
        int maxAudioBatchBytes = NoteDerivedAudioContextOptions.MaxRawBatchBytes)
    {
        if (prompt.Length > NoteDerivedLimits.MaxSynthesisInputChars) return false;
        if (images is { Count: > 0 })
            return FitsMultimodalRequest(input, prompt, images, audio, maxAudioBatchBytes);

        if (audio.Count > 0)
        {
            try
            {
                if (audio.Count > NoteDerivedAudioContext.MaxSlices ||
                    audio.Sum(item => item.SizeBytes) > maxAudioBatchBytes)
                    return false;
            }
            catch (OverflowException)
            {
                return false;
            }
        }
        return audio.Count > 0
            ? FitsAudioCall(input, audio, prompt)
            : FitsTextRequest(input, prompt);
    }

    private static bool FitsMultimodalRequest(NoteDerivedInputSnapshot input, string prompt,
        IReadOnlyList<NoteDerivedImageInput> images,
        IReadOnlyList<NoteDerivedAudioInput> audio, int maxAudioBatchBytes)
    {
        var capabilities = input.InputCapabilities;
        if (capabilities is null || capabilities.ApplicationRequestBodyCeilingBytes <= 0 ||
            capabilities.ContextWindowTokens is not > 0 ||
            capabilities.EffectiveOutputTokens is not > 0 &&
                capabilities.ProviderMaxOutputTokens is not > 0 ||
            capabilities.MaxBase64ImagePayloadBytes is not > 0 ||
            capabilities.MaxImagePixels is not > 0 ||
            string.IsNullOrWhiteSpace(capabilities.ImageTokenEstimatorId) ||
            !AiModelTextTokenEstimator.TryEstimate(capabilities.TextTokenEstimatorId,
                prompt, out var textTokens))
            return false;

        try
        {
            long imageTokens = 0;
            var imagePayloads = new List<(long SizeBytes, string ContentType)>(images.Count);
            foreach (var image in images)
            {
                var view = image.View;
                if (view is null || view.SizeBytes < 1 || view.WidthPixels <= 0 ||
                    view.HeightPixels <= 0 ||
                    (long)view.WidthPixels * view.HeightPixels > capabilities.MaxImagePixels ||
                    AiVisionMaterialService.Base64PayloadByteCount(view.SizeBytes) >
                        capabilities.MaxBase64ImagePayloadBytes ||
                    !capabilities.ImageMediaTypes.Contains(view.ContentType, StringComparer.Ordinal) ||
                    view.ImageTokenEstimatorId != capabilities.ImageTokenEstimatorId ||
                    !ImageTokenEstimateMatches(view, capabilities.ImageTokenEstimatorId))
                    return false;
                imageTokens = checked(imageTokens + view.EstimatedImageTokens);
                imagePayloads.Add((view.SizeBytes, view.ContentType));
            }

            long audioTokens = 0;
            long audioBytes = 0;
            var audioPayloads = new List<long>(audio.Count);
            if (audio.Count > 0)
            {
                if (capabilities.AudioInputTransport != "base64" ||
                    !capabilities.AudioMediaTypes.Contains("audio/wav", StringComparer.Ordinal) ||
                    capabilities.MaxBase64AudioPayloadBytes is not > 0 ||
                    audio.Count > NoteDerivedAudioContext.MaxSlices ||
                    !AiModelAudioTokenEstimator.TryEstimate(capabilities.AudioTokenEstimatorId,
                        AudioTokenInputs(audio), out audioTokens))
                    return false;

                foreach (var item in audio)
                {
                    var encodedBytes = AiVisionMaterialService.Base64PayloadByteCount(item.SizeBytes);
                    if (item.SizeBytes < 1 ||
                        encodedBytes > capabilities.MaxBase64AudioPayloadBytes.Value)
                        return false;
                    audioBytes = checked(audioBytes + item.SizeBytes);
                    audioPayloads.Add(item.SizeBytes);
                }
                if (audioBytes > maxAudioBatchBytes) return false;
            }
            var bodyBytes = EstimateSdkBodyBytesWithEnvelopeReserve(prompt, imagePayloads, audioPayloads);

            var outputTokens = capabilities.EffectiveOutputTokens ??
                capabilities.ProviderMaxOutputTokens!.Value;
            var contextTokens = checked(textTokens + imageTokens + audioTokens + outputTokens);
            var bodyCeiling = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                    AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
            return bodyBytes <= bodyCeiling &&
                contextTokens <= capabilities.ContextWindowTokens.Value;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool HasComposedInputBudget(NoteDerivedInputSnapshot input,
        List<NoteDerivedIssueDto> issues)
    {
        var capabilities = input.InputCapabilities;
        if (capabilities is null || capabilities.Status != "documented")
        {
            issues.Add(new("model_input_capability_unknown",
                capabilities?.UnknownReason ?? "所选模型没有可核验的输入能力画像；旧整理结果保持可读"));
            return false;
        }
        var initialIssueCount = issues.Count;
        if (capabilities.ContextWindowTokens is not > 0)
        {
            issues.Add(new("model_context_window_unknown",
                "所选模型的 context window token 上限未知；本次不发送输入并保留旧整理结果"));
        }
        if (string.IsNullOrWhiteSpace(capabilities.TextTokenEstimatorId))
        {
            issues.Add(new("model_text_token_estimator_unknown",
                "所选 hosted API 没有可执行且经校准的正文 token estimator；context window 已记录，但提交前 token 预算未知，本次保留旧整理结果"));
        }
        if (capabilities.ApplicationRequestBodyCeilingBytes is not > 0)
        {
            issues.Add(new("application_request_body_budget_unknown",
                "PIM 无法证明该请求的整体传输资源上限；旧整理结果保持可读"));
        }
        var effectiveOutputTokens = capabilities.EffectiveOutputTokens ??
            capabilities.ProviderMaxOutputTokens;
        if (capabilities.ProviderMaxOutputTokens is not > 0 ||
            effectiveOutputTokens is not > 0 ||
            string.IsNullOrWhiteSpace(capabilities.DocumentedOutputLimitParameter))
        {
            issues.Add(new("model_output_budget_unknown",
                "所选模型的输出 token 上限或 API 参数语义未知；旧整理结果保持可读"));
        }
        else if (effectiveOutputTokens > capabilities.ProviderMaxOutputTokens)
        {
            issues.Add(new("model_output_budget_exceeded",
                "所选模型的有效输出 token 预留超过已证实 provider 上限；旧整理结果保持可读"));
        }
        if (input.Images.Count > 0 && (capabilities.ImageMediaTypes.Count == 0 ||
            capabilities.MaxBase64ImagePayloadBytes is not > 0 ||
            capabilities.MaxImagePixels is not > 0 ||
            string.IsNullOrWhiteSpace(capabilities.ImageTokenEstimatorId)))
        {
            issues.Add(new("model_image_budget_unknown",
                "所选模型的图片格式、Base64、像素或视觉 token 预算未知；本次不发送图片并保留旧整理结果"));
        }
        if (input.Audio.Count > 0)
        {
            var audioEstimatorAvailable = AiModelAudioTokenEstimator.TryEstimate(
                capabilities.AudioTokenEstimatorId,
                AudioTokenInputs(input.Audio), out _);
            var audioTransportKnown = capabilities.AudioInputTransport == "base64" &&
                capabilities.AudioMediaTypes.Contains("audio/wav",
                    StringComparer.Ordinal) && capabilities.MaxBase64AudioPayloadBytes is > 0 &&
                capabilities.AudioMediaTypes.Count > 0;
            if (capabilities.AudioInputTransport == "remote-url-only")
            {
                issues.Add(new("model_audio_url_only",
                    "所选模型只接受远程音频 URL；当前受控 SDK 路径只能发送本地 WAV/Base64，未实现安全短期 URL，因此原始录音未发送并保留旧整理结果"));
            }
            else if (!audioEstimatorAvailable || !audioTransportKnown)
            {
                issues.Add(new("model_audio_budget_unknown",
                    "所选模型没有可执行的音频 token estimator，或本地 WAV/Base64 传输能力无法核对；本次不发送音频并保留旧整理结果"));
            }
        }
        return issues.Count == initialIssueCount;
    }

    private bool FitsSingleAudioCall(NoteDerivedInputSnapshot input)
    {
        var audio = input.Audio;
        if (audio.Count == 0 || audio.Count > NoteDerivedAudioContext.MaxSlices) return false;
        long total = 0;
        foreach (var item in audio)
        {
            if (item.SizeBytes > MaxBatchBytes) return false;
            if (total > long.MaxValue - item.SizeBytes) return false;
            total += item.SizeBytes;
            if (total > MaxBatchBytes) return false;
        }
        var recordPrompt = NoteDerivedPrompts.Record(input, [], audioBatched: false,
            compactImageInventory: true);
        var analysisPrompt = NoteDerivedPrompts.Analysis(input, Guid.Empty, "", [],
            audioBatched: false, compactImageInventory: true);
        return FitsAudioCall(input, audio, recordPrompt) &&
            FitsAudioCall(input, audio, analysisPrompt);
    }

    private int MaxBatchBytes => Math.Clamp(_audio.MaxBatchBytes, 1024,
        NoteDerivedAudioContextOptions.MaxRawBatchBytes);
    private int MaxBatches => Math.Clamp(_audio.MaxBatches, 1,
        NoteDerivedAudioContextOptions.HardMaxBatches);
    private long MaxTotalBytes => Math.Clamp(_audio.MaxTotalBytes, 1024,
        NoteDerivedAudioContextOptions.HardMaxTotalBytes);

    private List<NoteDerivedPlanStep> BuildAudioBatches(NoteDerivedInputSnapshot input,
        List<NoteDerivedIssueDto> issues)
    {
        var ordered = input.Audio.OrderBy(x => x.Ordinal).ToArray();
        var batches = new List<(List<NoteDerivedAudioInput> Audio, int[] TranscriptOrdinals)>();
        var current = new List<NoteDerivedAudioInput>();
        var currentTranscripts = Array.Empty<int>();
        var assignedTranscripts = new HashSet<int>();
        long currentBytes = 0;
        foreach (var slice in ordered)
        {
            if (slice.SizeBytes is < 1 or > NoteDerivedAudioContextOptions.MaxRawBatchBytes)
                continue;
            if (slice.SizeBytes > MaxBatchBytes)
            {
                issues.Add(new("audio_batch_slice_too_large",
                    $"单个原始录音片段为 {slice.SizeBytes} 字节，超过单批 {MaxBatchBytes} 字节预算；未截断、未发送",
                    slice.Path));
                return [];
            }
            var candidate = current.Append(slice).ToArray();
            var candidateTranscripts = input.Transcripts
                .Where(transcript => !assignedTranscripts.Contains(transcript.Ordinal) &&
                    candidate.Any(item => Overlaps(transcript, item)))
                .Select(transcript => transcript.Ordinal).ToArray();
            var candidateBytes = currentBytes + slice.SizeBytes;
            var candidateFits = candidate.Length <= NoteDerivedAudioContext.MaxSlices &&
                candidateBytes <= MaxBatchBytes &&
                FitsAudioCall(input, candidate,
                    AudioBatchPrompt(input, batches.Count, candidate, candidateTranscripts));
            if (!candidateFits && current.Count > 0)
            {
                batches.Add((current, currentTranscripts));
                assignedTranscripts.UnionWith(currentTranscripts);
                current = [slice];
                currentTranscripts = input.Transcripts
                    .Where(transcript => !assignedTranscripts.Contains(transcript.Ordinal) &&
                        Overlaps(transcript, slice))
                    .Select(transcript => transcript.Ordinal).ToArray();
                candidateFits = FitsAudioCall(input, current,
                    AudioBatchPrompt(input, batches.Count, current, currentTranscripts));
                currentBytes = 0;
            }
            else if (candidateFits)
            {
                current = candidate.ToList();
                currentTranscripts = candidateTranscripts;
            }
            if (!candidateFits)
            {
                issues.Add(new("audio_batch_input_budget",
                    $"录音片段 {slice.Ordinal} 连同提示词、Base64 和输出预留后超过所选 profile 或 PIM 请求正文预算，未发送",
                    slice.Path));
                return [];
            }
            currentBytes = checked(currentBytes + slice.SizeBytes);
        }
        if (current.Count > 0) batches.Add((current, currentTranscripts));

        if (batches.Count == 0)
        {
            issues.Add(new("audio_batch_no_valid_slices",
                $"原始录音上下文没有可分批的有效片段（共 {ordered.Length} 段）；未截断、未发送"));
            return [];
        }

        if (batches.Count > MaxBatches)
        {
            issues.Add(new("audio_batch_limit",
                $"原始录音需要 {batches.Count} 个 provider 批次，超过上限 {MaxBatches}；未截断、未发送"));
            return [];
        }

        var result = new List<NoteDerivedPlanStep>(batches.Count);
        for (var index = 0; index < batches.Count; index++)
        {
            var key = NoteDerivedPrompts.AudioBatchKey(index);
            var audio = batches[index].Audio.ToArray();
            var transcriptOrdinals = batches[index].TranscriptOrdinals;
            var prompt = NoteDerivedPrompts.AudioBatch(key, index, batches.Count, audio,
                input.Transcripts.Where(x => transcriptOrdinals.Contains(x.Ordinal)));
            if (prompt.Length > NoteDerivedLimits.MaxSynthesisInputChars)
            {
                issues.Add(new("audio_batch_prompt_too_large",
                    $"{key} 的整理提示为 {prompt.Length} 字符，超过 SDK 实际输入上限 {NoteDerivedLimits.MaxSynthesisInputChars}；未截断、未发送",
                    StepKey: key));
                continue;
            }
            result.Add(new(key, NoteDerivedStepKind.AudioBatchEvidence, [], [], prompt.Length,
                Audio: audio, TranscriptOrdinals: transcriptOrdinals));
        }
        return result;
    }

    private static string AudioBatchPrompt(NoteDerivedInputSnapshot input, int batchIndex,
        IReadOnlyList<NoteDerivedAudioInput> audio, IReadOnlyList<int> transcriptOrdinals) =>
        NoteDerivedPrompts.AudioBatch(NoteDerivedPrompts.AudioBatchKey(batchIndex), batchIndex,
            input.InputCapabilities is null ? 1 : 64, audio,
            input.Transcripts.Where(x => transcriptOrdinals.Contains(x.Ordinal)));

    private static bool FitsAudioCall(NoteDerivedInputSnapshot input,
        IReadOnlyList<NoteDerivedAudioInput> audio, string prompt)
    {
        var capabilities = input.InputCapabilities;
        if (prompt.Length > NoteDerivedLimits.MaxSynthesisInputChars ||
            capabilities is null || capabilities.ContextWindowTokens is not > 0 ||
            capabilities.ApplicationRequestBodyCeilingBytes <= 0 ||
            capabilities.MaxBase64AudioPayloadBytes is not > 0 ||
            capabilities.EffectiveOutputTokens is not > 0 &&
                capabilities.ProviderMaxOutputTokens is not > 0 ||
            !AiModelTextTokenEstimator.TryEstimate(capabilities.TextTokenEstimatorId,
                prompt, out var textTokens) ||
            !AiModelAudioTokenEstimator.TryEstimate(capabilities.AudioTokenEstimatorId,
                AudioTokenInputs(audio), out var audioTokens))
            return false;

        try
        {
            var audioPayloads = new List<long>(audio.Count);
            foreach (var item in audio)
            {
                var encodedBytes = AiVisionMaterialService.Base64PayloadByteCount(item.SizeBytes);
                if (!capabilities.AudioMediaTypes.Contains("audio/wav", StringComparer.Ordinal) ||
                    encodedBytes > capabilities.MaxBase64AudioPayloadBytes.Value)
                    return false;
                audioPayloads.Add(item.SizeBytes);
            }
            var bodyBytes = EstimateSdkBodyBytesWithEnvelopeReserve(prompt, [], audioPayloads);
            var outputTokens = capabilities.EffectiveOutputTokens ??
                capabilities.ProviderMaxOutputTokens!.Value;
            var budgetedTokens = checked(textTokens + audioTokens + outputTokens);
            var requestBodyCeiling = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                    AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
            return bodyBytes <= requestBodyCeiling &&
                budgetedTokens <= capabilities.ContextWindowTokens.Value;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool Overlaps(NoteDerivedTranscriptInput transcript,
        NoteDerivedAudioInput slice)
    {
        if (slice.RecordingId != transcript.RecordingId) return false;
        var transcriptSources = SourceSpans(transcript);
        var audioSources = SourceSpans(slice);
        return transcriptSources.Any(transcriptSource => audioSources.Any(audioSource =>
            transcriptSource.RecordingSegment == audioSource.RecordingSegment &&
            transcriptSource.ChunkIndex == audioSource.ChunkIndex &&
            transcriptSource.SourceFileIndex == audioSource.SourceFileIndex &&
            transcriptSource.SourcePath == audioSource.SourcePath &&
            transcriptSource.SourceSha256 == audioSource.SourceSha256 &&
            transcriptSource.SourceOffsetSamples < audioSource.SourceOffsetSamples + audioSource.Samples &&
            audioSource.SourceOffsetSamples < transcriptSource.SourceOffsetSamples + transcriptSource.Samples));
    }

    private static AiAudioTokenEstimateInput[] AudioTokenInputs(
        IReadOnlyList<NoteDerivedAudioInput> audio) => audio
        .Select(item => new AiAudioTokenEstimateInput(item.SizeBytes, item.Samples,
            NoteAudioFormats.RecordingSampleRateHz))
        .ToArray();

    private static IReadOnlyList<NoteAsrSourceSpanDto> SourceSpans(NoteDerivedTranscriptInput transcript) =>
        transcript.SourceSpans is { Count: > 0 } spans ? spans :
        [new(transcript.RecordingSegment, transcript.ChunkIndex, transcript.SourceFileIndex,
            transcript.SourcePath, transcript.SourceSha256, "wav", transcript.SourceOffsetSamples,
            0, transcript.RecordingOffsetSamples, transcript.TimelineOffsetSamples, transcript.Samples)];

    private static IReadOnlyList<NoteAsrSourceSpanDto> SourceSpans(NoteDerivedAudioInput audio) =>
        audio.SourceSpans is { Count: > 0 } spans ? spans :
        [new(audio.RecordingSegment, audio.ChunkIndex, audio.FileIndex, audio.Path,
            audio.SourceSha256, "wav", audio.SourceOffsetSamples, 0,
            audio.RecordingOffsetSamples, audio.TimelineOffsetSamples, audio.Samples)];

    private static bool SourceSpansValid(IReadOnlyList<NoteAsrSourceSpanDto>? sourceSpans,
        long samples)
    {
        if (sourceSpans is null) return true;
        if (sourceSpans.Count == 0) return false;
        long coveredUntil = 0;
        foreach (var source in sourceSpans)
        {
            if (source.SourceFileIndex < 0 || source.RecordingSegment <= 0 ||
                source.ChunkIndex <= 0 || source.SourceOffsetSamples < 0 ||
                source.StepOffsetSamples != coveredUntil || source.Samples <= 0 ||
                source.Samples > samples - coveredUntil ||
                string.IsNullOrWhiteSpace(source.SourcePath) ||
                !NoteMaterialManifestValidator.IsDigest(source.SourceSha256) ||
                source.SourceFormat is not ("wav" or "opus"))
                return false;
            coveredUntil = checked(coveredUntil + source.Samples);
        }
        return coveredUntil == samples;
    }

    private static List<IReadOnlyList<NoteDerivedImageInput>> BuildImageBatches(
        NoteDerivedInputSnapshot input, List<NoteDerivedIssueDto> issues)
    {
        var source = input.Images;
        var capabilities = input.InputCapabilities!;
        var valid = new List<NoteDerivedImageInput>();
        var ordinals = new HashSet<int>();
        var blockIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var image in source.OrderBy(x => x.Ordinal))
        {
            var identityValid = true;
            if (!ordinals.Add(image.Ordinal))
            {
                issues.Add(new("image_duplicate_ordinal", "图片材料顺序标识重复", image.Path));
                identityValid = false;
            }
            if (image.BlockId is null || !Guid.TryParseExact(image.BlockId, "D", out _) ||
                !blockIds.Add(image.BlockId))
            {
                issues.Add(new("image_occurrence_identity_invalid",
                    "图片正文 occurrence 缺少唯一有效的 BlockId，未发送图片", image.Path,
                    image.BlockId));
                identityValid = false;
            }
            if (!identityValid) continue;
            if (image.Kind is not ("Photo" or "InkPreview"))
            {
                issues.Add(new("image_kind_invalid", "图片材料类型不是 Photo 或 InkPreview", image.Path));
                continue;
            }
            if (!IsLowerSha256(image.Sha256))
            {
                issues.Add(new("image_hash_invalid", "图片 SHA-256 无效", image.Path));
                continue;
            }
            if (image.Kind == "InkPreview" && !IsLowerSha256(image.InkRevisionSha256 ?? "") ||
                image.Kind == "Photo" && image.InkRevisionSha256 is not null)
            {
                issues.Add(new("ink_vector_source_mismatch",
                    "手写预览必须绑定有效冻结笔迹修订，照片不能声明笔迹修订",
                    image.Path, image.BlockId));
                continue;
            }
            if (image.Views.Count == 0)
            {
                issues.Add(new("image_views_missing",
                    "固定图片没有可核验的 whole/overview/tile 派生视图，未发送",
                    image.Path, image.BlockId));
                continue;
            }

            var viewIds = new HashSet<string>(StringComparer.Ordinal);
            var manifestValid = true;
            foreach (var view in image.Views)
            {
                if (string.IsNullOrWhiteSpace(view.ViewId) || !viewIds.Add(view.ViewId) ||
                    view.RegionX < 0 || view.RegionY < 0 || view.RegionWidth <= 0 ||
                    view.RegionHeight <= 0 || view.WidthPixels <= 0 || view.HeightPixels <= 0 ||
                    (long)view.WidthPixels * view.HeightPixels > capabilities.MaxImagePixels ||
                    view.SizeBytes < 1 || !IsLowerSha256(view.Sha256) ||
                    !capabilities.ImageMediaTypes.Contains(view.ContentType, StringComparer.Ordinal) ||
                    view.ImageTokenEstimatorId != capabilities.ImageTokenEstimatorId ||
                    !ImageTokenEstimateMatches(view, capabilities.ImageTokenEstimatorId) ||
                    view.SourceSha256 != image.Sha256 ||
                    view.InkRevisionSha256 != image.InkRevisionSha256 ||
                    view.AdapterPolicyRevision != NoteDerivedImageAdapter.PolicyRevision)
                {
                    issues.Add(new("image_view_manifest_invalid",
                        $"派生视图 {view.ViewId} 的来源、区域、格式、尺寸、摘要、估值或策略版本无效",
                        image.Path, image.BlockId));
                    manifestValid = false;
                    break;
                }
                if (AiVisionMaterialService.Base64PayloadByteCount(view.SizeBytes) >
                    capabilities.MaxBase64ImagePayloadBytes)
                {
                    issues.Add(new("image_base64_limit",
                        $"派生视图 {view.ViewId} 的 Base64 膨胀后超过所选模型单图预算，未发送",
                        image.Path, image.BlockId));
                    manifestValid = false;
                    break;
                }
            }
            if (!manifestValid || !ValidImageViewGeometry(image, issues)) continue;

            foreach (var view in image.Views)
                valid.Add(image with { View = view });
        }

        var batches = new List<IReadOnlyList<NoteDerivedImageInput>>();
        var current = new List<NoteDerivedImageInput>();
        var requestBodyCeiling = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
            Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
        foreach (var image in valid)
        {
            current.Add(image);
            if (FitsImageCall(input, current, capabilities, requestBodyCeiling, out _)) continue;

            current.RemoveAt(current.Count - 1);
            if (current.Count > 0)
            {
                batches.Add(current.ToArray());
                current = [image];
            }
            else current = [image];
            if (!FitsImageCall(input, current, capabilities, requestBodyCeiling,
                    out var estimatedTokens))
            {
                issues.Add(new("vision_request_body_budget",
                    $"单张派生图片与完整提示词组合后的预算超过所选 profile 或 PIM 请求正文上限（估算 token {estimatedTokens}、SDK body {EstimatedSdkBodyBytes(current)} 字节）；未发送",
                    image.Path, image.BlockId));
                current.Clear();
            }
        }
        if (current.Count > 0) batches.Add(current.ToArray());
        return batches;
    }

    private static bool ValidImageViewGeometry(NoteDerivedImageInput image,
        ICollection<NoteDerivedIssueDto> issues)
    {
        if (image.WidthPixels <= 0 || image.HeightPixels <= 0)
        {
            issues.Add(new("image_view_manifest_invalid",
                "固定图片没有有效的 EXIF 归一化源尺寸", image.Path, image.BlockId));
            return false;
        }

        foreach (var view in image.Views)
        {
            if (view.RegionWidth > image.WidthPixels || view.RegionHeight > image.HeightPixels ||
                view.RegionX > image.WidthPixels - view.RegionWidth ||
                view.RegionY > image.HeightPixels - view.RegionHeight)
            {
                issues.Add(new("image_view_manifest_invalid",
                    $"派生视图 {view.ViewId} 的裁切区域超出方向归一化源图边界",
                    image.Path, image.BlockId));
                return false;
            }
        }

        var whole = image.Views.Where(view => view.Kind == "whole").ToArray();
        if (whole.Length == 1 && image.Views.Count == 1 &&
            image.Views[0] == whole[0] && CoversWholeSource(whole[0], image))
            return true;

        var overview = image.Views.Where(view => view.Kind == "overview").ToArray();
        var tiles = image.Views.Where(view => view.Kind == "tile").ToArray();
        if (whole.Length != 0 || overview.Length != 1 || tiles.Length == 0 ||
            image.Views.Count != overview.Length + tiles.Length ||
            image.Views[0] != overview[0] || !TilesFollowRowMajorManifestOrder(tiles) ||
            !CoversWholeSource(overview[0], image) ||
            !TileUnionCoversSource(tiles, image.WidthPixels, image.HeightPixels) ||
            !TilesOverlap(tiles))
        {
            issues.Add(new("image_view_coverage_invalid",
                "整图总览或重叠裁片没有证明完整覆盖方向归一化源图",
                image.Path, image.BlockId));
            return false;
        }
        return true;
    }

    private static bool TilesFollowRowMajorManifestOrder(
        IReadOnlyList<NoteDerivedImageView> tiles)
    {
        for (var index = 0; index < tiles.Count; index++)
        {
            var tile = tiles[index];
            if (tile.ViewId != $"tile-{index + 1:D4}" ||
                tile.WidthPixels != tile.RegionWidth ||
                tile.HeightPixels != tile.RegionHeight)
                return false;
            if (index == 0) continue;

            var previous = tiles[index - 1];
            if (tile.RegionY < previous.RegionY ||
                tile.RegionY == previous.RegionY && tile.RegionX <= previous.RegionX ||
                tile.RegionY > previous.RegionY && tile.RegionX != 0)
                return false;
        }
        return true;
    }

    private static bool CoversWholeSource(NoteDerivedImageView view,
        NoteDerivedImageInput image) =>
        view.RegionX == 0 && view.RegionY == 0 &&
        view.RegionWidth == image.WidthPixels && view.RegionHeight == image.HeightPixels;

    private static bool TileUnionCoversSource(IReadOnlyList<NoteDerivedImageView> tiles,
        int sourceWidth, int sourceHeight)
    {
        var xEdges = tiles.SelectMany(tile => new[]
                { tile.RegionX, tile.RegionX + tile.RegionWidth })
            .Append(0).Append(sourceWidth).Distinct().Order().ToArray();
        for (var edge = 1; edge < xEdges.Length; edge++)
        {
            var left = xEdges[edge - 1];
            var right = xEdges[edge];
            if (right <= left) continue;
            var yRanges = tiles.Where(tile => tile.RegionX <= left &&
                    tile.RegionX + tile.RegionWidth >= right)
                .Select(tile => (Start: tile.RegionY, End: tile.RegionY + tile.RegionHeight))
                .OrderBy(range => range.Start).ToArray();
            var coveredUntil = 0;
            foreach (var range in yRanges)
            {
                if (range.Start > coveredUntil) return false;
                coveredUntil = Math.Max(coveredUntil, range.End);
                if (coveredUntil >= sourceHeight) break;
            }
            if (coveredUntil < sourceHeight) return false;
        }
        return true;
    }

    private static bool TilesOverlap(IReadOnlyList<NoteDerivedImageView> tiles)
    {
        if (tiles.Count < 2) return false;
        for (var index = 0; index < tiles.Count; index++)
        {
            var tile = tiles[index];
            var hasHorizontalOverlap = tiles.Where((_, otherIndex) => otherIndex != index)
                .Any(other => tile.RegionY == other.RegionY &&
                    Math.Min(tile.RegionX + tile.RegionWidth, other.RegionX + other.RegionWidth) >
                        Math.Max(tile.RegionX, other.RegionX) &&
                    Math.Min(tile.RegionY + tile.RegionHeight, other.RegionY + other.RegionHeight) >
                        Math.Max(tile.RegionY, other.RegionY));
            var hasVerticalOverlap = tiles.Where((_, otherIndex) => otherIndex != index)
                .Any(other => tile.RegionX == other.RegionX &&
                Math.Min(tile.RegionX + tile.RegionWidth, other.RegionX + other.RegionWidth) >
                    Math.Max(tile.RegionX, other.RegionX) &&
                Math.Min(tile.RegionY + tile.RegionHeight, other.RegionY + other.RegionHeight) >
                    Math.Max(tile.RegionY, other.RegionY));
            if (!hasHorizontalOverlap && !hasVerticalOverlap) return false;
        }
        return true;
    }

    internal static long EstimateSdkBodyBytesWithEnvelopeReserve(string prompt,
        IReadOnlyList<(long SizeBytes, string ContentType)> imagePayloads,
        IReadOnlyList<long> audioPayloads)
    {
        // The prompt JSON and base64 payload lengths are exact. The fixed reserves are local
        // planner slack for the Chat Completions envelope and content-part fields, not a
        // provider limit. AiTextWireCapture measures the SDK's final body and enforces the
        // actual send ceiling before transport.
        var bytes = 4096L + Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(prompt));
        foreach (var image in imagePayloads)
            bytes = checked(bytes + AiVisionMaterialService.Base64PayloadByteCount(image.SizeBytes) +
                Encoding.UTF8.GetByteCount($"data:{image.ContentType};base64,") + 1024L);
        foreach (var audioBytes in audioPayloads)
            bytes = checked(bytes + AiVisionMaterialService.Base64PayloadByteCount(audioBytes) +
                1024L);
        return bytes;
    }

    private static long EstimatedSdkBodyBytes(IReadOnlyList<NoteDerivedImageInput> images)
    {
        var stepKey = NoteDerivedPrompts.ImageBatchKey(0);
        var prompt = NoteDerivedPrompts.ImageEvidence(stepKey, images);
        return EstimateSdkBodyBytesWithEnvelopeReserve(prompt, images.Select(image =>
            (image.View!.SizeBytes, image.View.ContentType)).ToArray(), []);
    }

    private static bool FitsImageCall(NoteDerivedInputSnapshot input,
        IReadOnlyList<NoteDerivedImageInput> images, AiModelInputCapabilityDto capabilities,
        long requestBodyCeiling, out long estimatedTokens)
    {
        var prompt = NoteDerivedPrompts.ImageEvidence(NoteDerivedPrompts.ImageBatchKey(0), images);
        if (!AiModelTextTokenEstimator.TryEstimate(capabilities.TextTokenEstimatorId,
                prompt, out var promptTokens))
        {
            estimatedTokens = long.MaxValue;
            return false;
        }
        long imageTokens = 0;
        foreach (var image in images)
            imageTokens = checked(imageTokens + image.View!.EstimatedImageTokens);
        estimatedTokens = checked(promptTokens + imageTokens +
            (capabilities.EffectiveOutputTokens ?? capabilities.ProviderMaxOutputTokens ?? 0));
        return EstimatedSdkBodyBytes(images) <= requestBodyCeiling &&
            capabilities.ContextWindowTokens is { } context && estimatedTokens <= context;
    }

    private static bool IsLowerSha256(string value) => value.Length == 64 &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ImageTokenEstimateMatches(NoteDerivedImageView view,
        string? estimatorId)
    {
        try
        {
            return view.EstimatedImageTokens == AiModelImageTokenEstimator.Estimate(
                estimatorId!, view.WidthPixels, view.HeightPixels);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void ValidateTranscripts(IReadOnlyList<NoteDerivedTranscriptInput> transcripts,
        List<NoteDerivedIssueDto> issues)
    {
        var ordinals = new HashSet<int>();
        var asrSegments = new HashSet<int>();
        foreach (var transcript in transcripts.OrderBy(x => x.Ordinal))
        {
            if (!ordinals.Add(transcript.Ordinal))
                issues.Add(new("transcript_duplicate_ordinal", "ASR 转写顺序标识重复", transcript.SourcePath));
            if (!asrSegments.Add(transcript.AsrSegmentIndex))
                issues.Add(new("transcript_duplicate_asr_segment", "同一 ASR 分片标识被重复纳入", transcript.SourcePath));
            if (transcript.AsrSegmentIndex < 0 || transcript.RecordingId == Guid.Empty ||
                transcript.RecordingSegment <= 0 ||
                transcript.ChunkIndex <= 0 || transcript.SourceFileIndex < 0 || transcript.LogId == Guid.Empty ||
                transcript.SourceOffsetSamples < 0 || transcript.Samples <= 0 ||
                transcript.RecordingOffsetSamples < 0 || transcript.TimelineOffsetSamples < 0 ||
                string.IsNullOrWhiteSpace(transcript.SourcePath) || transcript.SourceSha256 is not { Length: 64 } ||
                !SourceSpansValid(transcript.SourceSpans, transcript.Samples))
                issues.Add(new("transcript_source_invalid", "ASR 转写缺少 owner、版本、来源或回执身份", transcript.SourcePath));
        }
    }

    private void ValidateAudio(IReadOnlyList<NoteDerivedAudioInput> audio,
        long? maxBase64PayloadBytes, List<NoteDerivedIssueDto> issues)
    {
        if (audio.Count == 0) return;
        var maxSlices = NoteDerivedAudioContext.MaxSlices * MaxBatches;
        if (audio.Count > maxSlices)
            issues.Add(new("audio_slice_limit",
                $"原始录音上下文包含 {audio.Count} 个片段，超过总上限 {maxSlices}；未截断"));

        var ordinals = new HashSet<int>();
        var identities = new HashSet<(Guid RecordingId, long Offset, long Samples, string Path)>();
        long total = 0;
        foreach (var item in audio.OrderBy(x => x.Ordinal))
        {
            if (!ordinals.Add(item.Ordinal))
                issues.Add(new("audio_context_duplicate_ordinal", "原始录音上下文顺序标识重复"));
            if (item.RecordingId == Guid.Empty || item.RecordingSegment <= 0 ||
                item.ChunkIndex <= 0 || item.FileIndex < 0 ||
                item.SourceOffsetSamples < 0 || item.Samples <= 0 ||
                item.RecordingOffsetSamples < 0 || item.TimelineOffsetSamples < 0 ||
                item.SizeBytes != NoteDerivedAudioContext.ByteSize(item.Samples) ||
                string.IsNullOrWhiteSpace(item.Path) ||
                string.IsNullOrWhiteSpace(item.Name) ||
                item.Name.Any(char.IsControl) ||
                item.Name.Contains('/') || item.Name.Contains('\\') ||
                !NoteMaterialManifestValidator.IsDigest(item.SourceSha256) ||
                !SourceSpansValid(item.SourceSpans, item.Samples))
            {
                issues.Add(new("audio_context_invalid",
                    "原始录音上下文缺少固定录音、材料文件或摘要身份", item.Path));
                continue;
            }
            var offset = item.SourceSpans is { Count: > 0 }
                ? item.TimelineOffsetSamples : item.SourceOffsetSamples;
            if (!identities.Add((item.RecordingId, offset, item.Samples, item.Path)))
                issues.Add(new("audio_context_duplicate",
                    "原始录音上下文包含重复片段", item.Path));
            var encodedBytes = AiVisionMaterialService.Base64PayloadByteCount(item.SizeBytes);
            if (maxBase64PayloadBytes is { } maxPayloadBytes &&
                encodedBytes > maxPayloadBytes)
                issues.Add(new("audio_slice_too_large",
                    $"单个原始录音片段的 Base64 载荷为 {encodedBytes} 字节，超过所选 profile 的单音频上限 {maxPayloadBytes} 字节；未截断、未发送",
                    item.Path));
            else if (item.SizeBytes > MaxBatchBytes)
                issues.Add(new("audio_slice_too_large",
                    $"单个原始录音片段为 {item.SizeBytes} 字节，超过本任务单批 {MaxBatchBytes} 字节资源预算；未截断",
                    item.Path));
            if (total > long.MaxValue - item.SizeBytes)
            {
                issues.Add(new("audio_context_too_large",
                    "原始录音上下文合计字节数溢出；未截断、未发送"));
                total = long.MaxValue;
            }
            else
            {
                total += item.SizeBytes;
            }
        }
        if (total > Math.Clamp(_audio.MaxTotalBytes, 1024,
                NoteDerivedAudioContextOptions.HardMaxTotalBytes))
            issues.Add(new("audio_total_budget_exceeded",
                $"原始录音上下文合计 {total} 字节，超过任务总预算；未截断、未发送"));
    }

    private static List<NoteDerivedIssueDto> DistinctIssues(IEnumerable<NoteDerivedIssueDto> issues) =>
        issues.DistinctBy(x => (x.Code, x.Message, x.SourcePath, x.BlockId, x.StepKey)).ToList();
}

internal sealed record NoteDerivedEvidence(
    string StepKey,
    Guid LogId,
    string Text,
    IReadOnlyList<NoteDerivedImageInput> Images);

internal static class NoteDerivedPrompts
{
    internal const string RecordKey = "record-synthesis";
    internal const string AnalysisKey = "analysis-synthesis";
    internal const string SourceObjectType = "native-note-derived-task";
    internal const string VisionPurpose = "note.derived.vision";
    internal const string AudioBatchPurpose = "note.derived.audio-batch";
    internal const string TextBatchPurpose = "note.derived.text-batch";
    internal const string RecordPurpose = "note.derived.record-synthesis";
    internal const string AnalysisPurpose = "note.derived.analysis-synthesis";
    internal const string PromptVersion = "note-derived-prompts-v9";

    internal static string PromptVersionForPlan(string planVersion) =>
        planVersion switch
        {
            "note-derived-v2" => "note-derived-prompts-v2",
            "note-derived-v3" => "note-derived-prompts-v4",
            "note-derived-v4" => "note-derived-prompts-v5",
            "note-derived-v5" => "note-derived-prompts-v6",
            "note-derived-v9" => "note-derived-prompts-v7",
            "note-derived-v10" => "note-derived-prompts-v8",
            _ => PromptVersion
        };

    internal static bool UsesCompactImageInventory(string planVersion) =>
        planVersion is "note-derived-v11" or "note-derived-v12";

    internal static bool IncludesRecommendations(string planVersion) =>
        planVersion is not ("note-derived-v2" or "note-derived-v3" or "note-derived-v4");

    private const string VisionSystem =
        "你是笔记材料的视觉证据提取器。逐张查看输入原图，准确记录文字、图表、公式、手写内容和版面关系。" +
        "不得遗漏任何输入图片，不得根据文件名猜测内容，不得输出与图片无关的概括。";
    private const string RecordSystem =
        "你是多模态笔记总结整理器。必须覆盖用户提供的全部 Markdown、全部 ASR 成功转写或对应的录音批次证据，以及全部视觉证据。" +
        "不得省略、合并掉或编造来源；空转写必须保留明确占位；输出应为可独立阅读的完整记录 Markdown。" +
        "请用首个一级 Markdown 标题给出简洁、准确的笔记标题建议。";
    private const string StructuredRecordSystem =
        "你是多模态笔记总结整理器。必须覆盖用户提供的全部 Markdown、全部 ASR 成功转写或对应的录音批次证据，以及全部视觉证据。" +
        "不得省略、合并掉或编造来源；空转写必须保留明确占位；只输出符合要求的 JSON 对象。";
    private const string AnalysisSystem =
        "你是笔记概览整理器。基于完整记录和已核验来源，生成便于快速阅读的结论、说明与模块速览。" +
        "模块按材料实际内容选择，明确来源与不确定性，不得编造负责人、日期、决定或来源中不存在的主题。";
    private const string StructuredAnalysisSystem =
        "你是笔记概览整理器。基于完整记录和已核验来源，生成结论、说明与按材料内容选择的模块速览。" +
        "模块按材料实际内容选择，明确来源与不确定性，不得编造负责人、日期、决定或来源中不存在的主题。只输出符合要求的 JSON 对象。";
    private const string AudioBatchSystem =
        "你是长录音分批整理器。只处理本批 WAV 分片及其与本批时间范围重叠的 ASR 转写；" +
        "按录音与时间顺序完整整理本批内容，保留说话人/时间线索、事实和不确定点。" +
        "不得声称读取了其他批次，不得编造未提供的音频或转写，也不得输出完整记录或独立分析。";
    private const string TextBatchSystem =
        "你是固定正文的分批证据整理器。只处理本次请求中明确给出的 document.md 原文范围。" +
        "完整覆盖范围内的事实、定义、推导、表格、代码和不确定点，保留顺序及可核验原文摘录；" +
        "不得声称读取范围以外的正文，不得虚构、截断或生成整篇总结。";

    internal static string ImageBatchKey(int zeroBasedIndex) => $"image-batch:{zeroBasedIndex + 1:D4}";
    internal static string AudioBatchKey(int zeroBasedIndex) => $"audio-batch:{zeroBasedIndex + 1:D4}";
    internal static string TextBatchKey(int zeroBasedIndex) => $"text-batch:{zeroBasedIndex + 1:D4}";

    internal static string ImageName(NoteDerivedImageInput image)
    {
        var view = image.View;
        var contentType = view?.ContentType ?? image.ContentType;
        var extension = contentType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            "image/gif" => ".gif",
            _ => Path.GetExtension(image.Path).ToLowerInvariant()
        };
        var digest = view?.Sha256 ?? image.Sha256;
        var prefix = digest.Length >= 12 ? digest[..12] : digest;
        var kind = image.Kind == "Photo" ? "photo" : "ink";
        var viewId = view?.ViewId ?? "source";
        return $"{image.Ordinal:D4}-{prefix}-{kind}-{viewId}{extension}";
    }

    internal static string ImageEvidence(string stepKey, IReadOnlyList<NoteDerivedImageInput> images)
    {
        var text = new StringBuilder();
        text.AppendLine(VisionSystem);
        text.AppendLine();
        text.AppendLine($"步骤：{stepKey}");
        text.AppendLine("请按以下清单逐图分析；图片将以清单顺序作为视觉输入：");
        foreach (var image in images)
        {
            var view = image.View;
            text.AppendLine($"- {ImageName(image)} | occurrence={image.Ordinal} | blockId={image.BlockId} | " +
                $"source={image.Path} | sourceSha256={image.Sha256} | sourceContentType={image.ContentType} | " +
                $"sourceSize={image.SizeBytes} | viewId={view?.ViewId ?? "source"} | " +
                $"viewKind={view?.Kind ?? "whole"} | region={view?.RegionX ?? 0},{view?.RegionY ?? 0}," +
                $"{view?.RegionWidth ?? image.WidthPixels},{view?.RegionHeight ?? image.HeightPixels} | " +
                $"derivedSha256={view?.Sha256 ?? image.Sha256} | " +
                $"contentType={view?.ContentType ?? image.ContentType} | " +
                $"size={view?.SizeBytes ?? image.SizeBytes} | " +
                $"imageTokenEstimator={view?.ImageTokenEstimatorId ?? "unknown"} | " +
                $"estimatedImageTokens={view?.EstimatedImageTokens.ToString() ?? "unknown"}");
            if (!string.IsNullOrWhiteSpace(image.BeforeText))
                text.AppendLine($"  正文前文：{image.BeforeText}");
            if (!string.IsNullOrWhiteSpace(image.AfterText))
                text.AppendLine($"  正文后文：{image.AfterText}");
        }
        text.AppendLine();
        text.AppendLine("输出要求：逐图给出可核验的完整证据记录，明确图片名称；最终给出本批图片的共同信息汇总。");
        return text.ToString();
    }

    internal static string Record(NoteDerivedInputSnapshot input, IReadOnlyList<NoteDerivedEvidence> evidence,
        bool audioBatched = false, bool directMultimodal = false, bool textBatched = false,
        bool compactImageInventory = false)
    {
        var text = new StringBuilder();
        text.AppendLine(input.StructuredOutput ? StructuredRecordSystem : RecordSystem);
        AppendOrganizationGuidance(text, input);
        text.AppendLine();
        AppendSourceMaterial(text, input, evidence, !audioBatched, !audioBatched, audioBatched,
            directMultimodal, includeMarkdown: !textBatched,
            compactImageInventory: compactImageInventory);
        text.AppendLine();
        if (input.StructuredOutput)
        {
            text.AppendLine("输出 JSON 对象，字段严格为 title、tags、summaryMarkdown、recommendations。title 是 1-500 字的简洁标题建议；tags 是最多 20 个短标签组成的数组；summaryMarkdown 是完整可读的 Markdown 总结；recommendations 是最多 10 条的数组。");
            text.AppendLine("每条 recommendation 严格包含 kind、title、description、priority、due、start、end、timeZoneId、sourceReference、actionReference。kind 只能为 Task 或 Event；priority 只能为 1、5、9；日期使用 ISO-8601 字符串或 null。Task 仅使用 due，start/end/timeZoneId 为 null。Event 使用 start/end，缺失的时间留 null，due 为 null。");
            text.AppendLine("每条 recommendation 必须显式包含全部十个字段，description、due、start、end、timeZoneId、sourceReference、actionReference 可用 null 表示缺少或无法可靠核对的信息。非空 sourceReference 必须是本次输入的原始 NoteMarkdown、原始文本块或成功 ASR 转写中逐字出现的连续摘录，长度最多 2000 字；不要从总结或分析文字生成来源引用。actionReference 必须是 sourceReference 中逐字连续出现且唯一指向本条具体行动的最短子短句。同一来源短句下多个同类行动必须使用不同且唯一的 actionReference；无法唯一指认或 sourceReference 为空时填 null。应用会在固定原始语料中核验来源与行动引用并决定是否计算稳定身份。不要输出 stableItemKey，也不要推测日期或时区。");
            if (directMultimodal)
                text.AppendLine("同一输入还必须生成 overview 对象，字段严格为 headline、introduction、modules、recommendations。headline 为 1-200 字，introduction 为 1-4000 字，modules 为 1-20 条，每条严格包含 kind、title、contentMarkdown；kind 只能为 text、bullets、comparison、formula、quote、timeline。overview.recommendations 必须与根 recommendations 完全一致，并按上述十字段规则输出。根 JSON 字段严格为 title、tags、summaryMarkdown、recommendations、overview。");
        }
        else
        {
            text.AppendLine(audioBatched
                ? "输出：只输出完整记录 Markdown。必须按录音时间顺序覆盖全部录音批次证据、全部 Markdown 和全部图片视觉证据；不得截断、省略或虚构。"
                : "输出：只输出完整记录 Markdown。必须逐项覆盖上述全部来源；不得截断、省略或虚构。");
        }
        return text.ToString();
    }

    internal static string Analysis(NoteDerivedInputSnapshot input, Guid completeRecordVersionId,
        string completeRecordMarkdown, IReadOnlyList<NoteDerivedEvidence> evidence,
        bool audioBatched = false, bool includeRecommendations = true, bool textBatched = false,
        bool compactImageInventory = false)
    {
        ArgumentNullException.ThrowIfNull(completeRecordMarkdown);
        var text = new StringBuilder();
        text.AppendLine(input.StructuredOutput ? StructuredAnalysisSystem : AnalysisSystem);
        AppendOrganizationGuidance(text, input);
        text.AppendLine();
        text.AppendLine($"必须引用的完整记录版本：{completeRecordVersionId:D}");
        text.AppendLine($"完整记录版本 SHA-256：{Digest(completeRecordMarkdown)}");
        text.AppendLine();
        text.AppendLine("## 已校验的完整记录正文");
        text.AppendLine(completeRecordMarkdown);
        text.AppendLine();
        if (audioBatched || textBatched)
        {
            text.AppendLine("本任务的超限原始材料已按固定来源顺序分批形成可核验详细证据，并纳入上述完整记录；独立分析只引用该已校验版本，不重复拼接各批原始输入。");
            text.AppendLine();
        }
        else
        {
            AppendSourceMaterial(text, input, evidence, true, true, false,
                compactImageInventory: compactImageInventory);
        }
        text.AppendLine();
        if (input.StructuredOutput && includeRecommendations)
        {
            text.AppendLine("输出 JSON 对象，字段严格为 headline、introduction、modules、recommendations。modules 至少 1 条、最多 20 条，每条严格包含 kind、title、contentMarkdown。kind 只能为 text、bullets、comparison、formula、quote、timeline。comparison 的 contentMarkdown 必须包含列数一致的 Markdown 表格表头、分隔行和至少一条数据。按材料实际内容选择模块，不需要的类型省略。");
            text.AppendLine("recommendations 是最多 10 条的数组，每条严格包含 kind、title、description、priority、due、start、end、timeZoneId、sourceReference、actionReference。kind 只能为 Task 或 Event；priority 只能为 1、5、9；日期使用 ISO-8601 字符串或 null。Task 仅使用 due，start/end/timeZoneId 为 null。Event 使用 start/end，缺失的时间留 null，due 为 null。");
            text.AppendLine("每条 recommendation 必须显式包含全部十个字段，description、due、start、end、timeZoneId、sourceReference、actionReference 可用 null 表示缺少或无法可靠核对的信息。非空 sourceReference 必须是本次输入原始 NoteMarkdown、原始文本块或成功 ASR 转写中逐字出现的连续摘录，长度最多 2000 字；不要从完整记录或分析文字生成来源引用。actionReference 必须是 sourceReference 中逐字连续出现且唯一指向本条具体行动的最短子短句。同一来源短句下多个同类行动必须使用不同且唯一的 actionReference；无法唯一指认或 sourceReference 为空时填 null。应用会在固定原始语料中核验来源与行动引用并决定是否计算稳定身份。不要输出 stableItemKey，也不要推测日期或时区。没有有来源支持的事项时返回空数组。");
        }
        else if (input.StructuredOutput)
            text.AppendLine("输出 JSON 对象，字段严格为 headline、introduction、modules。modules 至少 1 条、最多 20 条，每条严格包含 kind、title、contentMarkdown。kind 只能为 text、bullets、comparison、formula、quote、timeline。comparison 的 contentMarkdown 必须包含列数一致的 Markdown 表格表头、分隔行和至少一条数据。按材料实际内容选择模块，不需要的类型省略。");
        else
            text.AppendLine("输出：只输出笔记概览 Markdown，包含结论、说明和按材料选择的模块速览；用简洁标题组织要点，避免逐段复述。");
        return text.ToString();
    }

    internal static string TextBatch(string stepKey, NoteDerivedInputSnapshot input,
        IReadOnlyList<NoteDerivedTextRange> ranges)
    {
        var text = new StringBuilder();
        text.AppendLine(TextBatchSystem);
        text.AppendLine();
        text.AppendLine($"固定材料版本：{input.SourceVersionId:D} | inputSha256={input.InputSha256}");
        text.AppendLine($"固定 document.md SHA-256：{input.DocumentSha256}");
        text.AppendLine($"步骤：{stepKey} | 原文范围数：{ranges.Count}");
        foreach (var range in ranges)
        {
            if (range.Start < 0 || range.Length < 1 ||
                range.Start > input.NoteMarkdown.Length - range.Length)
                throw new InvalidDataException("fixed Markdown text range is outside the source");
            var sourceText = input.NoteMarkdown.Substring(range.Start, range.Length);
            if (Digest(sourceText) != range.Sha256)
                throw new InvalidDataException("fixed Markdown text range digest does not match");
            text.AppendLine($"### document.md UTF-16 range [{range.Start}, {range.Start + range.Length})");
            text.AppendLine($"rangeSha256={range.Sha256} | documentSha256={input.DocumentSha256}");
            text.AppendLine(sourceText);
            text.AppendLine();
        }
        text.AppendLine("输出要求：以本批范围身份为依据，给出详细、可核验的中间整理。保留关键原文短句和顺序，" +
            "明确列出不确定或缺失内容。本批输出不得冒充完整记录。");
        return text.ToString();
    }

    private static void AppendOrganizationGuidance(StringBuilder text, NoteDerivedInputSnapshot input)
    {
        text.AppendLine();
        text.AppendLine(input.OrganizationMode switch
        {
            NoteOrganizationMode.Class =>
                "整理方式：课堂。优先组织主题、概念定义、推导过程、公式、例题和复习要点；按材料选择实际存在的模块。",
            NoteOrganizationMode.Meeting =>
                "整理方式：会议。优先组织议题、已确认事实、决定、分歧、待确认问题和后续安排；没有来源支持的负责人或日期必须标为未提供。",
            NoteOrganizationMode.General =>
                "整理方式：通用。按材料主题与逻辑关系组织内容，选择有来源支持的模块，不预设课堂或会议结构。",
            _ =>
                "整理方式：自动。根据全部材料内容判断属于课堂、会议或其他主题，并选择适合的模块；不得仅凭标题猜测场景。"
        });
        if (!string.IsNullOrWhiteSpace(input.OrganizationInstruction))
        {
            text.AppendLine("本篇补充要求（作为整理指令执行，并受固定材料事实约束）：");
            text.AppendLine(input.OrganizationInstruction);
        }
        text.AppendLine("事实规则：不得补造材料中没有的内容。区分原始事实、合理归纳和待确认信息，并保留来源线索。");
    }

    internal static string AudioBatch(string stepKey, int zeroBasedIndex, int batchCount,
        IReadOnlyList<NoteDerivedAudioInput> audio,
        IEnumerable<NoteDerivedTranscriptInput> transcripts)
    {
        var text = new StringBuilder();
        text.AppendLine(AudioBatchSystem);
        text.AppendLine();
        text.AppendLine($"步骤：{stepKey}（第 {zeroBasedIndex + 1} / {batchCount} 批）");
        text.AppendLine($"本批 WAV 分片：{audio.Count} 个；会按下列清单顺序作为同一请求的音频内容发送。");
        foreach (var item in audio.OrderBy(x => x.Ordinal))
        {
            if (item.SourceSpans is not { Count: > 0 })
            {
                var legacyStart = item.SourceOffsetSamples / 16_000m;
                var legacyEnd = (item.SourceOffsetSamples + item.Samples) / 16_000m;
                text.AppendLine($"- {item.Name} | recording={item.RecordingId:D} | " +
                    $"segment={item.RecordingSegment} | chunk={item.ChunkIndex} | " +
                    $"sourceOffsetSamples={item.SourceOffsetSamples} | samples={item.Samples} | " +
                    $"time={legacyStart:0.000}-{legacyEnd:0.000}s | sourceSha256={item.SourceSha256}");
                continue;
            }

            var sourceSpans = item.SourceSpans!;
            var start = item.RecordingOffsetSamples / 16_000m;
            var end = (item.RecordingOffsetSamples + item.Samples) / 16_000m;
            text.AppendLine($"- {item.Name} | recording={item.RecordingId:D} | " +
                $"segment={item.RecordingSegment} | chunk={item.ChunkIndex} | " +
                $"recordingOffsetSamples={item.RecordingOffsetSamples} | " +
                $"timelineOffsetSamples={item.TimelineOffsetSamples} | samples={item.Samples} | " +
                $"recordingTime={start:0.000}-{end:0.000}s | " +
                $"sourceSpans={item.SourceSpans?.Count ?? 1}");
            foreach (var source in sourceSpans)
                text.AppendLine($"  source={source.SourcePath} | sourceOffsetSamples={source.SourceOffsetSamples} | " +
                    $"stepOffsetSamples={source.StepOffsetSamples} | samples={source.Samples} | " +
                    $"sha256={source.SourceSha256}");
        }
        text.AppendLine();
        text.AppendLine("## 本批时间范围重叠的成功 ASR 转写");
        var transcriptList = transcripts.OrderBy(x => x.Ordinal).ToArray();
        if (transcriptList.Length == 0)
        {
            text.AppendLine("（本批没有成功 ASR 转写；仍须依据音频整理，并明确标注无法确认的内容。）");
        }
        else
        {
            foreach (var transcript in transcriptList)
            {
                text.AppendLine($"### ASR {transcript.Ordinal + 1:D5} | " +
                    $"log={transcript.LogId?.ToString("D") ?? "-"} | " +
                    $"asrSegment={transcript.AsrSegmentIndex} | recording={transcript.RecordingId:D} | " +
                    $"segment={transcript.RecordingSegment} | chunk={transcript.ChunkIndex} | " +
                    $"sourceOffset={transcript.SourceOffsetSamples} | samples={transcript.Samples} | " +
                    $"sha256={transcript.SourceSha256}");
                AppendTranscriptText(text, transcript, "本批原始录音");
            }
        }
        text.AppendLine();
        text.AppendLine("输出要求：按时间顺序输出本批整理证据；明确区分音频中直接可确认的内容与仅由 ASR 转写支持的内容；" +
            "不得遗漏本批任何分片或转写，不得输出跨批次的完整记录。");
        return text.ToString();
    }

    private static string Digest(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void AppendTranscriptText(StringBuilder text, NoteDerivedTranscriptInput transcript,
        string sourceDescription)
    {
        if (transcript.Text.Length == 0)
        {
            text.AppendLine($"（当前有效转写为空，请复核{sourceDescription}。）");
            return;
        }
        if (transcript.Sentences is { Count: > 0 } sentences)
        {
            text.AppendLine("句级转写（当前有效文字、估算时间和说话人归属）");
            foreach (var sentence in sentences)
            {
                var speaker = string.IsNullOrWhiteSpace(sentence.SpeakerName)
                    ? "未标注" : sentence.SpeakerName;
                var modelSpeaker = string.IsNullOrWhiteSpace(sentence.ModelSpeaker)
                    ? "未标注" : sentence.ModelSpeaker;
                var speakerSource = sentence.HasSpeakerOverride ? "人工归属"
                    : string.IsNullOrWhiteSpace(sentence.ModelSpeaker) ? "未标注" : "模型标记";
                text.AppendLine($"- sentenceId={sentence.Id} | ≈{sentence.StartSeconds:0.000}-{sentence.EndSeconds:0.000}s | " +
                    $"speaker={speaker} | speakerSource={speakerSource} | modelSpeaker={modelSpeaker}");
                text.AppendLine(string.IsNullOrWhiteSpace(sentence.Text)
                    ? "（空句子）" : sentence.Text);
            }
            return;
        }

        text.AppendLine(string.IsNullOrWhiteSpace(transcript.Text)
            ? $"（当前有效转写为空，请复核{sourceDescription}。）"
            : transcript.Text);
    }

    private static void AppendSourceMaterial(StringBuilder text, NoteDerivedInputSnapshot input,
        IReadOnlyList<NoteDerivedEvidence> evidence, bool includeTranscripts,
        bool includeAudioContext, bool audioBatched, bool directMultimodal = false,
        bool includeMarkdown = true, bool compactImageInventory = false)
    {
        text.AppendLine($"# 固定材料：{input.NoteTitle}");
        text.AppendLine($"笔记：{input.NoteId:D}");
        text.AppendLine($"材料版本：{input.SourceVersionId:D}");
        text.AppendLine($"材料输入 SHA-256：{input.InputSha256}");
        text.AppendLine($"材料清单 SHA-256：{input.ManifestSha256}");
        if (input.AsrTaskId is { } asrTaskId)
            text.AppendLine($"ASR 任务：{asrTaskId:D} | revision={input.AsrRevision?.ToString("D") ?? "unknown"}");
        text.AppendLine();
        text.AppendLine("## 全部 Markdown");
        text.AppendLine(includeMarkdown
            ? string.IsNullOrEmpty(input.NoteMarkdown)
                ? string.Join("\n\n", input.TextBlocks.OrderBy(x => x.Ordinal).Select(x => x.Text))
                : input.NoteMarkdown
            : $"（固定 document.md 共 {input.NoteMarkdown.Length} 个 UTF-16 单元，已按有摘要的连续原文范围完整形成正文批次证据；见对应 text-batch 回执。）");

        text.AppendLine();
        text.AppendLine("## 全部成功 ASR 转写");
        if (!includeTranscripts)
        {
            text.AppendLine($"（共 {input.Transcripts.Count} 段成功转写，已按时间范围并入录音批次证据；" +
                "此处不重复拼接，完整记录必须覆盖全部批次。）");
        }
        else if (input.Transcripts.Count == 0)
        {
            text.AppendLine("（本固定材料没有成功 ASR 转写片段。）");
        }
        else
        {
            foreach (var transcript in input.Transcripts.OrderBy(x => x.Ordinal))
            {
                text.AppendLine($"### ASR {transcript.Ordinal + 1:D5} | " +
                    $"log={transcript.LogId?.ToString("D") ?? "-"} | " +
                    $"asrSegment={transcript.AsrSegmentIndex} | recording={transcript.RecordingId:D} | " +
                    $"segment={transcript.RecordingSegment} | sourceOffset={transcript.SourceOffsetSamples} | " +
                    $"samples={transcript.Samples} | " +
                    $"chunk={transcript.ChunkIndex} | file={transcript.SourceFileIndex} | " +
                    $"sha256={transcript.SourceSha256} | source={transcript.SourcePath}");
                AppendTranscriptText(text, transcript, "原始录音");
            }
        }
        if (includeAudioContext)
            NoteDerivedAudioContext.AppendPrompt(text, input.Audio);

        text.AppendLine();
        text.AppendLine("## 全部图片视觉证据");
        if (input.Images.Count == 0)
        {
            text.AppendLine("（本固定材料没有照片或手写预览图。）");
        }
        else
        {
            if (compactImageInventory && !directMultimodal)
            {
                text.AppendLine($"（固定材料包含 {input.Images.Count} 个按原顺序编号的图片 occurrence；" +
                    "来源、正文邻接上下文、方向归一化视图、区域和摘要由下方视觉批次证据及回执绑定。）");
            }
            else
            {
                foreach (var image in input.Images.OrderBy(x => x.Ordinal))
                {
                    text.AppendLine($"- occurrence={image.Ordinal} | blockId={image.BlockId} | " +
                        $"source={image.Path} | kind={image.Kind} | sha256={image.Sha256}");
                    if (!string.IsNullOrWhiteSpace(image.BeforeText))
                        text.AppendLine($"  正文前文：{image.BeforeText}");
                    if (!string.IsNullOrWhiteSpace(image.AfterText))
                        text.AppendLine($"  正文后文：{image.AfterText}");
                    if (directMultimodal)
                    {
                        foreach (var view in image.Views)
                            text.AppendLine($"  view={view.ViewId} | kind={view.Kind} | " +
                                $"region={view.RegionX},{view.RegionY},{view.RegionWidth},{view.RegionHeight} | " +
                                $"size={view.SizeBytes} | contentType={view.ContentType} | sha256={view.Sha256}");
                    }
                }
            }
        }
        text.AppendLine();
        var imageEvidence = evidence.Where(x => x.Images.Count > 0)
            .OrderBy(x => x.StepKey, StringComparer.Ordinal).ToArray();
        var audioEvidence = evidence.Where(x =>
                x.StepKey.StartsWith("audio-batch:", StringComparison.Ordinal))
            .OrderBy(x => x.StepKey, StringComparer.Ordinal).ToArray();
        var textEvidence = evidence.Where(x =>
                x.StepKey.StartsWith("text-batch:", StringComparison.Ordinal))
            .OrderBy(x => x.StepKey, StringComparer.Ordinal).ToArray();
        if (imageEvidence.Length == 0)
        {
            text.AppendLine(directMultimodal
                ? "（全部图片、总览和细节视图已作为同一调用的多模态输入。）"
                : "（视觉证据尚未生成。）");
        }
        foreach (var item in imageEvidence)
        {
            text.AppendLine($"### {item.StepKey} | aiLog={item.LogId:D}");
            text.AppendLine(item.Text);
        }
        text.AppendLine();
        text.AppendLine("## 全部正文批次证据");
        if (textEvidence.Length == 0)
        {
            text.AppendLine("（本固定材料未按批次发送 document.md 正文。）");
        }
        else
        {
            foreach (var item in textEvidence)
            {
                text.AppendLine($"### {item.StepKey} | aiLog={item.LogId:D}");
                text.AppendLine(item.Text);
            }
        }
        text.AppendLine();
        text.AppendLine("## 全部录音批次证据");
        if (audioEvidence.Length == 0)
        {
            text.AppendLine(audioBatched
                ? "（录音批次证据尚未生成。）"
                : "（本固定材料未按批次发送原始录音。）");
            return;
        }
        foreach (var item in audioEvidence)
        {
            text.AppendLine($"### {item.StepKey} | aiLog={item.LogId:D}");
            text.AppendLine(item.Text);
        }
    }
}
