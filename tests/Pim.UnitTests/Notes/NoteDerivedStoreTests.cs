using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-derived-store",
        Guid.NewGuid().ToString("N"));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _noteId = Guid.NewGuid();
    private readonly Guid _sourceVersionId = Guid.NewGuid();
    private NoteDerivedStore Store => new(Options.Create(new NoteMaterialUploadOptions { StorageRoot = _root }));

    [Fact]
    public async Task FirstGeneratedVersionBecomesHead_AndManualCasPreservesBothSides()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var same = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        Assert.Equal(artifact.ArtifactId, same.ArtifactId);

        var generated = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(generated, "模型完整记录"), default);
        var afterGenerated = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(generated, afterGenerated.HeadVersionId);

        var selected = await store.SelectHeadAsync(_owner, artifact.ArtifactId,
            new(afterGenerated.HeadRevision, generated), default);
        Assert.Equal(generated, selected.HeadVersionId);

        var manualA = Guid.NewGuid();
        var requestA = new SaveNoteDerivedManualRevisionRequest(
            manualA, selected.Revision, selected.HeadVersionId, "人工完整记录 A");
        var matched = await store.AppendManualAsync(_owner, artifact.ArtifactId, requestA, default);
        Assert.False(matched.HasConflict);
        Assert.True(matched.IsHead);
        Assert.Equal(manualA, matched.Artifact.HeadVersionId);

        var staleRevision = selected.Revision;
        var staleVersion = selected.HeadVersionId;
        var headRevision = matched.Artifact.Revision;
        var manualB = Guid.NewGuid();
        var requestB = new SaveNoteDerivedManualRevisionRequest(
            manualB, staleRevision, staleVersion, "并发人工完整记录 B");
        var conflicted = await store.AppendManualAsync(_owner, artifact.ArtifactId, requestB, default);
        Assert.True(conflicted.HasConflict);
        Assert.False(conflicted.IsHead);
        Assert.Equal(manualA, conflicted.Artifact.HeadVersionId);
        Assert.Equal(headRevision, conflicted.Artifact.Revision);

        var replay = await store.AppendManualAsync(_owner, artifact.ArtifactId, requestB, default);
        Assert.True(replay.HasConflict);
        Assert.False(replay.IsHead);
        Assert.Equal(manualB, replay.VersionId);
        Assert.Equal(manualA, replay.Artifact.HeadVersionId);

        var candidate = await store.GetVersionAsync(_owner, artifact.ArtifactId, manualB, default);
        Assert.Equal(manualA, candidate.ObservedHeadVersionId);
        Assert.Equal("并发人工完整记录 B", candidate.ContentMarkdown);
        Assert.True(candidate.HasConflict);

        var selectedB = await store.SelectHeadAsync(_owner, artifact.ArtifactId,
            new(conflicted.Artifact.Revision, manualB), default);
        Assert.Equal(manualB, selectedB.HeadVersionId);
        var replayA = await store.AppendManualAsync(_owner, artifact.ArtifactId, requestA, default);
        Assert.False(replayA.HasConflict);
        Assert.False(replayA.IsHead);
        Assert.Equal(manualB, replayA.Artifact.HeadVersionId);

        var error = await Assert.ThrowsAsync<DomainException>(() => store.AppendManualAsync(
            _owner, artifact.ArtifactId,
            requestB with { ContentMarkdown = "同一修订标识的另一份内容" }, default));
        Assert.Equal(40901, error.ErrorCode);
        var baseDrift = await Assert.ThrowsAsync<DomainException>(() => store.AppendManualAsync(
            _owner, artifact.ArtifactId,
            requestA with { ExpectedHeadRevision = Guid.NewGuid() }, default));
        Assert.Equal(40901, baseDrift.ErrorCode);
    }

    [Fact]
    public async Task ManualOverviewRevisionPersistsStructuredFieldsAndRestoresHeadsByCas()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.IndependentAnalysis, default);
        var generatedId = Guid.NewGuid();
        var generatedModule = new NoteDerivedOverviewModuleDto(
            "route", "text", "主线", "生成内容");
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(generatedId, "生成 Markdown", NoteDerivedArtifactKind.IndependentAnalysis) with
            {
                OverviewHeadline = "生成结论",
                OverviewIntroduction = "生成说明",
                OverviewModules = [generatedModule]
            }, default);
        var current = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);

        var manualId = Guid.NewGuid();
        var manualModule = generatedModule with { ContentMarkdown = "人工内容" };
        var mutation = await store.AppendManualAsync(_owner, artifact.ArtifactId,
            new SaveNoteDerivedManualRevisionRequest(manualId, current.HeadRevision,
                current.HeadVersionId, "客户端兼容正文", [manualModule], "人工结论", "人工说明",
                Guid.NewGuid()), default);
        var version = await store.GetVersionAsync(_owner, artifact.ArtifactId, manualId, default);

        Assert.True(mutation.IsHead);
        Assert.Equal("人工结论", version.OverviewHeadline);
        Assert.Equal("人工说明", version.OverviewIntroduction);
        Assert.Equal("route", Assert.Single(version.OverviewModules!).Key);
        Assert.Equal(string.Join(Environment.NewLine, new[]
        {
            "# 人工结论", "", "人工说明", "", "## 主线", "", "人工内容"
        }), version.ContentMarkdown);

        var conflict = await Assert.ThrowsAsync<DomainException>(() =>
            store.SelectHeadForHistoryAsync(_owner, artifact.ArtifactId,
                generatedId, current.HeadRevision, generatedId, Guid.NewGuid(), default));
        Assert.Equal(40901, conflict.ErrorCode);

        var undoOperationId = Guid.NewGuid();
        var undone = await store.SelectHeadForHistoryAsync(_owner, artifact.ArtifactId,
            manualId, mutation.Artifact.Revision, generatedId, undoOperationId, default);
        Assert.Equal(generatedId, undone.HeadVersionId);
        var replayedUndo = await store.SelectHeadForHistoryAsync(_owner, artifact.ArtifactId,
            manualId, Guid.NewGuid(), generatedId, undoOperationId, default);
        Assert.Equal(generatedId, replayedUndo.HeadVersionId);
        var wrongOperation = await Assert.ThrowsAsync<DomainException>(() =>
            store.SelectHeadForHistoryAsync(_owner, artifact.ArtifactId, generatedId,
                replayedUndo.Revision, generatedId, Guid.NewGuid(), default));
        Assert.Equal(40901, wrongOperation.ErrorCode);

        var staleRevision = undone.Revision;
        var movedAway = await store.SelectHeadAsync(_owner, artifact.ArtifactId,
            new(undone.Revision, manualId), default);
        Assert.Equal(manualId, movedAway.HeadVersionId);
        var movedBack = await store.SelectHeadAsync(_owner, artifact.ArtifactId,
            new(movedAway.Revision, generatedId), default);
        Assert.Equal(generatedId, movedBack.HeadVersionId);
        var staleCas = await Assert.ThrowsAsync<DomainException>(() =>
            store.SelectHeadForHistoryAsync(_owner, artifact.ArtifactId, generatedId,
                staleRevision, manualId, Guid.NewGuid(), default));
        Assert.Equal(40901, staleCas.ErrorCode);
        var afterStaleCas = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(generatedId, afterStaleCas.HeadVersionId);
        var redone = await store.SelectHeadForHistoryAsync(_owner, artifact.ArtifactId,
            generatedId, afterStaleCas.HeadRevision, manualId, Guid.NewGuid(), default);
        Assert.Equal(manualId, redone.HeadVersionId);
    }

    [Fact]
    public async Task MarkdownOnlyOverviewRevisionPreservesParentStructureForLegacyClients()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.IndependentAnalysis, default);
        var generatedId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(generatedId, "生成 Markdown", NoteDerivedArtifactKind.IndependentAnalysis) with
            {
                OverviewHeadline = "旧结论",
                OverviewIntroduction = "旧说明",
                OverviewModules = [new("route", "text", "旧模块", "旧正文")]
            }, default);
        var current = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        const string markdown = "# 新结论\n\n新说明\n\n## 新模块\n\n新正文";

        var mutation = await store.AppendManualAsync(_owner, artifact.ArtifactId,
            new SaveNoteDerivedManualRevisionRequest(Guid.NewGuid(), current.HeadRevision,
                current.HeadVersionId, markdown), default);
        var version = await store.GetVersionAsync(_owner, artifact.ArtifactId, mutation.VersionId,
            default);

        Assert.Equal("旧结论", version.OverviewHeadline);
        Assert.Equal("旧说明", version.OverviewIntroduction);
        Assert.Equal("route", Assert.Single(version.OverviewModules!).Key);
        Assert.Equal(markdown, version.ContentMarkdown);
    }

    [Fact]
    public async Task RegenerationDoesNotAdoptWhenOnlyOverviewModuleIdentityWasEdited()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.IndependentAnalysis, default);
        var generatedId = Guid.NewGuid();
        var generatedModule = new NoteDerivedOverviewModuleDto(
            "route", "text", "主线", "同一正文");
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(generatedId, "# 结论\n\n说明\n\n## 主线\n\n同一正文",
                NoteDerivedArtifactKind.IndependentAnalysis) with
            {
                OverviewHeadline = "结论",
                OverviewIntroduction = "说明",
                OverviewModules = [generatedModule]
            }, default);
        var current = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        var manualId = Guid.NewGuid();
        await store.AppendManualAsync(_owner, artifact.ArtifactId,
            new SaveNoteDerivedManualRevisionRequest(manualId, current.HeadRevision,
                current.HeadVersionId, "客户端正文会被重建",
                [generatedModule with { Key = "renamed-route" }], "结论", "说明", Guid.NewGuid()),
            default);

        var afterManual = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        var candidateId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(candidateId, "# 结论\n\n说明\n\n## 主线\n\n同一正文",
                NoteDerivedArtifactKind.IndependentAnalysis) with
            {
                OverviewHeadline = "结论",
                OverviewIntroduction = "说明",
                OverviewModules = [generatedModule]
            }, default);

        var final = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(afterManual.HeadVersionId, final.HeadVersionId);
        Assert.Equal(manualId, final.HeadVersionId);
    }

    [Fact]
    public async Task ManualOverviewChecksTheLengthOfRebuiltMarkdown()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.IndependentAnalysis, default);
        var generatedId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(generatedId, "生成 Markdown", NoteDerivedArtifactKind.IndependentAnalysis) with
            {
                OverviewHeadline = "结论",
                OverviewIntroduction = "说明"
            }, default);
        var current = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        var modules = Enumerable.Range(0, 20).Select(index =>
            new NoteDerivedOverviewModuleDto($"module-{index}", "text", "模块",
                new string('x', 50_000))).ToArray();

        var error = await Assert.ThrowsAsync<DomainException>(() => store.AppendManualAsync(
            _owner, artifact.ArtifactId,
            new SaveNoteDerivedManualRevisionRequest(Guid.NewGuid(), current.HeadRevision,
                current.HeadVersionId, "短客户端正文", modules, "结论", "说明", Guid.NewGuid()),
            default));

        Assert.Equal(41301, error.ErrorCode);
    }

    [Fact]
    public async Task NewGenerationPreservesChangedManualHead_EvenWhenContentMatches()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var first = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(first, "模型基线一"), default);
        var initial = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);

        var manualId = Guid.NewGuid();
        var manual = await store.AppendManualAsync(_owner, artifact.ArtifactId,
            new(manualId, initial.HeadRevision, initial.HeadVersionId, "人工修改"), default);
        Assert.True(manual.IsHead);

        var pending = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(pending, "模型基线二"), default);
        var protectedHead = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(manualId, protectedHead.HeadVersionId);

        var matching = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(matching, "人工修改"), default);
        var adopted = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(manualId, adopted.HeadVersionId);
    }

    [Fact]
    public async Task TaskReplayAndStopAreDurable_AndTaskSummaryShowsOnlyFirstTenSteps()
    {
        var store = Store;
        var plan = Plan(12);
        var taskId = Guid.NewGuid();
        var request = new StartNoteDerivedTaskRequest(taskId, _owner, _sourceVersionId, null,
            new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true));

        var first = await store.CreateTaskAsync(_owner, request, plan, "fingerprint-a", default);
        var replay = await store.CreateTaskAsync(_owner, request, plan, "fingerprint-a", default);
        Assert.Equal(first.Revision, replay.Revision);
        Assert.Equal(10, NoteDerivedStore.DescribeTask(first).Steps.Count);
        Assert.Equal(12, first.Steps.Count);

        var conflict = await Assert.ThrowsAsync<DomainException>(() =>
            store.CreateTaskAsync(_owner, request, plan, "fingerprint-b", default));
        Assert.Equal(40901, conflict.ErrorCode);

        var stopped = await store.UpdateTaskAsync(_owner, taskId, state => state.StopRequested = true, default);
        Assert.True(stopped.StopRequested);
        Assert.Equal("Stopped", NoteDerivedStore.DescribePhase(stopped));
        var noOp = await store.UpdateTaskAsync(_owner, taskId, state => state.StopRequested = true, default);
        Assert.Equal(stopped.Revision, noOp.Revision);
    }

    [Fact]
    public async Task MissingLocatorIsRepairedFromAuthoritativeArtifactOnEnsureAndByIdRead()
    {
        var store = Store;
        var materials = new NoteMaterialUploadStore(Options.Create(new NoteMaterialUploadOptions
            { StorageRoot = _root }));
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var artifact = await store.EnsureArtifactAsync(_owner, material.NoteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var locator = Path.Combine(_root, "derived", _owner.ToString("D"), "artifact-index",
            artifact.ArtifactId.ToString("D") + ".json");
        Assert.True(File.Exists(locator));
        File.Delete(locator);

        var repaired = await store.EnsureArtifactAsync(_owner, material.NoteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        Assert.Equal(artifact.ArtifactId, repaired.ArtifactId);
        Assert.True(File.Exists(locator));

        File.Delete(locator);
        var byId = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(artifact.ArtifactId, byId.ArtifactId);
        Assert.True(File.Exists(locator));

        var deleted = await materials.SoftDeleteAsync(_owner, material.NoteId);
        File.Delete(locator);
        Assert.Equal(artifact.ArtifactId,
            (await store.GetArtifactAsync(_owner, artifact.ArtifactId, default)).ArtifactId);
        Assert.True(File.Exists(locator));

        File.Delete(locator);
        await materials.MarkPurgeStartedAsync(_owner, material.NoteId, deleted.DeletedAt);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            store.GetArtifactAsync(_owner, artifact.ArtifactId, default));
        Assert.Equal(40901, error.ErrorCode);
        Assert.False(File.Exists(locator));
    }

    [Fact]
    public async Task StaleSelectDoesNotMoveHeadAndCannotOverwriteArtifactRevision()
    {
        var store = Store;
        var artifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.IndependentAnalysis, default);
        var firstVersion = Guid.NewGuid();
        var firstDraft = Draft(firstVersion, "分析一", NoteDerivedArtifactKind.IndependentAnalysis);
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId, firstDraft, default);
        var sourceDrift = await Assert.ThrowsAsync<DomainException>(() => store.AppendGeneratedAsync(
            _owner, artifact.ArtifactId,
            firstDraft with { SourceVersionId = Guid.NewGuid() }, default));
        Assert.Equal(40901, sourceDrift.ErrorCode);
        var initial = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        var selected = await store.SelectHeadAsync(_owner, artifact.ArtifactId,
            new(initial.HeadRevision, firstVersion), default);

        var secondVersion = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, artifact.ArtifactId,
            Draft(secondVersion, "分析二", NoteDerivedArtifactKind.IndependentAnalysis), default);
        var afterAppend = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        var error = await Assert.ThrowsAsync<DomainException>(() => store.SelectHeadAsync(
            _owner, artifact.ArtifactId, new(initial.HeadRevision, secondVersion), default));
        Assert.Equal(40901, error.ErrorCode);

        var unchanged = await store.GetArtifactAsync(_owner, artifact.ArtifactId, default);
        Assert.Equal(afterAppend.HeadVersionId, unchanged.HeadVersionId);
        Assert.Equal(afterAppend.HeadRevision, unchanged.HeadRevision);
        Assert.NotEqual(selected.Revision, unchanged.HeadRevision);
    }

    [Fact]
    public async Task StructuredRecommendationsPreserveNullVersusEmptyAcrossManualRevisions()
    {
        var store = Store;
        var emptyArtifact = await store.EnsureArtifactAsync(_owner, _noteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var emptyVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, emptyArtifact.ArtifactId,
            Draft(emptyVersionId, "结构化总结") with { Recommendations = [] }, default);

        var structuredVersion = await store.GetVersionAsync(_owner, emptyArtifact.ArtifactId,
            emptyVersionId, default);
        Assert.NotNull(structuredVersion.Recommendations);
        Assert.Empty(structuredVersion.Recommendations);

        var current = await store.GetArtifactAsync(_owner, emptyArtifact.ArtifactId, default);
        var manualId = Guid.NewGuid();
        await store.AppendManualAsync(_owner, emptyArtifact.ArtifactId,
            new(manualId, current.HeadRevision, current.HeadVersionId, "手工修改后的总结"), default);
        var manualVersion = await store.GetVersionAsync(_owner, emptyArtifact.ArtifactId, manualId, default);
        Assert.NotNull(manualVersion.Recommendations);
        Assert.Empty(manualVersion.Recommendations);

        var legacyArtifact = await store.EnsureArtifactAsync(_owner, Guid.NewGuid(),
            NoteDerivedArtifactKind.CompleteRecord, default);
        var legacyVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, legacyArtifact.ArtifactId,
            Draft(legacyVersionId, "旧式 Markdown 总结"), default);
        var legacyVersion = await store.GetVersionAsync(_owner, legacyArtifact.ArtifactId,
            legacyVersionId, default);

        Assert.Null(legacyVersion.Recommendations);
    }

    [Fact]
    public async Task SourceReferenceCorpusContainsOnlyOriginalTextAndSuccessfulTranscripts()
    {
        var store = Store;
        var taskId = Guid.NewGuid();
        const string textBlock = "附件原始文字中的任务";
        const string transcript = "成功转写中确认了时间";
        const string generatedOnly = "模型总结中新增的措辞";
        var input = new NoteDerivedInputSnapshot(_owner, _noteId, _sourceVersionId, null, null,
            "input-sha", "manifest-sha", "合成笔记", string.Empty,
            [new(0, Guid.NewGuid(), textBlock)],
            [new(0, 0, Guid.NewGuid(), 1, 1, 0, "recordings/test.wav", "source-sha", 0, 10,
                transcript, Guid.NewGuid())], [], []);
        var plan = new NoteDerivedPlan(NoteDerivedLimits.PlanVersion, input,
            [new(NoteDerivedPrompts.RecordKey, NoteDerivedStepKind.RecordSynthesis,
                [], [], 1)],
            new NoteDerivedCoverageDto(1, 1, 1, 0, 0, 0, 0, 0, 0, true, []));
        var request = new StartNoteDerivedTaskRequest(taskId, _owner, _sourceVersionId, null,
            new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true));
        var task = await store.CreateTaskAsync(_owner, request, plan, "source-corpus-task", default);
        var versionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, task.CompleteRecordArtifactId,
            Draft(versionId, generatedOnly) with { GenerationTaskId = taskId }, default);
        var analysisVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(_owner, task.IndependentAnalysisArtifactId,
            Draft(analysisVersionId, "独立分析正文", NoteDerivedArtifactKind.IndependentAnalysis) with
            {
                SourceCompleteRecordVersionId = versionId,
                GenerationTaskId = taskId
            }, default);

        var corpus = await store.GetSourceReferenceCorpusAsync(_owner,
            task.CompleteRecordArtifactId, versionId, default);
        var analysisCorpus = await store.GetSourceReferenceCorpusAsync(_owner,
            task.IndependentAnalysisArtifactId, analysisVersionId, default);

        Assert.Contains(textBlock, corpus, StringComparison.Ordinal);
        Assert.Contains(transcript, corpus, StringComparison.Ordinal);
        Assert.DoesNotContain(generatedOnly, corpus, StringComparison.Ordinal);
        Assert.Equal(corpus, analysisCorpus);
        Assert.DoesNotContain("独立分析正文", analysisCorpus, StringComparison.Ordinal);
    }

    private NoteDerivedPlan Plan(int stepCount)
    {
        var input = new NoteDerivedInputSnapshot(_owner, _noteId, _sourceVersionId, null, null,
            "input-sha", "manifest-sha", "合成笔记", "正文",
            [new(0, Guid.NewGuid(), "正文")], [], [], []);
        var coverage = new NoteDerivedCoverageDto(1, 0, 0, 0, 0, 0, 0, 0, 0, true, []);
        var steps = Enumerable.Range(0, stepCount).Select(index => new NoteDerivedPlanStep(
            $"image-batch:{index + 1:D4}", NoteDerivedStepKind.ImageEvidence, [], [], 1)).ToArray();
        return new(NoteDerivedLimits.PlanVersion, input, steps, coverage);
    }

    private NoteDerivedVersionDraft Draft(Guid versionId, string content,
        NoteDerivedArtifactKind kind = NoteDerivedArtifactKind.CompleteRecord) => new(
        versionId,
        kind,
        null,
        null,
        _sourceVersionId,
        null,
        content,
        "input-sha",
        "manifest-sha",
        NoteDerivedLimits.PlanVersion,
        "prompt-v1",
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        "https://synthetic.invalid/v1/",
        new NoteDerivedCoverageDto(1, 0, 0, 1, 1, 1, 1, 1, 1, true, []));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
