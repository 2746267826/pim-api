using System.Globalization;
using System.Text.Json;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteDerivedStructuredOutput(
    string ContentMarkdown,
    IReadOnlyList<NoteDerivedRecommendationDto> Recommendations,
    bool IsStructured);

/// <summary>
/// Parses the current synthesis envelope while retaining compatibility with legacy plain Markdown.
/// Only a JSON object with markdown and recommendations is treated as structured output.
/// A malformed JSON-looking response fails publication instead of being shown as Markdown.
/// </summary>
internal static class NoteDerivedStructuredOutputParser
{
    private const int MaxRecommendations = 50;
    private const int MaxSourceReferenceCharacters = 512;
    private static readonly HashSet<string> RootProperties = ["markdown", "recommendations"];
    private static readonly HashSet<string> RecommendationProperties =
    ["kind", "title", "description", "priority", "due", "start", "end",
        "timeZoneId", "sourceReference"];

    public static NoteDerivedStructuredOutput Parse(string response)
    {
        var text = response.Trim();
        if (text.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
            text = UnwrapJsonFence(text);
        else if (!text.StartsWith('{'))
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("总结 Markdown 不能为空");
            return new(response, [], false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("总结结构化输出不是有效 JSON", error);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("markdown", out var markdownElement) ||
                markdownElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("recommendations", out var recommendationsElement) ||
                recommendationsElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("总结结构化输出必须包含 markdown 字符串和 recommendations 数组");
            ValidatePropertyNames(root, RootProperties, "总结结构化输出");

            var markdown = markdownElement.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(markdown))
                throw new InvalidDataException("总结结构化输出的 markdown 不能为空");
            if (recommendationsElement.GetArrayLength() > MaxRecommendations)
                throw new InvalidDataException($"推荐事项不能超过 {MaxRecommendations} 条");

            var recommendations = recommendationsElement.EnumerateArray()
                .Select(ParseRecommendation)
                .ToArray();
            return new(markdown, recommendations, true);
        }
    }

    private static NoteDerivedRecommendationDto ParseRecommendation(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("推荐事项必须是 JSON 对象");
        if (item.TryGetProperty("stableItemKey", out _))
            throw new InvalidDataException("推荐事项不能提供 stableItemKey；稳定键由服务端校验来源后计算");
        ValidatePropertyNames(item, RecommendationProperties, "推荐事项");

        var kindText = RequiredString(item, "kind");
        if (!Enum.TryParse<NoteDerivedRecommendationKind>(kindText, ignoreCase: false, out var kind) ||
            !Enum.IsDefined(kind))
            throw new InvalidDataException("推荐事项 kind 只能是 Task 或 Event");

        var title = RequiredString(item, "title").Trim();
        if (title.Length is < 1 or > 255)
            throw new InvalidDataException("推荐事项 title 必须在 1-255 字之间");

        var description = OptionalString(item, "description")?.Trim();
        if (description is { Length: > 20_000 })
            throw new InvalidDataException("推荐事项 description 不能超过 20000 字");
        var priority = RequiredInt32(item, "priority");
        if (priority is not (1 or 5 or 9))
            throw new InvalidDataException("推荐事项 priority 只能是 1、5 或 9");

        var timeZoneId = OptionalString(item, "timeZoneId")?.Trim();
        if (timeZoneId is { Length: > 100 } ||
            timeZoneId is not null && !TimeZoneInfo.TryConvertIanaIdToWindowsId(timeZoneId, out _))
            throw new InvalidDataException("推荐事项 timeZoneId 必须是有效的 IANA 时区");

        var dueText = OptionalString(item, "due");
        var startText = OptionalString(item, "start");
        var endText = OptionalString(item, "end");
        var due = ParseDateTime(dueText, null, "due");
        var start = ParseDateTime(startText, timeZoneId, "start");
        var end = ParseDateTime(endText, timeZoneId, "end");
        if (kind == NoteDerivedRecommendationKind.Task)
        {
            if (start.HasValue || end.HasValue || timeZoneId is not null)
                throw new InvalidDataException("Task 推荐只可携带 due，不可携带 start、end 或 timeZoneId");
        }
        else if (due.HasValue || start.HasValue != end.HasValue ||
                 start.HasValue && end <= start)
        {
            throw new InvalidDataException("Event 推荐只能使用完整且结束晚于开始的 start/end，不可携带 due");
        }

        var sourceReference = OptionalString(item, "sourceReference");
        if (sourceReference is { Length: > MaxSourceReferenceCharacters } ||
            sourceReference?.Any(char.IsControl) == true)
            throw new InvalidDataException("推荐事项 sourceReference 不能超过 512 字或包含控制字符");

        return new(kind, title, description, priority, due, start, end, timeZoneId,
            string.IsNullOrWhiteSpace(sourceReference) ? null : sourceReference);
    }

    private static DateTimeOffset? ParseDateTime(string? value, string? timeZoneId, string field)
    {
        if (value is null) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var absolute) && HasExplicitOffset(value))
            return absolute.ToUniversalTime();

        if (timeZoneId is null ||
            !DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallClock))
            throw new InvalidDataException($"推荐事项 {field} 必须是带时区的 ISO-8601 时间，或提供有效 timeZoneId 的当地时间");

        wallClock = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone) ||
            zone.IsInvalidTime(wallClock) || zone.IsAmbiguousTime(wallClock))
            throw new InvalidDataException($"推荐事项 {field} 在指定 IANA 时区中无效或有歧义");
        return new DateTimeOffset(wallClock, zone.GetUtcOffset(wallClock)).ToUniversalTime();
    }

    private static bool HasExplicitOffset(string value)
    {
        var text = value.Trim();
        if (text.EndsWith("Z", StringComparison.OrdinalIgnoreCase)) return true;
        var timeSeparator = text.IndexOf('T');
        if (timeSeparator < 0) timeSeparator = text.IndexOf(' ');
        return timeSeparator >= 0 &&
            (text.LastIndexOf('+') > timeSeparator || text.LastIndexOf('-') > timeSeparator);
    }

    private static string UnwrapJsonFence(string text)
    {
        var firstLine = text.IndexOf('\n');
        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (firstLine < 0 || lastFence <= firstLine ||
            !string.IsNullOrWhiteSpace(text[(lastFence + 3)..]))
            throw new InvalidDataException("总结 JSON 代码围栏不完整");
        return text[(firstLine + 1)..lastFence].Trim();
    }

    private static string RequiredString(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"推荐事项缺少字符串字段 {property}");
        return value.GetString() ?? string.Empty;
    }

    private static string? OptionalString(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value))
            throw new InvalidDataException($"推荐事项缺少字段 {property}");
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"推荐事项字段 {property} 必须是字符串或 null");
        return value.GetString();
    }

    private static int RequiredInt32(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value) || !value.TryGetInt32(out var result))
            throw new InvalidDataException($"推荐事项缺少整数字段 {property}");
        return result;
    }

    private static void ValidatePropertyNames(
        JsonElement item, IReadOnlySet<string> allowedProperties, string objectName)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw new InvalidDataException($"{objectName} 字段 {property.Name} 重复");
            if (!allowedProperties.Contains(property.Name))
                throw new InvalidDataException($"{objectName} 包含不支持字段 {property.Name}");
        }
    }
}
