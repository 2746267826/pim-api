using System.Text;
using Pim.Core.Notes;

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
        var steps = new List<NoteDerivedPlanStep>();
        var batches = BuildImageBatches(input.Images, issues);
        foreach (var (index, images) in batches.Select((value, index) => (index, value)))
        {
            var key = NoteDerivedPrompts.ImageBatchKey(index);
            var prompt = NoteDerivedPrompts.ImageEvidence(key, images);
            steps.Add(new(key, NoteDerivedStepKind.ImageEvidence, [], images, prompt.Length));
        }

        ValidateTranscripts(input.Transcripts, issues);
        ValidateAudio(input.Audio, issues);
        var imageKeys = steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence)
            .Select(x => x.Key).ToArray();
        var audioBatchMode = input.Audio.Count > 0 && !FitsSingleAudioCall(input.Audio);
        var audioKeys = new List<string>();
        if (audioBatchMode)
        {
            var audioBatches = BuildAudioBatches(input, issues, batches.Count);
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
        var recordPrompt = NoteDerivedPrompts.Record(input, [], audioBatchMode);
        if (recordPrompt.Length > NoteDerivedLimits.MaxSynthesisInputChars)
            issues.Add(new("record_input_too_large",
                $"完整记录基础输入为 {recordPrompt.Length} 字符，超过 SDK 实际输入上限 {NoteDerivedLimits.MaxSynthesisInputChars}；未截断且不会发送",
                StepKey: NoteDerivedPrompts.RecordKey));
        steps.Add(new(NoteDerivedPrompts.RecordKey, NoteDerivedStepKind.RecordSynthesis,
            imageKeys.Concat(audioKeys).ToArray(), [], recordPrompt.Length,
            audioBatchMode ? [] : input.Audio));

        var analysisPrompt = NoteDerivedPrompts.Analysis(input, Guid.Empty, "", [], audioBatchMode);
        if (analysisPrompt.Length > NoteDerivedLimits.MaxSynthesisInputChars)
            issues.Add(new("analysis_input_too_large",
                $"独立分析基础输入为 {analysisPrompt.Length} 字符，超过 SDK 实际输入上限 {NoteDerivedLimits.MaxSynthesisInputChars}；未截断且不会发送",
                StepKey: NoteDerivedPrompts.AnalysisKey));
        steps.Add(new(NoteDerivedPrompts.AnalysisKey, NoteDerivedStepKind.AnalysisSynthesis,
            [NoteDerivedPrompts.RecordKey], [], analysisPrompt.Length,
            audioBatchMode ? [] : input.Audio));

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

    private bool FitsSingleAudioCall(IReadOnlyList<NoteDerivedAudioInput> audio)
    {
        if (audio.Count == 0 || audio.Count > NoteDerivedAudioContext.MaxSlices) return false;
        long total = 0;
        foreach (var item in audio)
        {
            if (item.SizeBytes > NoteDerivedAudioContext.MaxBytes) return false;
            if (total > long.MaxValue - item.SizeBytes) return false;
            total += item.SizeBytes;
            if (total > Math.Min(NoteDerivedAudioContext.MaxBytes, MaxBatchBytes)) return false;
        }
        return true;
    }

    private int MaxBatchBytes => Math.Clamp(_audio.MaxBatchBytes, 1024,
        NoteDerivedAudioContext.MaxBytes);
    private int MaxBatches => Math.Clamp(_audio.MaxBatches, 1,
        NoteDerivedAudioContextOptions.HardMaxBatches);
    private long MaxTotalBytes => Math.Clamp(_audio.MaxTotalBytes,
        NoteDerivedAudioContext.MaxBytes, NoteDerivedAudioContextOptions.HardMaxTotalBytes);

    private List<NoteDerivedPlanStep> BuildAudioBatches(NoteDerivedInputSnapshot input,
        List<NoteDerivedIssueDto> issues, int imageBatchCount)
    {
        var ordered = input.Audio.OrderBy(x => x.Ordinal).ToArray();
        var batches = new List<List<NoteDerivedAudioInput>>();
        var current = new List<NoteDerivedAudioInput>();
        long currentBytes = 0;
        foreach (var slice in ordered)
        {
            if (slice.SizeBytes is < 1 or > NoteDerivedAudioContext.MaxBytes) continue;
            if (slice.SizeBytes > MaxBatchBytes)
            {
                issues.Add(new("audio_batch_slice_too_large",
                    $"单个原始录音片段为 {slice.SizeBytes} 字节，超过单批 {MaxBatchBytes} 字节预算；未截断、未发送",
                    slice.Path));
                return [];
            }
            if (current.Count > 0 && (current.Count >= NoteDerivedAudioContext.MaxSlices ||
                currentBytes + slice.SizeBytes > MaxBatchBytes))
            {
                batches.Add(current);
                current = [];
                currentBytes = 0;
            }
            current.Add(slice);
            currentBytes = checked(currentBytes + slice.SizeBytes);
        }
        if (current.Count > 0) batches.Add(current);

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

        var transcriptBatch = new Dictionary<int, int>();
        foreach (var transcript in input.Transcripts.OrderBy(x => x.Ordinal))
        {
            for (var index = 0; index < batches.Count; index++)
            {
                if (!batches[index].Any(slice => Overlaps(transcript, slice))) continue;
                transcriptBatch[transcript.Ordinal] = index;
                break;
            }
        }

        var skeleton = NoteDerivedPrompts.Record(input, [], audioBatched: true).Length;
        // Reserve the maximum image evidence the record prompt can accept. Otherwise a plan can
        // pass here, send every audio batch, and only then fail the record input limit.
        var imageReserve = imageBatchCount *
            (long)(NoteDerivedLimits.MaxEvidenceCharsPerStep + 128);
        var reserve = 512L + batches.Count * 128L;
        var available = NoteDerivedLimits.MaxSynthesisInputChars - skeleton - reserve - imageReserve;
        var perBatchLimit = available <= 0 ? 0 :
            (int)Math.Min(NoteDerivedLimits.MaxEvidenceCharsPerStep, available / batches.Count);
        if (perBatchLimit < 1000)
        {
            issues.Add(new("audio_evidence_budget_insufficient",
                $"完整记录基础输入已占用 {skeleton} 字符，图片证据预留 {imageReserve} 字符，" +
                $"无法为 {batches.Count} 个录音批次各保留至少 1000 字符的整理证据；未截断、未发送"));
            return [];
        }

        var result = new List<NoteDerivedPlanStep>(batches.Count);
        for (var index = 0; index < batches.Count; index++)
        {
            var key = NoteDerivedPrompts.AudioBatchKey(index);
            var audio = batches[index].ToArray();
            var transcriptOrdinals = transcriptBatch
                .Where(item => item.Value == index)
                .Select(item => item.Key)
                .OrderBy(ordinal => ordinal)
                .ToArray();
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
                Audio: audio, TranscriptOrdinals: transcriptOrdinals,
                MaxOutputCharacters: perBatchLimit));
        }
        return result;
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
        IReadOnlyList<NoteDerivedImageInput> source, List<NoteDerivedIssueDto> issues)
    {
        if (source.Count > NoteDerivedLimits.MaxImages)
            issues.Add(new("image_count_limit",
                $"材料包含 {source.Count} 张照片/手写预览图，超过单次派生上限 {NoteDerivedLimits.MaxImages}；全部保留且不截断"));

        var valid = new List<NoteDerivedImageInput>();
        var ordinals = new HashSet<int>();
        var fileIndexes = new HashSet<int>();
        foreach (var image in source.OrderBy(x => x.Ordinal))
        {
            if (!ordinals.Add(image.Ordinal))
                issues.Add(new("image_duplicate_ordinal", "图片材料顺序标识重复", image.Path));
            if (!fileIndexes.Add(image.FileIndex))
                issues.Add(new("image_duplicate_file", "图片材料文件标识重复", image.Path));
            if (image.Kind is not ("Photo" or "InkPreview"))
            {
                issues.Add(new("image_kind_invalid", "图片材料类型不是 Photo 或 InkPreview", image.Path));
                continue;
            }
            if (image.ContentType is not ("image/png" or "image/jpeg"))
            {
                var code = image.Path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                    ? "image_webp_unsupported" : "image_type_unsupported";
                issues.Add(new(code, "视觉 SDK 仅接受 PNG/JPEG；WebP 或其他类型必须阻断，不转码、不截断", image.Path));
                continue;
            }
            if (image.SizeBytes is < 1 or > NoteDerivedLimits.MaxImageBytes)
            {
                issues.Add(new("image_size_limit",
                    $"图片大小为 {image.SizeBytes} 字节，不符合单图 1-{NoteDerivedLimits.MaxImageBytes} 字节限制；不压缩、不截断",
                    image.Path));
                continue;
            }
            if (image.Sha256 is not { Length: 64 } ||
                image.Sha256.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            {
                issues.Add(new("image_hash_invalid", "图片 SHA-256 无效", image.Path));
                continue;
            }
            if (image.Sha256 != image.Sha256.ToLowerInvariant())
            {
                issues.Add(new("image_hash_invalid", "图片 SHA-256 必须使用小写十六进制", image.Path));
                continue;
            }
            valid.Add(image);
        }

        var batches = new List<IReadOnlyList<NoteDerivedImageInput>>();
        var current = new List<NoteDerivedImageInput>();
        long currentBytes = 0;
        foreach (var image in valid)
        {
            var exceeds = current.Count == NoteDerivedLimits.MaxImagesPerVisionCall ||
                currentBytes + image.SizeBytes > NoteDerivedLimits.MaxVisionCallBytes;
            if (exceeds)
            {
                batches.Add(current.ToArray());
                current.Clear();
                currentBytes = 0;
            }
            current.Add(image);
            currentBytes = checked(currentBytes + image.SizeBytes);
        }
        if (current.Count > 0) batches.Add(current.ToArray());
        if (batches.Count > NoteDerivedLimits.MaxVisionCalls)
            issues.Add(new("vision_batch_limit",
                $"材料需要 {batches.Count} 批视觉调用，超过上限 {NoteDerivedLimits.MaxVisionCalls}；未减少、转码或截断任何图片"));
        return batches;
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
        List<NoteDerivedIssueDto> issues)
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
            if (item.SizeBytes > NoteDerivedAudioContext.MaxBytes)
                issues.Add(new("audio_slice_too_large",
                    $"单个原始录音片段为 {item.SizeBytes} 字节，超过单次 {NoteDerivedAudioContext.MaxBytes} 字节上限；未截断",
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
        if (total > Math.Clamp(_audio.MaxTotalBytes, NoteDerivedAudioContext.MaxBytes,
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
    internal const string RecordPurpose = "note.derived.record-synthesis";
    internal const string AnalysisPurpose = "note.derived.analysis-synthesis";
    internal const string PromptVersion = "note-derived-prompts-v7";

    internal static string PromptVersionForPlan(string planVersion) =>
        planVersion switch
        {
            "note-derived-v2" => "note-derived-prompts-v2",
            "note-derived-v3" => "note-derived-prompts-v4",
            "note-derived-v4" => "note-derived-prompts-v5",
            "note-derived-v5" => "note-derived-prompts-v6",
            _ => PromptVersion
        };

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

    internal static string ImageBatchKey(int zeroBasedIndex) => $"image-batch:{zeroBasedIndex + 1:D4}";
    internal static string AudioBatchKey(int zeroBasedIndex) => $"audio-batch:{zeroBasedIndex + 1:D4}";

    internal static string ImageName(NoteDerivedImageInput image)
    {
        var extension = Path.GetExtension(image.Path).ToLowerInvariant();
        var prefix = image.Sha256.Length >= 12 ? image.Sha256[..12] : image.Sha256;
        var kind = image.Kind == "Photo" ? "photo" : "ink";
        return $"{image.Ordinal:D4}-{prefix}-{kind}{extension}";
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
            text.AppendLine($"- {ImageName(image)} | source={image.Path} | sha256={image.Sha256} | " +
                $"kind={image.Kind} | contentType={image.ContentType} | size={image.SizeBytes}");
        }
        text.AppendLine();
        text.AppendLine("输出要求：逐图给出可核验的完整证据记录，明确图片名称；最终给出本批图片的共同信息汇总。");
        return text.ToString();
    }

    internal static string Record(NoteDerivedInputSnapshot input, IReadOnlyList<NoteDerivedEvidence> evidence,
        bool audioBatched = false)
    {
        var text = new StringBuilder();
        text.AppendLine(input.StructuredOutput ? StructuredRecordSystem : RecordSystem);
        AppendOrganizationGuidance(text, input);
        text.AppendLine();
        AppendSourceMaterial(text, input, evidence, !audioBatched, !audioBatched, audioBatched);
        text.AppendLine();
        if (input.StructuredOutput)
        {
            text.AppendLine("输出 JSON 对象，字段严格为 title、tags、summaryMarkdown、recommendations。title 是 1-500 字的简洁标题建议；tags 是最多 20 个短标签组成的数组；summaryMarkdown 是完整可读的 Markdown 总结；recommendations 是最多 10 条的数组。");
            text.AppendLine("每条 recommendation 严格包含 kind、title、description、priority、due、start、end、timeZoneId、sourceReference、actionReference。kind 只能为 Task 或 Event；priority 只能为 1、5、9；日期使用 ISO-8601 字符串或 null。Task 仅使用 due，start/end/timeZoneId 为 null。Event 使用 start/end，缺失的时间留 null，due 为 null。");
            text.AppendLine("每条 recommendation 必须显式包含全部十个字段，description、due、start、end、timeZoneId、sourceReference、actionReference 可用 null 表示缺少或无法可靠核对的信息。非空 sourceReference 必须是本次输入的原始 NoteMarkdown、原始文本块或成功 ASR 转写中逐字出现的连续摘录，长度最多 2000 字；不要从总结或分析文字生成来源引用。actionReference 必须是 sourceReference 中逐字连续出现且唯一指向本条具体行动的最短子短句。同一来源短句下多个同类行动必须使用不同且唯一的 actionReference；无法唯一指认或 sourceReference 为空时填 null。应用会在固定原始语料中核验来源与行动引用并决定是否计算稳定身份。不要输出 stableItemKey，也不要推测日期或时区。");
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
        bool audioBatched = false, bool includeRecommendations = true)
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
        if (audioBatched)
        {
            text.AppendLine("本任务的长录音已由受控批次按原始顺序整理为上述完整记录；独立分析只引用该已校验版本，不重复拼接各批原始分片。");
            text.AppendLine();
        }
        else
        {
            AppendSourceMaterial(text, input, evidence, true, true, false);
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
        bool includeAudioContext, bool audioBatched)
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
        text.AppendLine(string.IsNullOrEmpty(input.NoteMarkdown)
            ? string.Join("\n\n", input.TextBlocks.OrderBy(x => x.Ordinal).Select(x => x.Text))
            : input.NoteMarkdown);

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
            foreach (var image in input.Images.OrderBy(x => x.Ordinal))
                text.AppendLine($"- {ImageName(image)} | source={image.Path} | kind={image.Kind} | sha256={image.Sha256}");
        }
        text.AppendLine();
        var imageEvidence = evidence.Where(x => x.Images.Count > 0)
            .OrderBy(x => x.StepKey, StringComparer.Ordinal).ToArray();
        var audioEvidence = evidence.Where(x => x.Images.Count == 0)
            .OrderBy(x => x.StepKey, StringComparer.Ordinal).ToArray();
        if (imageEvidence.Length == 0)
        {
            text.AppendLine("（视觉证据尚未生成。）");
        }
        foreach (var item in imageEvidence)
        {
            text.AppendLine($"### {item.StepKey} | aiLog={item.LogId:D}");
            text.AppendLine(item.Text);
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
