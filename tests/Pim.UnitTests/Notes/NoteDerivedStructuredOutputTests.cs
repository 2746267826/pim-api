using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedStructuredOutputTests
{
    [Fact]
    public void RecordKeepsRecommendationFieldsSeparateFromMarkdownAndAcceptsEmptyList()
    {
        const string response = """
            {
              "title": "复习优化器",
              "tags": ["课堂", "机器学习"],
              "summaryMarkdown": "## 结论\n\n学习率需要结合验证集调整。",
              "recommendations": [
                {
                  "kind": "Task",
                  "title": "复习梯度下降",
                  "description": null,
                  "priority": 5,
                  "due": null,
                  "start": null,
                  "end": null,
                  "timeZoneId": null,
                  "sourceReference": "下周前复习梯度下降",
                  "actionReference": "复习梯度下降"
                }
              ]
            }
            """;

        var parsed = NoteDerivedStructuredOutput.ParseRecord(response);
        var suggestion = Assert.Single(parsed.Recommendations);

        Assert.Equal("## 结论\n\n学习率需要结合验证集调整。", parsed.SummaryMarkdown);
        Assert.Equal("复习优化器", parsed.Title);
        Assert.Equal(["课堂", "机器学习"], parsed.Tags);
        Assert.Equal("Task", suggestion.Kind);
        Assert.Equal("下周前复习梯度下降", suggestion.SourceReference);
        Assert.Equal("复习梯度下降", suggestion.ActionReference);
        Assert.Empty(NoteDerivedStructuredOutput.ParseRecord(
            "{\"title\":\"空\",\"tags\":[],\"summaryMarkdown\":\"正文\",\"recommendations\":[]}").Recommendations);
    }

    [Fact]
    public void LegacyRecommendationWithoutActionReferenceRemainsReadable()
    {
        const string response = """
            {"title":"标题","tags":[],"summaryMarkdown":"正文","recommendations":[{
            "kind":"Task","title":"旧推荐","description":null,"priority":5,
            "due":null,"start":null,"end":null,"timeZoneId":null,
            "sourceReference":"原始行动句"}]}
            """;

        var recommendation = Assert.Single(NoteDerivedStructuredOutput.ParseRecord(response).Recommendations);

        Assert.Equal("原始行动句", recommendation.SourceReference);
        Assert.Null(recommendation.ActionReference);
    }

    [Fact]
    public void RecommendationWithoutReliableSourceReferenceRemainsReadableWithoutActionIdentity()
    {
        const string response = """
            {"title":"标题","tags":[],"summaryMarkdown":"正文","recommendations":[{
            "kind":"Task","title":"待人工核对的事项","description":null,"priority":5,
            "due":null,"start":null,"end":null,"timeZoneId":null,
            "sourceReference":null,"actionReference":null}]}
            """;

        var recommendation = Assert.Single(NoteDerivedStructuredOutput.ParseRecord(response).Recommendations);

        Assert.Null(recommendation.SourceReference);
        Assert.Null(recommendation.ActionReference);
    }

    [Fact]
    public void RecordRejectsModelSuppliedStableKeyAndInvalidSuggestionTimes()
    {
        const string stableKeyResponse = """
            {"title":"标题","tags":[],"summaryMarkdown":"正文","recommendations":[{
            "kind":"Task","title":"事项","description":null,"priority":5,
            "due":null,"start":null,"end":null,"timeZoneId":null,
            "sourceReference":"原句","stableItemKey":"model-owned-key"}]}
            """;
        const string invalidRangeResponse = """
            {"title":"标题","tags":[],"summaryMarkdown":"正文","recommendations":[{
            "kind":"Event","title":"会议","description":null,"priority":5,
            "due":null,"start":"2026-12-26T11:00:00Z",
            "end":"2026-12-26T10:00:00Z","timeZoneId":null,
            "sourceReference":"原句"}]}
            """;
        const string actionWithoutSourceResponse = """
            {"title":"标题","tags":[],"summaryMarkdown":"正文","recommendations":[{
            "kind":"Task","title":"事项","description":null,"priority":5,
            "due":null,"start":null,"end":null,"timeZoneId":null,
            "sourceReference":null,"actionReference":"无法核验的行动"}]}
            """;

        Assert.Throws<InvalidDataException>(() => NoteDerivedStructuredOutput.ParseRecord(stableKeyResponse));
        Assert.Throws<InvalidDataException>(() => NoteDerivedStructuredOutput.ParseRecord(invalidRangeResponse));
        Assert.Throws<InvalidDataException>(() =>
            NoteDerivedStructuredOutput.ParseRecord(actionWithoutSourceResponse));
    }

    [Fact]
    public void OverviewRetainsModuleMetadataAndRejectsInconsistentComparisonRows()
    {
        const string response = """
            {
              "headline": "讨论形成两项决定",
              "introduction": "团队还需要确认发布时间。",
              "modules": [
                {"kind":"bullets","title":"决定","contentMarkdown":"- 保留现有 API\n- 补充通知"},
                {"kind":"comparison","title":"方案比较","contentMarkdown":"| 项目 | 当前 | 提案 |\n| --- | --- | --- |\n| 通知 | 无 | 有 |"}
              ],
              "recommendations": [{
                "kind":"Event","title":"确认发布时间","description":null,
                "priority":5,"due":null,"start":null,"end":null,
                "timeZoneId":null,"sourceReference":"团队还需要确认发布时间"
              }]
            }
            """;
        const string inconsistentTable = """
            {"headline":"概览","introduction":"说明","modules":[{
            "kind":"comparison","title":"比较","contentMarkdown":
            "| 项目 | A |\n| --- | --- |\n| 一 | 甲 | 多余 |"}],"recommendations":[]}
            """;

        var parsed = NoteDerivedStructuredOutput.ParseOverview(response);

        Assert.Equal(2, parsed.Modules.Count);
        Assert.Equal("overview-0001", parsed.Modules[0].Key);
        Assert.Contains("# 讨论形成两项决定", parsed.Markdown, StringComparison.Ordinal);
        Assert.Contains("## 方案比较", parsed.Markdown, StringComparison.Ordinal);
        var recommendation = Assert.Single(parsed.Recommendations!);
        Assert.Equal("Event", recommendation.Kind);
        Assert.Equal("团队还需要确认发布时间", recommendation.SourceReference);
        Assert.Throws<InvalidDataException>(() =>
            NoteDerivedStructuredOutput.ParseOverview(inconsistentTable));
    }

    [Fact]
    public void LegacyStructuredOverviewKeepsRecommendationsNull()
    {
        const string response = """
            {"headline":"概览","introduction":"说明","modules":[{
            "kind":"text","title":"结论","contentMarkdown":"事实摘要"}]}
            """;

        var parsed = NoteDerivedStructuredOutput.ParseOverview(response, requireRecommendations: false);

        Assert.Null(parsed.Recommendations);
        Assert.Throws<InvalidDataException>(() => NoteDerivedStructuredOutput.ParseOverview(response));
    }

    [Fact]
    public void OverviewReusesParentModuleKeysAcrossRegenerationAndOrderChanges()
    {
        const string response = """
            {
              "headline":"概览",
              "introduction":"说明",
              "modules":[
                {"kind":"text","title":"新增","contentMarkdown":"新模块"},
                {"kind":"bullets","title":"后续安排","contentMarkdown":"- 新事项"},
                {"kind":"text","title":"主线","contentMarkdown":"新事实"}
              ],
              "recommendations":[]
            }
            """;
        var parent = new[]
        {
            new NoteDerivedOverviewModuleDto("route", "text", "主线", "旧事实"),
            new NoteDerivedOverviewModuleDto("actions", "bullets", "后续安排", "- 旧事项")
        };

        var parsed = NoteDerivedStructuredOutput.ParseOverview(response, parentModules: parent);

        Assert.Equal(["overview-0001", "actions", "route"],
            parsed.Modules.Select(module => module.Key));
    }

    [Fact]
    public void ManualOverviewModulesKeepStableKeysAndValidateSupportedShapes()
    {
        var modules = new[]
        {
            new NoteDerivedOverviewModuleDto("route", "text", "主线", ""),
            new NoteDerivedOverviewModuleDto("actions", "bullets", "后续安排", "- 确认时间")
        };

        var validated = NoteDerivedStructuredOutput.ValidateManualOverviewModules(modules);

        Assert.Equal(["route", "actions"], validated.Select(module => module.Key));
        Assert.Equal(string.Empty, validated[0].ContentMarkdown);
        Assert.Throws<InvalidDataException>(() =>
            NoteDerivedStructuredOutput.ValidateManualOverviewModules(
                [modules[0], modules[0]]));
        Assert.Throws<InvalidDataException>(() =>
            NoteDerivedStructuredOutput.ValidateManualOverviewModules(
                [new("comparison", "未知类型", "表格", "| A | B |\n| --- | --- |\n| 1 | 2 |")]));
    }
}
