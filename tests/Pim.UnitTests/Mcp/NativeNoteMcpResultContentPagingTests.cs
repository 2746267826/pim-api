using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Mcp;

public sealed class NativeNoteMcpResultContentPagingTests
{
    [Fact]
    public void ResultContentPagesKeepUtf16SurrogatePairsIntact()
    {
        var version = CreateVersion("A😀BC");

        var first = NativeNoteMcpService.CreateResultContentPage(version, 2, 2);
        var second = NativeNoteMcpService.CreateResultContentPage(version, 3, 2);

        Assert.Equal("😀", first.ContentMarkdown);
        Assert.Equal(1, first.ContentOffset);
        Assert.Equal(5, first.TotalContentCharacters);
        Assert.True(first.HasMoreContent);
        Assert.Equal(3, first.NextContentOffset);
        Assert.Equal("BC", second.ContentMarkdown);
        Assert.Equal(3, second.ContentOffset);
        Assert.False(second.HasMoreContent);
        Assert.Null(second.NextContentOffset);

        var oneCharacterLimit = NativeNoteMcpService.CreateResultContentPage(version, 1, 1);
        Assert.Equal("😀", oneCharacterLimit.ContentMarkdown);
        Assert.True(oneCharacterLimit.HasMoreContent);
        Assert.Equal(3, oneCharacterLimit.NextContentOffset);
    }

    [Fact]
    public void ResultContentPagesRejectOffsetsAndLimitsOutsideTheContract()
    {
        var version = CreateVersion("content");

        Assert.Throws<DomainException>(() =>
            NativeNoteMcpService.CreateResultContentPage(version, -1, 10));
        Assert.Throws<DomainException>(() =>
            NativeNoteMcpService.CreateResultContentPage(version, 8, 10));
        Assert.Throws<DomainException>(() =>
            NativeNoteMcpService.CreateResultContentPage(version, 0, 6_001));
    }

    [Fact]
    public void DefaultResultContentPagesStayWithinTheSerializedByteBudget()
    {
        var versions = Enumerable.Range(0, 20)
            .Select(_ => CreateVersion(new string('\u0001', 100_000)))
            .ToArray();

        var page = NativeNoteMcpService.CreateDefaultResultContentPages(versions);
        var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(page.Contents).Length;

        Assert.True(page.Truncated);
        Assert.True(page.Contents.Count < versions.Length);
        Assert.InRange(serializedBytes, 1, 12 * 1024);
    }

    [Fact]
    public void NativeNoteAggregateFitsBudgetAndReturnsContinuationOffset()
    {
        var markdown = new string('x', 600_000);
        var detail = new NativeNoteMcpToolDetailDto(
            Guid.NewGuid(), "Note", "Active", Guid.NewGuid(), null, false, 1,
            DateTimeOffset.UnixEpoch, null, [], [], null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            Content: new NativeNoteMcpContentDto(markdown, [], [], 0,
                markdown.Length, true, markdown.Length));

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fitted,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(fitted.ResponseTruncated);
        Assert.True(fitted.Content!.MarkdownHasMore);
        Assert.True(fitted.Content.NextMarkdownOffset > 0);
        Assert.InRange(bytes.Length, 1, 44 * 1024);
    }

    [Fact]
    public void NativeNoteAggregateKeepsProgressWhenOneResultPageIsTooLarge()
    {
        const int totalCharacters = 600_000;
        var result = new NativeNoteMcpResultContentDto(
            Guid.NewGuid(), "CompleteRecord", Guid.NewGuid(), "Model",
            new string('x', totalCharacters), new string('a', 64), true, false,
            DateTimeOffset.UnixEpoch, 0, totalCharacters, true, totalCharacters);
        var detail = new NativeNoteMcpToolDetailDto(
            Guid.NewGuid(), "Note", "Active", Guid.NewGuid(), null, false, 1,
            DateTimeOffset.UnixEpoch, null, [], [], null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            ResultContents: [result]);

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fitted,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(fitted.ResponseTruncated);
        Assert.True(fitted.ResultContentsTruncated);
        Assert.Single(fitted.ResultContents!);
        Assert.True(fitted.ResultContents[0].HasMoreContent);
        Assert.True(fitted.ResultContents[0].NextContentOffset > 0);
        Assert.InRange(bytes.Length, 1, 44 * 1024);
    }

