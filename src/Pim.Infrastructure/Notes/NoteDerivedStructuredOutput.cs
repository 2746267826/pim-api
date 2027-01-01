using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteDerivedStructuredRecord(
    string Title,
    IReadOnlyList<string> Tags,
    string SummaryMarkdown,
    IReadOnlyList<NoteDerivedTaskSuggestionDraft> Recommendations);

internal sealed record NoteDerivedStructuredOverview(
    string Headline,
    string Introduction,
    string Markdown,
    IReadOnlyList<NoteDerivedOverviewModuleDto> Modules,
    IReadOnlyList<NoteDerivedTaskSuggestionDraft>? Recommendations);

internal sealed record NoteDerivedSingleCallOutput(
    NoteDerivedStructuredRecord Record,
    NoteDerivedStructuredOverview Overview);

internal static class NoteDerivedStructuredOutput
{
    private const int MaxTags = 20;
    private const int MaxModules = 20;
    private const int MaxSuggestions = 10;
    private const int MaxBodyCharacters = 50_000;
    private static readonly Regex IsoDateTimePattern = new(
        "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\\.[0-9]{1,7})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> ModuleKinds = new(StringComparer.Ordinal)
    {
        "text", "bullets", "comparison", "formula", "quote", "timeline"
    };

    public static NoteDerivedStructuredRecord ParseRecord(string response)
    {
        using var document = ParseDocument(response, "总结");
        return ParseRecordRoot(RequireObject(document.RootElement, "总结输出"));
    }

    public static NoteDerivedSingleCallOutput ParseSingleCall(string response)
    {
        using var document = ParseDocument(response, "整篇多模态整理");
        var root = RequireObject(document.RootElement, "整篇多模态整理输出");
        RequireProperties(root, "整篇多模态整理输出", "title", "tags", "summaryMarkdown",
            "recommendations", "overview");
        var record = ParseRecordRoot(root, allowOverview: true);
        if (!root.TryGetProperty("overview", out var overviewElement))
            throw new InvalidDataException("整篇多模态整理输出缺少 overview 对象");
        var overview = ParseOverview(overviewElement.GetRawText(), requireRecommendations: true);
        if (!record.Recommendations.SequenceEqual(overview.Recommendations ?? []))
            throw new InvalidDataException("整篇多模态整理的 overview recommendations 必须与根 recommendations 一致");
        return new(record, overview);
    }

    private static NoteDerivedStructuredRecord ParseRecordRoot(JsonElement root,
        bool allowOverview = false)
    {
        if (allowOverview)
            RequireProperties(root, "总结输出", "title", "tags", "summaryMarkdown",
                "recommendations", "overview");
        else
            RequireProperties(root, "总结输出", "title", "tags", "summaryMarkdown",
                "recommendations");
        var title = RequiredString(root, "title", "标题建议").Trim();
        if (title.Length is < 1 or > 500 || title.Any(char.IsControl))
            throw new InvalidDataException("标题建议必须在 1-500 字之间且不能包含控制字符");

        var summary = RequiredString(root, "summaryMarkdown", "总结正文").Trim();
        if (summary.Length is < 1 or > NoteDerivedLimits.MaxDerivedContentCharacters ||
            summary.Contains('\0'))
            throw new InvalidDataException("总结正文为空或超过派生产物长度上限");

        var tags = ReadTags(root);
        var suggestions = ReadSuggestions(root);
        return new(title, tags, summary, suggestions);
    }

    public static NoteDerivedStructuredOverview ParseOverview(string response,
        bool requireRecommendations = true,
        IReadOnlyList<NoteDerivedOverviewModuleDto>? parentModules = null)
    {
        using var document = ParseDocument(response, "概览");
        var root = RequireObject(document.RootElement, "概览输出");
        if (requireRecommendations)
            RequireProperties(root, "概览输出", "headline", "introduction", "modules",
                "recommendations");
        else
            RequireProperties(root, "概览输出", "headline", "introduction", "modules");
        var headline = RequiredString(root, "headline", "概览结论").Trim();
        var introduction = RequiredString(root, "introduction", "概览说明").Trim();
        if (headline.Length is < 1 or > 200 || introduction.Length is < 1 or > 4_000 ||
            headline.Any(char.IsControl) || introduction.Contains('\0'))
            throw new InvalidDataException("概览结论或说明为空或超出长度上限");
        if (!root.TryGetProperty("modules", out var modulesElement) ||
            modulesElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("概览输出缺少 modules 数组");
        if (modulesElement.GetArrayLength() is < 1 or > MaxModules)
            throw new InvalidDataException($"概览模块数量必须在 1-{MaxModules} 之间");

        var modules = new List<NoteDerivedOverviewModuleDto>(modulesElement.GetArrayLength());
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        var reservedParentKeys = parentModules is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : parentModules.Select(candidate => candidate.Key).ToHashSet(StringComparer.Ordinal);
        var nextGeneratedKey = 1;
        foreach (var element in modulesElement.EnumerateArray())
        {
            var item = RequireObject(element, "概览模块");
            RequireProperties(item, "概览模块", "kind", "title", "contentMarkdown");
            var kind = RequiredString(item, "kind", "概览模块类型").Trim();
            var title = RequiredString(item, "title", "概览模块标题").Trim();
            var body = RequiredString(item, "contentMarkdown", "概览模块正文").Trim();
            ValidateOverviewModule(kind, title, body, allowEmptyBody: false);
            var parent = parentModules?.FirstOrDefault(candidate =>
                !usedKeys.Contains(candidate.Key) && candidate.Kind == kind &&
                candidate.Title == title);
            var key = parent?.Key;
            var reusedParentKey = key is not null;
            while (key is null || usedKeys.Contains(key) ||
                   !reusedParentKey && reservedParentKeys.Contains(key))
            {
                key = $"overview-{nextGeneratedKey++:D4}";
                reusedParentKey = false;
            }
            var stableKey = key ?? throw new InvalidDataException("概览模块标识生成失败");
            usedKeys.Add(stableKey);
            modules.Add(new(stableKey, kind, title, body));
        }

        var markdown = new StringBuilder();
        markdown.AppendLine($"# {headline}");
        markdown.AppendLine();
        markdown.AppendLine(introduction);
        foreach (var module in modules)
        {
            markdown.AppendLine();
            markdown.AppendLine($"## {module.Title}");
            markdown.AppendLine();
            markdown.AppendLine(module.ContentMarkdown);
        }
        var content = markdown.ToString().TrimEnd();
        if (content.Length > NoteDerivedLimits.MaxDerivedContentCharacters)
            throw new InvalidDataException("概览正文超过派生产物长度上限");
        var recommendations = requireRecommendations ? ReadSuggestions(root) : null;
        return new(headline, introduction, content, modules, recommendations);
    }

    internal static IReadOnlyList<NoteDerivedOverviewModuleDto> ValidateManualOverviewModules(
        IReadOnlyList<NoteDerivedOverviewModuleDto> modules)
    {
        if (modules.Count > MaxModules)
            throw new InvalidDataException($"概览模块数量不能超过 {MaxModules} 条");

        var result = new List<NoteDerivedOverviewModuleDto>(modules.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            if (module is null || module.Key is null || module.Kind is null || module.Title is null ||
                module.ContentMarkdown is null)
                throw new InvalidDataException("概览模块缺少必需字段");
            var key = module.Key.Trim();
            var kind = module.Kind.Trim();
            var title = module.Title.Trim();
            var body = module.ContentMarkdown.Trim();
            if (key.Length is < 1 or > 100 || key.Any(char.IsControl) || !keys.Add(key))
                throw new InvalidDataException("概览模块标识必须唯一且在 1-100 字之间");
            ValidateOverviewModule(kind, title, body, allowEmptyBody: true);
            result.Add(new(key, kind, title, body));
        }

        return result;
    }

    internal static string BuildManualOverviewMarkdown(string headline, string introduction,
        IReadOnlyList<NoteDerivedOverviewModuleDto> modules)
    {
        var markdown = new StringBuilder();
        markdown.AppendLine($"# {headline}");
        markdown.AppendLine();
        markdown.AppendLine(introduction);
        foreach (var module in modules)
        {
            markdown.AppendLine();
            markdown.AppendLine($"## {module.Title}");
            markdown.AppendLine();
            markdown.AppendLine(module.ContentMarkdown);
        }
        return markdown.ToString().TrimEnd();
    }

    internal static void ValidateManualOverviewText(string? headline, string? introduction)
    {
        if (headline is null || introduction is null || headline.Length is < 1 or > 200 ||
            introduction.Length is < 1 or > 4_000 || headline.Any(char.IsControl) ||
            introduction.Contains('\0'))
            throw new InvalidDataException("概览结论或说明为空、过长或包含无效字符");
    }

    private static void ValidateOverviewModule(string kind, string title, string body,
        bool allowEmptyBody)
    {
        if (!ModuleKinds.Contains(kind))
            throw new InvalidDataException("概览模块类型不受支持");
        if (title.Length is < 1 or > 200 || title.Any(char.IsControl) || body.Contains('\0') ||
            !allowEmptyBody && body.Length < 1 || body.Length > MaxBodyCharacters)
            throw new InvalidDataException("概览模块标题或正文为空、过长或包含无效字符");
        if (kind == "comparison" && body.Length > 0) ValidateComparisonTable(body);
    }

    private static JsonDocument ParseDocument(string response, string name)
    {
        try
        {
            return JsonDocument.Parse(response, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"模型返回的{name}不是完整有效的 JSON", error);
        }
    }

    private static IReadOnlyList<string> ReadTags(JsonElement root)
    {
        if (!root.TryGetProperty("tags", out var tagsElement) ||
            tagsElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("总结输出缺少 tags 数组");
        if (tagsElement.GetArrayLength() > MaxTags)
            throw new InvalidDataException($"总结标签不能超过 {MaxTags} 个");

        var tags = new List<string>(tagsElement.GetArrayLength());
        foreach (var element in tagsElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("总结标签必须是文字");
            var tag = element.GetString()?.Trim() ?? string.Empty;
            if (tag.Length is < 1 or > 64 || tag.Any(char.IsControl))
                throw new InvalidDataException("总结标签必须在 1-64 字之间");
            if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
        }
        return tags;
    }

    private static IReadOnlyList<NoteDerivedTaskSuggestionDraft> ReadSuggestions(JsonElement root)
    {
        if (!root.TryGetProperty("recommendations", out var suggestionsElement) ||
            suggestionsElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("总结输出缺少 recommendations 数组");
        if (suggestionsElement.GetArrayLength() > MaxSuggestions)
            throw new InvalidDataException($"总结中的推荐事项不能超过 {MaxSuggestions} 条");

        var suggestions = new List<NoteDerivedTaskSuggestionDraft>(suggestionsElement.GetArrayLength());
        foreach (var element in suggestionsElement.EnumerateArray())
        {
            var item = RequireObject(element, "推荐事项");
            var legacyFields = new[]
            {
                "kind", "title", "description", "priority", "due", "start", "end",
                "timeZoneId", "sourceReference"
            };
            var currentFields = legacyFields.Append("actionReference").ToArray();
            if (!HasProperties(item, legacyFields) && !HasProperties(item, currentFields))
                throw new InvalidDataException("推荐事项字段与结构化契约不一致");
            var kind = RequiredString(item, "kind", "推荐事项类型").Trim();
            var title = RequiredString(item, "title", "推荐事项标题").Trim();
            var sourceReference = RequiredNullableString(item, "sourceReference");
            var actionReference = item.TryGetProperty("actionReference", out _)
                ? RequiredNullableString(item, "actionReference")?.Trim()
                : null;
            if (kind is not ("Task" or "Event") || title.Length is < 1 or > 255 ||
                title.Any(char.IsControl) || sourceReference is { Length: > 2_000 } ||
                sourceReference?.Contains('\0') == true ||
                string.IsNullOrWhiteSpace(sourceReference) &&
                    !string.IsNullOrWhiteSpace(actionReference) ||
                actionReference is { Length: > 2_000 } || actionReference?.Contains('\0') == true)
                throw new InvalidDataException("推荐事项类型、标题或来源引用无效");
            var description = RequiredNullableString(item, "description");
            if (description is { Length: > 20_000 } || description?.Contains('\0') == true)
                throw new InvalidDataException("推荐事项说明不能超过 20000 字");
            if (!item.TryGetProperty("priority", out var priorityElement) ||
                !priorityElement.TryGetInt32(out var priority) || priority is not (1 or 5 or 9))
                throw new InvalidDataException("推荐事项 priority 只能是 1、5 或 9");
            var due = RequiredNullableString(item, "due");
            var start = RequiredNullableString(item, "start");
            var end = RequiredNullableString(item, "end");
            var timeZoneId = RequiredNullableString(item, "timeZoneId")?.Trim();
            ValidateSuggestionTimes(kind, due, start, end, timeZoneId);
            suggestions.Add(new(kind, title, description, priority, due, start, end, timeZoneId,
                string.IsNullOrWhiteSpace(sourceReference) ? null : sourceReference,
                string.IsNullOrWhiteSpace(actionReference) ? null : actionReference));
        }
        return suggestions;
    }

    private static JsonElement RequireObject(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{name}必须是 JSON 对象");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!names.Add(property.Name))
                throw new InvalidDataException($"{name}包含重复字段");
        return element;
    }

    private static void RequireProperties(JsonElement item, string name, params string[] expected)
    {
        var actual = item.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        if (actual.Count != expected.Length || expected.Any(property => !actual.Contains(property)))
            throw new InvalidDataException($"{name}字段与结构化契约不一致");
    }

    private static bool HasProperties(JsonElement item, IReadOnlyCollection<string> expected)
    {
        var actual = item.EnumerateObject().Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        return actual.Count == expected.Count && expected.All(actual.Contains);
    }

    private static string RequiredString(JsonElement item, string property, string name)
    {
        if (!item.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String ||
            element.GetString() is not { } value)
            throw new InvalidDataException($"{name}必须是文字");
        return value;
    }

    private static string? RequiredNullableString(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var element))
            throw new InvalidDataException($"结构化输出缺少字段 {property}");
        if (element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"{property}必须是文字或 null");
        return element.GetString();
    }

    private static void ValidateComparisonTable(string markdown)
    {
        var rows = markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith('|') && line.EndsWith('|'))
            .ToArray();
        if (rows.Length < 3)
            throw new InvalidDataException("比较模块必须包含表头、分隔行和至少一行内容");
        var cells = rows.Select(SplitTableRow).ToArray();
        var columnCount = cells[0].Count;
        if (columnCount < 2 || cells.Any(row => row.Count != columnCount) ||
            cells[1].Any(cell => !IsTableSeparator(cell)))
            throw new InvalidDataException("比较表每行列数必须一致且包含有效分隔行");
    }

    private static IReadOnlyList<string> SplitTableRow(string row)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var escaped = false;
        for (var index = 1; index < row.Length - 1; index++)
        {
            var character = row[index];
            if (character == '|' && !escaped)
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
                continue;
            }
            cell.Append(character);
            escaped = character == '\\' && !escaped;
            if (character != '\\') escaped = false;
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    private static bool IsTableSeparator(string cell)
    {
        var value = cell.Trim(':');
        return value.Length >= 3 && value.All(character => character == '-');
    }

    private static void ValidateSuggestionTimes(string kind, string? due, string? start, string? end,
        string? timeZoneId)
    {
        if (due is { Length: > 100 } || start is { Length: > 100 } || end is { Length: > 100 } ||
            timeZoneId is { Length: > 100 } || timeZoneId?.Any(char.IsControl) == true)
            throw new InvalidDataException("推荐事项日期或时区超过允许长度");
        if (due is not null && !IsIsoDateOrDateTime(due) ||
            start is not null && !IsIsoDateOrDateTime(start) ||
            end is not null && !IsIsoDateOrDateTime(end))
            throw new InvalidDataException("推荐事项日期必须是 ISO-8601 日期或时间，缺少信息请使用 null");
        if (kind == "Task")
        {
            if (start is not null || end is not null || timeZoneId is not null)
                throw new InvalidDataException("任务建议只能使用 due，不能携带 start、end 或 timeZoneId");
            return;
        }

        if (due is not null)
            throw new InvalidDataException("日程建议必须使用 start 和 end，不能使用 due");
        if ((start is null) != (end is null))
            throw new InvalidDataException("日程建议 start 和 end 必须同时提供或同时为空");
        if (start is not null && end is not null &&
            TryParseComparableTime(start, out var startValue, out var startHasOffset) &&
            TryParseComparableTime(end, out var endValue, out var endHasOffset))
        {
            if (startHasOffset != endHasOffset || endValue <= startValue)
                throw new InvalidDataException("日程建议结束时间必须晚于开始时间，并使用一致的时区偏移格式");
        }
    }

    private static bool IsIsoDateOrDateTime(string value)
    {
        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            return true;
        return IsoDateTimePattern.IsMatch(text) && TryParseComparableTime(text, out _, out _);
    }

    private static bool TryParseComparableTime(string value, out DateTimeOffset parsed,
        out bool hasExplicitOffset)
    {
        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            parsed = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            hasExplicitOffset = false;
            return true;
        }
        if (!IsoDateTimePattern.IsMatch(text))
        {
            parsed = default;
            hasExplicitOffset = false;
            return false;
        }
        hasExplicitOffset = HasExplicitOffset(text);
        if (hasExplicitOffset)
        {
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out parsed);
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.RoundtripKind, out var local))
        {
            parsed = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified),
                TimeSpan.Zero);
            return true;
        }
        parsed = default;
        return false;
    }

    private static bool HasExplicitOffset(string value)
    {
        if (value.EndsWith('Z') || value.EndsWith('z')) return true;
        var timeStart = value.IndexOf('T', StringComparison.OrdinalIgnoreCase);
        if (timeStart < 0) return false;
        var timePart = value[(timeStart + 1)..];
        return timePart.Contains('+') || timePart.Contains('-');
    }
}
