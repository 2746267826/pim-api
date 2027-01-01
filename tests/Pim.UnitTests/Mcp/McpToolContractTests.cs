using System.Text.Json;
using System.Text.RegularExpressions;
using Pim.Module.Mcp.Services;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>
/// Equivalence contract tests: the embedded wire contract (dumped from the Python
/// reference, extended by the keepalive phase-1 read tool; WO-PC-BACKEND-20261001 REQ-6 removed
/// get_pc_aw_heatmap → 149 tools; J05 removed the obsolete AI gateway status tool → 148;
/// R05 native-note MCP adds 19 → 167 tools) must match the .NET
/// catalog and tool table exactly —
/// names, counts, schemas.
/// </summary>
public sealed class McpToolContractTests
{
    [Fact]
    public void Contract_ContainsExactly167Tools()
    {
        // WO-PC-BACKEND-20261001 REQ-6（#379）：150 → 149；J05 移除状态工具后为 148；
        // R05：新增 8 个 native-note 读工具 + 11 个写工具，148 → 167。
        Assert.Equal(167, McpToolExecutor.ToolContract.Count);
    }

    [Fact]
    public void Contract_ReadWriteSplit_MatchesCatalog()
    {
        var contractNames = McpToolExecutor.ToolContract.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        var readNames = McpToolCatalog.ReadTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var writeNames = McpToolCatalog.WriteTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        // WO-PC-BACKEND-20261001 REQ-6：读工具 101 → 100；J05 移除 AI 网关状态工具后为 99；
        // R05：99 + 8 = 107。
        Assert.Equal(107, readNames.Count);
        Assert.Equal(60, writeNames.Count);
        Assert.Equal(contractNames, readNames.Union(writeNames).ToHashSet(StringComparer.Ordinal));
        Assert.Empty(contractNames.Intersect(writeNames).Intersect(readNames));
    }

