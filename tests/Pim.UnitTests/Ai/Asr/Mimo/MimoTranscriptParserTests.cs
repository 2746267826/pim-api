using Pim.Infrastructure.Ai.Asr.Mimo;
using Xunit;

namespace Pim.UnitTests.Ai.Asr.Mimo;

public sealed class MimoTranscriptParserTests
{
    [Fact]
    public void ParsesSegments_AndReportsCoverageWithoutGaps()
    {
        var parsed = MimoTranscriptParser.Parse("0-2 | 甲: 第一句\n2-4 | 乙: 第二句");
        Assert.True(parsed.FormatDetected);
        Assert.False(parsed.TimestampFallback);
        Assert.Equal(2, parsed.Segments.Count);
        Assert.Equal(4, parsed.CoverageSeconds);
        Assert.False(parsed.HasGaps);
        Assert.False(parsed.HasOverlaps);
    }

    [Fact]
    public void ParsesTimestampedSentenceWithoutSpeakerLabel()
    {
        var parsed = MimoTranscriptParser.Parse("0-1 | 未提供说话人标签的文字", maxSeconds: 1);

        Assert.False(parsed.TimestampFallback);
        var sentence = Assert.Single(parsed.Segments);
        Assert.Equal(string.Empty, sentence.Speaker);
        Assert.Equal("未提供说话人标签的文字", sentence.Text);
    }

    [Fact]
    public void ReportsGapAndOverlap()
    {
        var gap = MimoTranscriptParser.Parse("0-1 | A: x\n2-3 | B: y");
        Assert.True(gap.HasGaps);
        var overlap = MimoTranscriptParser.Parse("0-2 | A: x\n1-3 | B: y");
        Assert.True(overlap.HasOverlaps);
    }

    [Fact]
    public void PlainTextWithoutFormat_DoesNotFailAndKeepsNoSegments()
    {
        var parsed = MimoTranscriptParser.Parse("普通转写文本，没有分段。");
        Assert.False(parsed.FormatDetected);
        Assert.True(parsed.TimestampFallback);
        Assert.Empty(parsed.Segments);
        Assert.Equal("普通转写文本，没有分段。", parsed.Text);
        Assert.NotEmpty(parsed.Issues);
    }

    [Fact]
    public void MalformedTimestampLine_FallsBackAndKeepsValidSegments()
    {
        var parsed = MimoTranscriptParser.Parse("0-1 | A: x\n[bad] y");
        Assert.True(parsed.TimestampFallback);
        Assert.Single(parsed.Segments);
        Assert.NotEmpty(parsed.Issues);
    }

    [Fact]
    public void NestedOverlapAndGap_UseUnionCoverageAndMaximumEnd()
    {
        var parsed = MimoTranscriptParser.Parse(
            "0-10 | A: long\n1-2 | B: nested\n11-12 | C: after gap");
        Assert.True(parsed.HasOverlaps);
        Assert.True(parsed.HasGaps);
        Assert.Equal(11, parsed.CoverageSeconds);
    }

    [Fact]
    public void PartiallyOverlappingSegments_AreNotDoubleCounted()
    {
        var parsed = MimoTranscriptParser.Parse("0-5 | A: first\n3-8 | B: second\n8-10 | C: third");
        Assert.True(parsed.HasOverlaps);
        Assert.False(parsed.HasGaps);
        Assert.Equal(10, parsed.CoverageSeconds);
    }

    [Fact]
    public void OneUnmappedLineMakesTheWholeTranscriptFallBack()
    {
        const string transcript = "0-1 | A: first sentence\nplain text without a timestamp";

        var parsed = MimoTranscriptParser.Parse(transcript, maxSeconds: 2);

        Assert.True(parsed.TimestampFallback);
        Assert.Equal(transcript, parsed.Text);
        Assert.Contains(parsed.Issues, issue => issue.Contains("map completely", StringComparison.Ordinal));
    }

    [Fact]
    public void OutOfRangeAndZeroLengthSentencesFallBackAsAWhole()
    {
        var outOfRange = MimoTranscriptParser.Parse("0-1.1 | A: too long", maxSeconds: 1);
        var zeroLength = MimoTranscriptParser.Parse("0.5-0.5 | A: no duration", maxSeconds: 1);

        Assert.True(outOfRange.TimestampFallback);
        Assert.Contains(outOfRange.Issues, issue => issue.Contains("exceeds audio range", StringComparison.Ordinal));
        Assert.True(zeroLength.TimestampFallback);
        Assert.Empty(zeroLength.Segments);
    }

    [Fact]
    public void SourceOrderRegressionFallsBackWithoutDiscardingOriginalText()
    {
        const string transcript = "1-2 | A: later\n0-1 | B: earlier";

        var parsed = MimoTranscriptParser.Parse(transcript, maxSeconds: 2);

        Assert.True(parsed.TimestampFallback);
        Assert.Equal(transcript, parsed.Text);
        Assert.Contains(parsed.Issues, issue => issue.Contains("source order", StringComparison.Ordinal));
    }

    [Fact]
    public void EqualStartTimesKeepTheModelResponseOrder()
    {
        var parsed = MimoTranscriptParser.Parse("0-2 | A: first\n0-1 | B: second", maxSeconds: 2);

        Assert.False(parsed.TimestampFallback);
        Assert.Equal(new[] { "first", "second" }, parsed.Segments.Select(segment => segment.Text));
    }

    [Fact]
    public void TimestampLineWithoutTextFallsBackAsAWhole()
    {
        const string transcript = "0-1 | A: first\n1-2 | B:   ";

        var parsed = MimoTranscriptParser.Parse(transcript, maxSeconds: 2);

        Assert.True(parsed.TimestampFallback);
        Assert.Equal(transcript, parsed.Text);
        Assert.Contains(parsed.Issues, issue => issue.Contains("no transcript text", StringComparison.Ordinal));
    }
}