    [Fact]
    public void NativeNoteAggregateBoundsMaterialFilesForCurrentAndPagedVersions()
    {
        var current = CreateMaterialVersion(128, 220);
        var conflict = CreateMaterialVersion(128, 220);
        var detail = new NativeNoteMcpToolDetailDto(
            Guid.NewGuid(), "Note", "Active", Guid.NewGuid(), current.VersionId, true, 2,
            DateTimeOffset.UnixEpoch, current, [current], [conflict], null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            VersionTotal: 2,
            ConflictCandidateTotal: 1);

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fitted,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(fitted.ResponseTruncated);
        Assert.NotNull(fitted.Current);
        Assert.True(fitted.Current!.Files.Count < 128);
        Assert.Equal(fitted.Current.Files.Count, fitted.Current.FilesLimit);
        Assert.True(fitted.Current.FilesHaveMore);
        Assert.Equal(128, fitted.Current.TotalFiles);
        Assert.True(fitted.Current.NextFilesOffset > 0);
        Assert.True(fitted.Versions[0].FilesHaveMore);
        Assert.Equal(128, fitted.Versions[0].TotalFiles);
        Assert.True(fitted.ConflictCandidates[0].Files.Count < 128);
        Assert.True(fitted.ConflictCandidates[0].FilesHaveMore);
        Assert.Equal(128, fitted.ConflictCandidates[0].TotalFiles);
        Assert.InRange(bytes.Length, 1, 44 * 1024);
    }

    [Fact]
    public void NativeNoteAggregateKeepsIndependentMaterialFileCursorsReachable()
    {
        var current = CreateMaterialVersion(32, 900);
        var version = CreateMaterialVersion(64, 900);
        var conflict = CreateMaterialVersion(16, 900);
        var detail = new NativeNoteMcpToolDetailDto(
            Guid.NewGuid(), "Note", "Active", Guid.NewGuid(), current.VersionId, true, 2,
            DateTimeOffset.UnixEpoch, current, [version], [conflict], null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            VersionTotal: 2,
            ConflictCandidateTotal: 1);

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);

