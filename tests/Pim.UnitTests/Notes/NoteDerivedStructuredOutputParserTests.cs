using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedStructuredOutputParserTests
{
    [Fact]
    public void ParsesStructuredRecommendationsWithoutModelOwnedStableIdentity()
    {
        var output = NoteDerivedStructuredOutputParser.Parse("""
            {"markdown":"## 本次总结\n\n先补测试。","recommendations":[{
              "kind":"Task","title":"补全测试","description":null,
              "priority":5,"due":"2026-11-20T09:00:00+08:00",
              "start":null,"end":null,"timeZoneId":null,
              "sourceReference":"先补测试。"}]}
            """);

        Assert.True(output.IsStructured);
        Assert.Equal("## 本次总结\n\n先补测试。", output.ContentMarkdown);
        var recommendation = Assert.Single(output.Recommendations);
        Assert.Equal(NoteDerivedRecommendationKind.Task, recommendation.Kind);
        Assert.Equal("补全测试", recommendation.Title);
        Assert.Equal(5, recommendation.Priority);
        Assert.Equal(DateTimeOffset.Parse("2026-11-20T01:00:00Z"), recommendation.Due);
        Assert.Equal("先补测试。", recommendation.SourceReference);
    }

    [Fact]
    public void ParsesFencedJsonAndKeepsPlainMarkdownCompatibility()
    {
        var fenced = NoteDerivedStructuredOutputParser.Parse("""
            ```json
            {"markdown":"# 总结","recommendations":[]}
            ```
            """);
        var legacy = NoteDerivedStructuredOutputParser.Parse("# 旧版总结\n\n正文仍按 Markdown 保存。");

        Assert.True(fenced.IsStructured);
        Assert.Empty(fenced.Recommendations);
        Assert.False(legacy.IsStructured);
        Assert.Equal("# 旧版总结\n\n正文仍按 Markdown 保存。", legacy.ContentMarkdown);
        Assert.Empty(legacy.Recommendations);
    }

    [Theory]
    [InlineData(@"{""markdown"":""正文"",""recommendations"":[""截断""]}")]
    [InlineData(@"{""markdown"":""正文"",""recommendations"":[],""extra"":true}")]
    [InlineData(@"{""markdown"":""正文"",""recommendations"":[{""kind"":""Task"",""title"":""任务"",""description"":null,""priority"":5,""due"":null,""start"":null,""end"":null,""timeZoneId"":null}]}")]
    [InlineData(@"{""markdown"":""正文"",""recommendations"":[{""kind"":""Task"",""title"":""任务"",""description"":null,""priority"":5,""due"":null,""start"":null,""end"":null,""timeZoneId"":null,""sourceReference"":null,""stableItemKey"":""model-owned""}]}")]
    [InlineData(@"{""markdown"":""正文"",""recommendations"":[]")]
    public void RejectsMalformedOrUnsupportedJsonLookingOutput(string response)
    {
        Assert.Throws<InvalidDataException>(() => NoteDerivedStructuredOutputParser.Parse(response));
    }
}