    [Fact]
    public void Contract_NamesAreUnique()
    {
        var names = McpToolExecutor.ToolContract.Select(t => t.Name).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Contract_EveryToolHasSchemaAndDescription()
    {
        foreach (var tool in McpToolExecutor.ToolContract)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"{tool.Name} description missing");
            Assert.Equal(JsonValueKind.Object, tool.InputSchema.ValueKind);
            Assert.True(tool.InputSchema.TryGetProperty("type", out var schemaType)
                && schemaType.GetString() == "object", $"{tool.Name} inputSchema must be an object schema");
        }
    }

    [Fact]
    public void Contract_MatchesToolTable()
    {
        var contractNames = McpToolExecutor.ToolContract.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var tableNames = McpToolTable.All.Keys.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(contractNames, tableNames);
    }

    [Fact]
    public void Contract_RequiredAndMappedParametersMatchToolTable()
    {
        foreach (var tool in McpToolExecutor.ToolContract)
        {
            var spec = McpToolTable.TryGet(tool.Name)!;
            var properties = tool.InputSchema.GetProperty("properties");
            var required = tool.InputSchema.TryGetProperty("required", out var requiredProperty)
                && requiredProperty.ValueKind == JsonValueKind.Array
                    ? requiredProperty.EnumerateArray()
                        .Select(item => item.GetString()!)
                        .OrderBy(item => item, StringComparer.Ordinal)
                        .ToArray()
                    : Array.Empty<string>();

            Assert.Equal(
                spec.Required.OrderBy(item => item, StringComparer.Ordinal),
                required);

            foreach (var entry in spec.QueryParams)
            {
                var source = entry.Split('=', 2)[0];
                Assert.True(
                    properties.TryGetProperty(source, out _),
                    $"{tool.Name} query parameter {source} is missing from the MCP schema");
                Assert.DoesNotContain("_", source, StringComparison.Ordinal);
            }

            foreach (Match match in Regex.Matches(spec.Route, @"\{(?<name>[A-Za-z][A-Za-z0-9]*)\}"))
            {
                var name = match.Groups["name"].Value;
                Assert.True(
                    properties.TryGetProperty(name, out _),
                    $"{tool.Name} route parameter {name} is missing from the MCP schema");
            }
        }
    }

    [Fact]
    public void Contract_WriteToolsHaveWriteCatalogEntries()
    {
        var writeNames = McpToolCatalog.WriteTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var tool in McpToolExecutor.ToolContract)
        {
            var isWrite = writeNames.Contains(tool.Name);
            var spec = McpToolTable.TryGet(tool.Name)!;
            // Write tools map to POST/PUT/PATCH/DELETE routes; read tools to GET or read-semantic POST.
            if (isWrite)
                Assert.True(spec.Method is "POST" or "PUT" or "PATCH" or "DELETE", $"{tool.Name} must be a write route");
            else
                Assert.True(spec.Method is "GET" or "POST", $"{tool.Name} must be a read route");
        }
    }

    [Fact]
    public void Contract_DayToolsDoNotExposeTimezone()
    {
        // #239 / #236 / EPIC #254 D-1：业务日固定为 Asia/Shanghai 04:00 起算，
        // 按日接口不再接受调用方传时区（声明了却静默忽略比不声明更坏）。
        string[] dayTools = ["get_mobile_summary", "get_mobile_timeline", "get_mobile_quality", "get_pc_timeline_v2"];
        var byName = McpToolExecutor.ToolContract.ToDictionary(t => t.Name, StringComparer.Ordinal);

        foreach (var name in dayTools)
        {
            var spec = McpToolTable.TryGet(name)!;
            Assert.DoesNotContain("timezone", spec.QueryParams);
            Assert.False(
                byName[name].InputSchema.GetProperty("properties").TryGetProperty("timezone", out _),
                $"{name} must not declare a timezone argument");
            Assert.Contains("date", spec.QueryParams);
        }
    }

    [Fact]
    public void Contract_SchemaSpotChecks()
    {
        var byName = McpToolExecutor.ToolContract.ToDictionary(t => t.Name, StringComparer.Ordinal);

        // MCP requires a bounded window; REST's legacy list shape is unchanged.
        var events = byName["get_events"];
        var eventsProperties = events.InputSchema.GetProperty("properties");
        Assert.True(eventsProperties.GetProperty("redactUrls").GetProperty("default").GetBoolean());
        Assert.Equal(new[] { "start", "end" }, events.InputSchema.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        foreach (var name in new[] { "start", "end" })
        {
            Assert.Equal("string", eventsProperties.GetProperty(name).GetProperty("type").GetString());
            Assert.False(eventsProperties.GetProperty(name).TryGetProperty("default", out _));
        }

        // create_event: calendarId/title/dtStart/dtEnd required.
        var createEvent = byName["create_event"];
        var createEventRequired = createEvent.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToHashSet();
        Assert.Contains("calendarId", createEventRequired);
        Assert.Contains("title", createEventRequired);
        Assert.Contains("dtStart", createEventRequired);
        Assert.Contains("dtEnd", createEventRequired);
        foreach (var name in new[] { "allDayStartDate", "allDayEndDateExclusive" })
        {
            var property = createEvent.InputSchema.GetProperty("properties").GetProperty(name)
                .GetProperty("anyOf").EnumerateArray().First();
            Assert.Equal("string", property.GetProperty("type").GetString());
            Assert.Equal("date", property.GetProperty("format").GetString());
        }

        var updateEvent = byName["update_event"];
        Assert.Equal(
            new[] { "eventId" },
            updateEvent.InputSchema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        foreach (var name in new[] { "allDayStartDate", "allDayEndDateExclusive" })
            Assert.True(updateEvent.InputSchema.GetProperty("properties").TryGetProperty(name, out _));
        foreach (var name in new[] { "clientOperationId", "expectedEtag", "expectedUpdatedAt" })
            Assert.True(updateEvent.InputSchema.GetProperty("properties").TryGetProperty(name, out _));
        foreach (var name in new[] { "clientOperationId", "allDayStartDate", "allDayEndDateExclusive" })
            Assert.True(createEvent.InputSchema.GetProperty("properties").TryGetProperty(name, out _));

        foreach (var name in new[] { "create_event", "update_event" })
        {
            var tool = byName[name];
            var properties = tool.InputSchema.GetProperty("properties");
            foreach (var field in new[] { "dtStart", "dtEnd", "timeZoneId" })
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(properties.GetProperty(field).GetProperty("description").GetString()),
                    $"{name}.{field} must document its timezone contract");
            }

            Assert.Contains(
                "explicit offset",
                properties.GetProperty("dtStart").GetProperty("description").GetString(),
                StringComparison.Ordinal);
            Assert.Contains(
                "IANA",
                properties.GetProperty("timeZoneId").GetProperty("description").GetString(),
                StringComparison.Ordinal);
            Assert.Contains(
                "never guesses",
                tool.Description,
                StringComparison.Ordinal);
        }

        foreach (var name in new[] { "create_event", "update_event", "delete_event" })
        {
            var property = byName[name].InputSchema.GetProperty("properties").GetProperty("clientOperationId");
            Assert.Equal("string", property.GetProperty("anyOf").EnumerateArray().First().GetProperty("type").GetString());
            Assert.Null(property.GetProperty("default").GetString());
            Assert.Contains("clientOperationId", McpToolTable.TryGet(name)!.QueryParams);
        }
        foreach (var name in new[] { "update_event", "delete_event" })
        {
            Assert.True(byName[name].InputSchema.GetProperty("properties").TryGetProperty("expectedEtag", out _));
            Assert.Contains("expectedEtag", McpToolTable.TryGet(name)!.QueryParams);
        }

        // create_mobile_goal: limitSeconds required.
        var createGoal = byName["create_mobile_goal"];
        var goalRequired = createGoal.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToHashSet();
        Assert.Contains("limitSeconds", goalRequired);

        // upload_file: base64 content param present.
        var uploadFile = byName["upload_file"];
        Assert.True(uploadFile.InputSchema.GetProperty("properties").TryGetProperty("fileContentBase64", out _));
    }

    [Fact]
    public void Contract_MobileTimelineExposesPaginationArguments()
    {
        // #330：单日会话可达数千条，接口必须能翻页并显式报告截断，
        // 否则调用方只能看到一天的前一段（旧实现固定 500 条且无任何标记）。
        var timeline = McpToolExecutor.ToolContract.Single(t => t.Name == "get_mobile_timeline");
        var properties = timeline.InputSchema.GetProperty("properties");

        Assert.True(properties.TryGetProperty("page", out _));
        Assert.True(properties.TryGetProperty("pageSize", out _));

        var spec = McpToolTable.TryGet("get_mobile_timeline")!;
        Assert.Contains("page", spec.QueryParams);
        Assert.Contains("pageSize", spec.QueryParams);

        // 契约 schema 的参数集合必须与工具表一致（否则调用方传了却被丢弃）
        Assert.Equal(
            spec.QueryParams.Where(p => p != "redactUrls").OrderBy(p => p, StringComparer.Ordinal),
            properties.EnumerateObject().Select(p => p.Name).Where(n => n != "redactUrls").OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void Contract_NativeNotePackageExposesBoundedChunkDownload()
    {
        // 上传上限是 64 MB，下载不能仍停在 16 MB 整包；offset/maxBytes 让调用方按
        // 16 MB 上限分块拉取，整包摘要与当前块摘要在字段上分开。
        var package = McpToolExecutor.ToolContract.Single(t => t.Name == "get_native_note_package");
        var properties = package.InputSchema.GetProperty("properties");
        Assert.Equal(0, properties.GetProperty("offset").GetProperty("default").GetInt32());
        Assert.Equal(16 * 1024 * 1024,
            properties.GetProperty("maxBytes").GetProperty("default").GetInt32());
        Assert.Equal(0, properties.GetProperty("offset").GetProperty("minimum").GetInt32());
        Assert.Equal(16 * 1024 * 1024,
            properties.GetProperty("maxBytes").GetProperty("maximum").GetInt32());
        Assert.Contains("chunkSha256", package.Description, StringComparison.Ordinal);
        Assert.Contains("contentSha256", package.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Contract_NativeNoteRetryExposesOptionalExpectedRevisionCas()
    {
        var retry = McpToolExecutor.ToolContract.Single(
            t => t.Name == "retry_native_note_processing");
        var properties = retry.InputSchema.GetProperty("properties");
        Assert.True(properties.TryGetProperty("expectedRevision", out var expectedRevision));
        Assert.True(expectedRevision.GetProperty("anyOf").EnumerateArray()
            .Any(item => item.GetProperty("type").GetString() == "null"));
        Assert.Contains("expectedRevision", retry.Description, StringComparison.Ordinal);
        Assert.Contains("snapshot revision", retry.Description, StringComparison.Ordinal);
        Assert.Contains("task revision", retry.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("expectedRevision",
            retry.InputSchema.GetProperty("required").EnumerateArray()
                .Select(item => item.GetString()));
        Assert.DoesNotContain("expectedRevision",
            McpToolTable.TryGet("retry_native_note_processing")!.Required);
    }

    [Fact]
    public void Contract_NativeNoteSuggestionConfirmExposesExplicitSeparateChoice()
    {
        var confirm = McpToolExecutor.ToolContract.Single(
            t => t.Name == "confirm_native_note_suggestion");
        var properties = confirm.InputSchema.GetProperty("properties");
        Assert.Equal("boolean", properties.GetProperty("createSeparate")
            .GetProperty("type").GetString());
        Assert.DoesNotContain("createSeparate",
            confirm.InputSchema.GetProperty("required").EnumerateArray()
                .Select(item => item.GetString()));
        Assert.Contains("createSeparate=true", confirm.Description, StringComparison.Ordinal);
    }
}
