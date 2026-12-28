using System.Text.Json;
using System.Text.RegularExpressions;
using Pim.Module.Mcp.Services;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>
/// Equivalence contract tests: the embedded wire contract (dumped from the Python
/// reference, extended by the keepalive phase-1 read tool; WO-PC-BACKEND-20261001 REQ-6 removed
/// get_pc_aw_heatmap → 149 tools; J05 removed the obsolete AI gateway status tool → 148;
/// R05 native-note MCP tools and follow-up coverage add 38 → 186 tools) must match the .NET
/// catalog and tool table exactly —
/// names, counts, schemas.
/// </summary>
public sealed class McpToolContractTests
{
    [Fact]
    public void Contract_ContainsExactly186Tools()
    {
        // WO-PC-BACKEND-20261001 REQ-6（#379）：150 → 149；J05 移除状态工具后为 148；
        Assert.Equal(186, McpToolExecutor.ToolContract.Count);
    }

    [Fact]
    public void Contract_ReadWriteSplit_MatchesCatalog()
    {
        var contractNames = McpToolExecutor.ToolContract.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        var readNames = McpToolCatalog.ReadTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var writeNames = McpToolCatalog.WriteTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        // WO-PC-BACKEND-20261001 REQ-6：读工具 101 → 100；J05 移除 AI 网关状态工具后为 99；
        Assert.Equal(112, readNames.Count);
        Assert.Equal(74, writeNames.Count);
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
            // Write tools map to POST/PUT/PATCH/DELETE routes; reads use GET or read-semantic POST.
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
    public void Contract_NativeNoteAggregateAndVersionReadsExposeIndependentPaging()
    {
        var aggregate = McpToolExecutor.ToolContract.Single(tool => tool.Name == "get_note");
        var aggregateProperties = aggregate.InputSchema.GetProperty("properties");
        foreach (var name in new[]
                 {
                     "tagsOnly", "versionOffset", "conflictOffset", "conflictLimit",
                     "materialFileOffset", "materialFileLimit"
                 })
            Assert.True(aggregateProperties.TryGetProperty(name, out _), name);
        Assert.Equal(
            new[]
            {
                "includeResults", "tagsOnly", "versionLimit", "versionOffset", "conflictOffset",
                "conflictLimit", "materialFileOffset", "materialFileLimit", "markdownOffset",
                "markdownLimit", "blocksOffset", "blocksLimit", "blockTextOffset",
                "blockTextLimit", "recordingsOffset", "recordingsLimit", "recordingMaterialOffset",
                "recordingMaterialLimit", "transcriptOffset", "transcriptLimit", "transcriptTextOffset",
                "transcriptTextLimit", "suggestionOffset", "suggestionLimit",
                "suggestionDescriptionOffset", "suggestionDescriptionLimit", "extractionOffset",
                "extractionLimit", "tagOffset", "tagLimit"
            },
            McpToolTable.TryGet("get_note")!.QueryParams);
        Assert.Equal(1, aggregateProperties.GetProperty("versionLimit")
            .GetProperty("minimum").GetInt32());
        Assert.Equal(100, aggregateProperties.GetProperty("versionLimit")
            .GetProperty("maximum").GetInt32());
        Assert.Equal(500, aggregateProperties.GetProperty("materialFileLimit")
            .GetProperty("maximum").GetInt32());

        var versions = McpToolExecutor.ToolContract.Single(
            tool => tool.Name == "get_native_note_versions");
        var versionProperties = versions.InputSchema.GetProperty("properties");
        foreach (var name in new[]
                 {
                     "offset", "limit", "conflictOffset", "conflictLimit",
                     "materialFileOffset", "materialFileLimit"
                 })
            Assert.True(versionProperties.TryGetProperty(name, out _), name);
        Assert.Equal(
            new[]
            {
                "offset", "limit", "conflictOffset", "conflictLimit",
                "materialFileOffset", "materialFileLimit"
            },
            McpToolTable.TryGet("get_native_note_versions")!.QueryParams);
        Assert.Equal(1, versionProperties.GetProperty("limit")
            .GetProperty("minimum").GetInt32());
        Assert.Equal(100, versionProperties.GetProperty("limit")
            .GetProperty("maximum").GetInt32());
        Assert.Contains("continuation", aggregate.Description, StringComparison.Ordinal);
        Assert.Contains("continuation", versions.Description, StringComparison.Ordinal);
        Assert.Contains("versionNextOffset", aggregate.Description, StringComparison.Ordinal);
        Assert.Contains("conflictCandidateNextOffset", aggregate.Description,
            StringComparison.Ordinal);
        Assert.Contains("versionNextOffset", versions.Description, StringComparison.Ordinal);
        Assert.Contains("conflictNextOffset", versions.Description, StringComparison.Ordinal);
        Assert.Contains("tagOffset to tagNextOffset", aggregate.Description,
            StringComparison.Ordinal);
        Assert.Contains("retaining tagLimit", aggregate.Description, StringComparison.Ordinal);
        Assert.Contains("tagsOnly=true", aggregate.Description, StringComparison.Ordinal);
        Assert.Contains("smallest non-null nextFilesOffset", aggregate.Description,
            StringComparison.Ordinal);
        Assert.Contains("deduplicate by (versionId, fileIndex)", versions.Description,
            StringComparison.Ordinal);
        Assert.Contains("reset materialFileOffset to 0", versions.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Contract_NativeNoteRetryRequiresExpectedRevisionCas()
    {
        var retry = McpToolExecutor.ToolContract.Single(
            t => t.Name == "retry_note_processing");
        var properties = retry.InputSchema.GetProperty("properties");
        Assert.True(properties.TryGetProperty("expectedRevision", out var expectedRevision));
        Assert.Equal("string", expectedRevision.GetProperty("type").GetString());
        Assert.Contains("expectedRevision", retry.Description, StringComparison.Ordinal);
        Assert.Contains("note snapshot", retry.Description, StringComparison.Ordinal);
        Assert.Contains("domain revision", retry.Description, StringComparison.Ordinal);
        Assert.Contains("expectedRevision",
            retry.InputSchema.GetProperty("required").EnumerateArray()
                .Select(item => item.GetString()));
        Assert.Contains("expectedRevision",
            McpToolTable.TryGet("retry_note_processing")!.Required);
        var stepKeys = properties.GetProperty("stepKeys").GetProperty("items");
        Assert.Contains("photo_material_", stepKeys.GetProperty("pattern").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("recording_material_", stepKeys.GetProperty("pattern").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Contract_NativeNoteProcessingExposesRecordingScope()
    {
        var start = McpToolExecutor.ToolContract.Single(
            tool => tool.Name == "process_note");
        var properties = start.InputSchema.GetProperty("properties");
        var scope = properties.GetProperty("recordingScope");
        Assert.Equal(new[] { "new_recordings", "all_recordings" },
            scope.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains("default to new_recordings", start.Description, StringComparison.Ordinal);
        Assert.Contains("domains defaults to both asr and organization", start.Description,
            StringComparison.Ordinal);
        Assert.Equal("new_recordings", scope.GetProperty("default").GetString());
        var domains = properties.GetProperty("domains");
        Assert.Equal(new[] { "asr", "organization" },
            domains.GetProperty("items").GetProperty("enum").EnumerateArray()
                .Select(value => value.GetString()));
        Assert.True(domains.GetProperty("uniqueItems").GetBoolean());
        Assert.Equal(1, domains.GetProperty("minItems").GetInt32());
        Assert.Equal(new[] { "noteId", "requestId" },
            start.InputSchema.GetProperty("required").EnumerateArray()
                .Select(value => value.GetString()).OrderBy(value => value, StringComparer.Ordinal));
        Assert.Equal("null", properties.GetProperty("versionId")
            .GetProperty("anyOf").EnumerateArray().Last().GetProperty("type").GetString());
    }

    [Fact]
    public void Contract_NativeNoteLifecycleRequiresRevisionCas()
    {
        foreach (var name in new[] { "delete_note", "restore_note" })
        {
            var tool = McpToolExecutor.ToolContract.Single(item => item.Name == name);
            var properties = tool.InputSchema.GetProperty("properties");
            Assert.Equal("uuid", properties.GetProperty("expectedRevision")
                .GetProperty("format").GetString());
            Assert.Contains("expectedRevision", tool.InputSchema.GetProperty("required")
                .EnumerateArray().Select(item => item.GetString()));
        }
    }

    [Fact]
    public void Contract_NativeNoteResultsBoundContentAndAllowVersionPaging()
    {
        var tool = McpToolExecutor.ToolContract.Single(item => item.Name == "get_note_result");
        var properties = tool.InputSchema.GetProperty("properties");
        Assert.Equal(6_000, properties.GetProperty("contentLimit")
            .GetProperty("maximum").GetInt32());
        Assert.Equal("uuid", properties.GetProperty("artifactId")
            .GetProperty("format").GetString());
        Assert.Equal("uuid", properties.GetProperty("versionId")
            .GetProperty("format").GetString());
        Assert.Contains("contentOffset", tool.Description, StringComparison.Ordinal);
        Assert.Contains("contentLimit", tool.Description, StringComparison.Ordinal);
        Assert.Contains("nextContentOffset", tool.Description, StringComparison.Ordinal);
        Assert.Equal(new[] { "artifactId", "versionId", "contentOffset", "contentLimit" },
            McpToolTable.TryGet("get_note_result")!.QueryParams);
    }

    [Fact]
    public void Contract_NativeNoteBundleUploadUsesConditionalCasAndAlwaysPromotes()
    {
        var upload = McpToolExecutor.ToolContract.Single(
            tool => tool.Name == "upload_note_bundle");
        var properties = upload.InputSchema.GetProperty("properties");

        Assert.False(properties.TryGetProperty("promote", out _));
        Assert.Contains("expectedCurrentVersionId", upload.Description, StringComparison.Ordinal);
        Assert.Contains("expectedRevision", upload.Description, StringComparison.Ordinal);
        Assert.Contains("conflict candidate", upload.Description, StringComparison.Ordinal);
        Assert.Equal(new[] { "noteId", "packageBase64", "requestId" },
            upload.InputSchema.GetProperty("required").EnumerateArray()
                .Select(value => value.GetString()).OrderBy(value => value, StringComparer.Ordinal));
    }

    [Fact]
    public void Contract_NativeNoteCreateAndPatchUseAllThirtyDayFolderLimits()
    {
        foreach (var name in new[] { "create_native_note_folder", "rename_native_note_folder" })
        {
            var tool = McpToolExecutor.ToolContract.Single(item => item.Name == name);
            Assert.Equal(200, tool.InputSchema.GetProperty("properties")
                .GetProperty("name").GetProperty("maxLength").GetInt32());
        }

        var restore = McpToolExecutor.ToolContract.Single(
            item => item.Name == "restore_native_note_folder");
        Assert.Equal(200, restore.InputSchema.GetProperty("properties")
            .GetProperty("expectedRestoredName").GetProperty("anyOf").EnumerateArray()
            .First(item => item.TryGetProperty("maxLength", out _))
            .GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public void Contract_NativeNoteRetryExposesOptionalDomainSpecificSelectors()
    {
        var retry = McpToolExecutor.ToolContract.Single(
            tool => tool.Name == "retry_note_processing");
        var properties = retry.InputSchema.GetProperty("properties");
        Assert.Equal(new[] { "expectedRevision", "noteId", "requestId" },
            retry.InputSchema.GetProperty("required").EnumerateArray()
                .Select(value => value.GetString()).OrderBy(value => value, StringComparer.Ordinal));
        Assert.Equal(new[] { "asr", "organization" },
            properties.GetProperty("domains").GetProperty("anyOf").EnumerateArray().First()
                .GetProperty("items").GetProperty("enum").EnumerateArray()
                .Select(value => value.GetString()));
        foreach (var name in new[] { "segmentIndexes", "stepKeys", "consent", "asrConsent" })
            Assert.True(properties.TryGetProperty(name, out _), $"{name} must be part of the retry contract");
        Assert.False(retry.InputSchema.GetProperty("required").EnumerateArray()
            .Any(value => value.GetString() is "segmentIndexes" or "stepKeys" or "consent" or "asrConsent"));
        Assert.Contains("failed or pending work", retry.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Contract_NativeNoteSuggestionUsesCanonicalToolNameAndSupportedPriorities()
    {
        var update = McpToolExecutor.ToolContract.Single(
            tool => tool.Name == "update_note_suggestion");
        var priority = update.InputSchema.GetProperty("properties").GetProperty("priority");

        Assert.Equal(new[] { 1, 5, 9 }, priority.GetProperty("enum")
            .EnumerateArray().Select(value => value.GetInt32()));
        Assert.Contains("update_note_suggestion", McpToolCatalog.WriteTools
            .Select(tool => tool.Name));
        Assert.Contains("priority", McpToolTable.TryGet("update_note_suggestion")!.Required);
        Assert.True(McpWriteEndpointMap.IsAllowedForTool("update_note_suggestion", "PATCH",
            "/api/v1/native-notes/mcp/notes/note-1/suggestions/suggestion-1"));

        Assert.Equal("boolean", update.InputSchema.GetProperty("properties")
            .GetProperty("allDay").GetProperty("type").GetString());
        Assert.Equal("boolean", update.InputSchema.GetProperty("properties")
            .GetProperty("isReminderOn").GetProperty("type").GetString());
        Assert.True(update.InputSchema.GetProperty("properties")
            .TryGetProperty("reminderMinutesBeforeStart", out _));
        var required = update.InputSchema.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()).ToArray();
        Assert.Contains("allDay", required);
        Assert.Contains("isReminderOn", required);
    }
}
