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
}