        Assert.True(fitted.Current!.FilesHaveMore);
        Assert.True(fitted.Versions[0].FilesHaveMore);
        Assert.True(fitted.ConflictCandidates[0].FilesHaveMore);
        Assert.Equal(fitted.Current.FilesOffset + fitted.Current.Files.Count,
            fitted.Current.NextFilesOffset);
        Assert.Equal(fitted.Versions[0].FilesOffset + fitted.Versions[0].Files.Count,
            fitted.Versions[0].NextFilesOffset);
        Assert.Equal(fitted.ConflictCandidates[0].FilesOffset +
            fitted.ConflictCandidates[0].Files.Count,
            fitted.ConflictCandidates[0].NextFilesOffset);
        Assert.NotEqual(fitted.Current.NextFilesOffset, fitted.Versions[0].NextFilesOffset);
    }

    [Fact]
    public void NativeNoteAggregateTagFallbackKeepsNoteScopedContinuation()
    {
        var noteId = Guid.NewGuid();
        var detail = new NativeNoteMcpToolDetailDto(
            noteId, "Note", "Active", Guid.NewGuid(), null, false, 0,
            DateTimeOffset.UnixEpoch, null, [], [], null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            Tags: [new NativeNoteTagSummaryDto(Guid.NewGuid(), new string('t', 60_000))],
            TagTotal: 8,
            TagOffset: 3,
            TagHasMore: true);

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);

        Assert.Empty(fitted.Tags!);
        Assert.True(fitted.TagHasMore);
        Assert.Equal(3, fitted.TagNextOffset);
        Assert.Equal(1, fitted.TagLimit);
        Assert.Equal("get_note", fitted.TagReadTool);
        Assert.Equal(noteId, fitted.NoteId);
        Assert.True(fitted.TagReadTagsOnly);
    }

    [Fact]
    public void NativeNoteAggregateTagBudgetContinuationKeepsNoteAndAdvancesOffset()
    {
        var noteId = Guid.NewGuid();
        var detail = new NativeNoteMcpToolDetailDto(
            noteId, "Note", "Active", Guid.NewGuid(), null, false, 0,
            DateTimeOffset.UnixEpoch, null, [], [], null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            Tags: Enumerable.Range(0, 4)
                .Select(index => new NativeNoteTagSummaryDto(
                    Guid.NewGuid(), $"{index}-{new string('t', 30_000)}"))
                .ToArray(),
            TagTotal: 10,
            TagOffset: 3,
            TagLimit: 4);

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);

        Assert.Equal(noteId, fitted.NoteId);
        Assert.Equal(3, fitted.TagOffset);
        Assert.Equal(1, fitted.TagLimit);
        Assert.True(fitted.TagHasMore);
        Assert.Equal(4, fitted.TagNextOffset);
        Assert.Equal("get_note", fitted.TagReadTool);
        Assert.True(fitted.TagReadTagsOnly);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fitted,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.InRange(bytes.Length, 1, 44 * 1024);
    }

    [Fact]
    public void NativeNoteAggregateVersionAndConflictPagesRetainContinuation()
    {
        var versions = Enumerable.Range(0, 64)
            .Select(_ => CreateMaterialVersion(1, 1_000))
            .ToArray();
        var conflicts = Enumerable.Range(0, 64)
            .Select(_ => CreateMaterialVersion(1, 1_000))
            .ToArray();
        var detail = new NativeNoteMcpToolDetailDto(
            Guid.NewGuid(), "Note", "Active", Guid.NewGuid(), null, true, versions.Length,
            DateTimeOffset.UnixEpoch, null, versions, conflicts, null, [],
            new NativeNoteMcpReceiptDto("operation", "get_note", Guid.NewGuid(),
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            VersionTotal: versions.Length,
            ConflictCandidateTotal: conflicts.Length);

        var fitted = NativeNoteMcpService.FitToolDetailResponse(detail);

        Assert.True(fitted.ResponseTruncated);
        Assert.True(fitted.VersionHasMore);
        Assert.True(fitted.VersionNextOffset > 0);
        Assert.Equal(fitted.Versions.Count, fitted.VersionLimit);
        Assert.True(fitted.ConflictCandidateHasMore);
        Assert.True(fitted.ConflictCandidateNextOffset > 0);
        Assert.Equal(fitted.ConflictCandidates.Count, fitted.ConflictCandidateLimit);
    }

    [Theory]
    [InlineData("record-synthesis", "complete_record")]
    [InlineData("analysis-synthesis", "independent_analysis")]
    [InlineData("image-batch:0003", "photo_material_3")]
    [InlineData("audio-batch:0012", "recording_material_12")]
    public void ProcessingReadKeysAreExecutableLogicalSelectors(string internalKey,
        string expectedSelector)
    {
        Assert.Equal(expectedSelector,
            NativeNoteMcpService.MapProcessingItemKey("organization", internalKey));
    }

    [Fact]
    public void RetrySelectorsInferEverySelectedProcessingDomain()
    {
        var domains = NativeNoteMcpService.ResolveToolRetryDomains([], [2],
            ["complete_record"], NoteProcessingChainState.Running,
            NoteProcessingChainState.Running);

        Assert.Collection(domains,
            domain => Assert.Equal("asr", domain),
            domain => Assert.Equal("organization", domain));
    }

    [Fact]
    public void RetryWithoutSelectorsUsesOnlyActionableDomains()
    {
        var domains = NativeNoteMcpService.ResolveToolRetryDomains([], null, [],
            NoteProcessingChainState.Succeeded, NoteProcessingChainState.NeedsAttention);

        Assert.Collection(domains, domain => Assert.Equal("organization", domain));
    }

    private static NoteDerivedVersionDto CreateVersion(string content) => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        NoteDerivedArtifactKind.CompleteRecord,
        NoteDerivedVersionAuthor.Model,
        null,
        null,
        null,
        Guid.NewGuid(),
        null,
        content,
        new string('a', 64),
        new string('b', 64),
        new string('c', 64),
        "test-plan",
        "test-prompt",
        null,
        null,
        null,
        null,
        null,
        false,
        DateTimeOffset.UnixEpoch,
        true);

    [Fact]
    public void NativeNoteVersionResponseFitsBudgetAndPreservesIndependentCursors()
    {
        var noteId = Guid.NewGuid();
        var versions = Enumerable.Range(0, 64)
            .Select(_ => CreateMaterialVersion(64, 1_000) with { NoteId = noteId })
            .ToArray();
        var conflicts = Enumerable.Range(0, 64)
            .Select(_ => CreateMaterialVersion(64, 1_000) with { NoteId = noteId })
            .ToArray();
        var response = new NativeNoteMcpVersionsDto(
            noteId,
            Guid.NewGuid(),
            versions[0].VersionId,
            Total: 67,
            HasConflict: true,
            versions,
            conflicts,
            new NativeNoteMcpReceiptDto("operation", "get_native_note_versions", noteId,
                Guid.NewGuid(), "ok", false, DateTimeOffset.UnixEpoch, "read"),
            Current: CreateMaterialVersion(64, 1_000) with { NoteId = noteId },
            VersionOffset: 3,
            VersionLimit: versions.Length,
            VersionHasMore: false,
            ConflictOffset: 5,
            ConflictLimit: conflicts.Length,
            ConflictHasMore: false,
            ConflictTotal: 69);

        var fitted = NativeNoteMcpService.FitVersionsResponse(response);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fitted,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.InRange(bytes.Length, 1, 44 * 1024);
        Assert.True(fitted.VersionHasMore);
        Assert.Equal(fitted.Versions.Count, fitted.VersionLimit);
        Assert.Equal(fitted.VersionOffset + fitted.Versions.Count,
            fitted.VersionNextOffset);
        Assert.True(fitted.ConflictHasMore);
        Assert.Equal(fitted.ConflictCandidates.Count, fitted.ConflictLimit);
        Assert.Equal(fitted.ConflictOffset + fitted.ConflictCandidates.Count,
            fitted.ConflictNextOffset);
        Assert.True(fitted.Versions[0].FilesHaveMore);
        Assert.Equal(fitted.Versions[0].Files.Count, fitted.Versions[0].FilesLimit);
        Assert.Equal(fitted.Versions[0].FilesOffset + fitted.Versions[0].Files.Count,
            fitted.Versions[0].NextFilesOffset);
    }

    private static NativeNoteMcpMaterialVersionDto CreateMaterialVersion(
        int fileCount, int pathLength) => new(
        Guid.NewGuid(), Guid.NewGuid(), null, null, "Uploaded", DateTimeOffset.UnixEpoch,
        true, false, DateTimeOffset.UnixEpoch, null, null,
        Enumerable.Range(0, fileCount).Select(index => new NativeNoteMcpMaterialDto(
            Guid.NewGuid(), index, new string('p', pathLength), "Photo", new string('a', 64),
            1, "image/png", "get_native_note_package")).ToArray(),
        0, fileCount, false, null, fileCount);
}
