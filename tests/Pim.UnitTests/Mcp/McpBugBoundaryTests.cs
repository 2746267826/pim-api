using System.Text.Json.Nodes;
using Pim.Module.Calendar.Entities;
using Pim.Module.Mcp.Services;
using Xunit;

namespace Pim.UnitTests.Mcp;

public sealed class McpBugBoundaryTests
{
    [Theory]
    [InlineData("NEEDS-ACTION,IN-PROCESS")]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("in-process")]
    public void TaskStatus_InvalidValueIsAnError_NotAnEmptyQuery(string status)
    {
        var error = McpToolInputPolicy.Apply("get_tasks", new JsonObject { ["status"] = status });
        Assert.Equal(400, error!["code"]!.GetValue<int>());
        Assert.Contains("statuses", error["error"]!.GetValue<string>());
    }

    [Fact]
    public void TaskStatus_ContractAndValidationMatchServerValues()
    {
        var schema = McpToolExecutor.ToolContract.Single(t => t.Name == "get_tasks").InputSchema;
        var statuses = schema.GetProperty("properties").GetProperty("status").GetProperty("anyOf")[0]
            .GetProperty("enum").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(TaskStatuses.All, statuses);
        var multi = schema.GetProperty("properties").GetProperty("statuses").GetProperty("anyOf")[0]
            .GetProperty("items").GetProperty("enum").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(TaskStatuses.All, multi);
        foreach (var status in TaskStatuses.All)
            Assert.Null(McpToolInputPolicy.Apply("get_tasks", new JsonObject { ["status"] = status }));
        foreach (var status in TaskStatuses.All)
            Assert.Null(McpToolInputPolicy.Apply("get_tasks", new JsonObject
            {
                ["statuses"] = new JsonArray(status),
            }));
    }

    [Fact]
    public void TaskStatuses_DeduplicatesInPlaceAndEmptyArrayMeansUnfiltered()
    {
        var args = new JsonObject
        {
            ["statuses"] = new JsonArray("NEEDS-ACTION", "IN-PROCESS", "NEEDS-ACTION"),
        };
        Assert.Null(McpToolInputPolicy.Apply("get_tasks", args));
        Assert.Equal(
            new[] { "NEEDS-ACTION", "IN-PROCESS" },
            args["statuses"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        Assert.Null(McpToolInputPolicy.Apply("get_tasks", new JsonObject { ["statuses"] = new JsonArray() }));
    }

    [Theory]
    [InlineData("{\"status\":\"NEEDS-ACTION\",\"statuses\":[\"IN-PROCESS\"]}")]
    [InlineData("{\"statuses\":\"NEEDS-ACTION\"}")]
    [InlineData("{\"statuses\":[\"NEEDS-ACTION\",\"UNKNOWN\"]}")]
    [InlineData("{\"statuses\":[\"NEEDS-ACTION\",\"\"]}")]
    [InlineData("{\"statuses\":[\"NEEDS-ACTION\",\" in-process \"]}")]
    [InlineData("{\"statuses\":[1]}")]
    [InlineData("{\"statuses\":[null]}")]
    public void TaskStatuses_InvalidShapesRejectWholeCall(string json)
        => Assert.Equal(400, McpToolInputPolicy.Apply("get_tasks", JsonNode.Parse(json)!.AsObject())!["code"]!.GetValue<int>());

    [Fact]
    public void TaskStatuses_CommaSeparatedSingleValueIsNotSplit()
    {
        var error = McpToolInputPolicy.Apply(
            "get_tasks",
            new JsonObject { ["statuses"] = new JsonArray("NEEDS-ACTION,IN-PROCESS") });
        Assert.Equal(400, error!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"start\":\"2026-10-01\"}")]
    [InlineData("{\"start\":null,\"end\":\"2026-10-02\"}")]
    [InlineData("{\"start\":\"bad\",\"end\":\"2026-10-02\"}")]
    public void Events_RejectUnboundedOrInvalidDates(string json)
        => Assert.Equal(400, McpToolInputPolicy.Apply("get_events", JsonNode.Parse(json)!.AsObject())!["code"]!.GetValue<int>());

    [Fact]
    public void Events_NormalizeDateOnlyAndOffsetRangesToUtcWithoutChangingExactSeconds()
    {
        var args = JsonNode.Parse("""{"start":"2026-09-01T08:00:00+08:00","end":"2026-09-02"}""")!.AsObject();

        Assert.Null(McpToolInputPolicy.Apply("get_events", args));

        Assert.Equal("2026-09-01T00:00:00Z", args["start"]!.GetValue<string>());
        Assert.Equal("2026-09-02T00:00:00Z", args["end"]!.GetValue<string>());

        var fractional = JsonNode.Parse("""{"start":"2026-09-01T00:00:00.1200","end":"2026-09-01T00:00:01Z"}""")!.AsObject();
        Assert.Null(McpToolInputPolicy.Apply("get_events", fractional));
        Assert.Equal("2026-09-01T00:00:00.12Z", fractional["start"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("timezone")]
    [InlineData("timeZone")]
    [InlineData("timeZoneId")]
    public void Events_RejectTimezoneArgumentsInsteadOfIgnoringThem(string argument)
    {
        var args = new JsonObject
        {
            ["start"] = "2026-09-01",
            ["end"] = "2026-09-02",
            [argument] = "America/New_York"
        };

        Assert.Equal(400, McpToolInputPolicy.Apply("get_events", args)!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("create_event")]
    [InlineData("update_event")]
    public void EventWrites_RequireAnExplicitUtcOffsetAndDoNotGuessTheDeviceZone(string tool)
    {
        foreach (var start in new[] { "2026-09-01", "2026-09-01T09:00:00" })
        {
            var args = new JsonObject
            {
                ["dtStart"] = start,
                ["dtEnd"] = "2026-09-01T10:00:00Z",
            };

            var error = McpToolInputPolicy.Apply(tool, args);

            Assert.Equal(400, error!["code"]!.GetValue<int>());
            Assert.Contains("explicit UTC offset", error["error"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("create_event")]
    [InlineData("update_event")]
    public void EventWrites_RejectWindowsOrUnknownTimeZoneIds(string tool)
    {
        foreach (var zone in new[] { "Eastern Standard Time", "Mars/Olympus", " " })
        {
            var args = new JsonObject
            {
                ["dtStart"] = "2026-09-01T09:00:00Z",
                ["dtEnd"] = "2026-09-01T10:00:00Z",
                ["timeZoneId"] = zone,
            };

            var error = McpToolInputPolicy.Apply(tool, args);

            Assert.Equal(400, error!["code"]!.GetValue<int>());
            Assert.Contains("IANA", error["error"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("create_event")]
    [InlineData("update_event")]
    public void EventWrites_NormalizeExplicitOffsetsAndKeepIanaMetadata(string tool)
    {
        var args = new JsonObject
        {
            ["dtStart"] = "2026-09-01T17:00:00+08:00",
            ["dtEnd"] = "2026-09-01T18:00:00+08:00",
            ["timeZoneId"] = " Asia/Shanghai ",
        };

        Assert.Null(McpToolInputPolicy.Apply(tool, args));
        Assert.Equal("2026-09-01T09:00:00Z", args["dtStart"]!.GetValue<string>());
        Assert.Equal("2026-09-01T10:00:00Z", args["dtEnd"]!.GetValue<string>());
        Assert.Equal("Asia/Shanghai", args["timeZoneId"]!.GetValue<string>());
    }

    [Fact]
    public void EventWrites_AllowOmittingAnUnknownTimeZone()
    {
        var args = new JsonObject
        {
            ["dtStart"] = "2026-09-01T09:00:00Z",
            ["dtEnd"] = "2026-09-01T10:00:00Z",
        };

        Assert.Null(McpToolInputPolicy.Apply("create_event", args));
        Assert.False(args.ContainsKey("timeZoneId"));
    }

    [Fact]
    public void UpdateEvent_AllowsSupplyingOnlyFieldsToChange()
    {
        var args = new JsonObject { ["title"] = "Renamed" };

        Assert.Null(McpToolInputPolicy.Apply("update_event", args));
        Assert.Equal("Renamed", args["title"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("isMuted", "true")]
    [InlineData("organizer", "{\"name\":\"Alex\",\"email\":\"alex@example.test\"}")]
    [InlineData("onlineMeetingUrl", "\"https://meet.example.test/room\"")]
    [InlineData("externalLink", "\"https://files.example.test/item\"")]
    [InlineData("uid", "\"event-uid\"")]
    public void UpdateEvent_AllowsEverySupportedPimOnlyPatchField(string field, string valueJson)
    {
        var args = JsonNode.Parse($"{{\"{field}\":{valueJson}}}")!.AsObject();

        Assert.Null(McpToolInputPolicy.Apply("update_event", args));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"clientOperationId\":\"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\"}")]
    [InlineData("{\"scope\":\"Series\",\"expectedEtag\":\"etag\"}")]
    public void UpdateEvent_RequiresAtLeastOneEventField(string json)
    {
        var error = McpToolInputPolicy.Apply("update_event", JsonNode.Parse(json)!.AsObject());

        Assert.Equal(400, error!["code"]!.GetValue<int>());
        Assert.Contains("at least one event field", error["error"]!.GetValue<string>());
    }

    [Fact]
    public void UpdateEvent_NormalizesExpectedUpdatedAtAsExplicitUtcVersion()
    {
        var args = JsonNode.Parse("{\"title\":\"Renamed\",\"expectedUpdatedAt\":\"2026-09-01T17:00:00+08:00\"}")!.AsObject();

        Assert.Null(McpToolInputPolicy.Apply("update_event", args));
        Assert.Equal("2026-09-01T09:00:00Z", args["expectedUpdatedAt"]!.GetValue<string>());
    }

    [Fact]
    public void CreateEvent_StillRequiresBothDates()
    {
        var error = McpToolInputPolicy.Apply(
            "create_event",
            new JsonObject { ["dtStart"] = "2026-09-01T09:00:00Z" });

        Assert.Equal(400, error!["code"]!.GetValue<int>());
        Assert.Contains("dtEnd is required", error["error"]!.GetValue<string>());
    }

    [Fact]
    public void EventWrites_TreatExplicitNullTimeZoneAsUnknown()
    {
        var args = JsonNode.Parse("""
            {
              "dtStart": "2026-09-01T09:00:00Z",
              "dtEnd": "2026-09-01T10:00:00Z",
              "timeZoneId": null
            }
            """)!.AsObject();

        Assert.Null(McpToolInputPolicy.Apply("create_event", args));
        Assert.True(args.ContainsKey("timeZoneId"));
        Assert.Null(args["timeZoneId"]);
    }

    [Fact]
    public void SearchEvents_OmittedRangeIsFilledWithLegal366DayWindow()
    {
        var args = new JsonObject { ["q"] = "planning" };

        Assert.Null(McpToolInputPolicy.Apply("search_calendar_events", args));

        var start = DateTimeOffset.Parse(args["start"]!.GetValue<string>());
        var end = DateTimeOffset.Parse(args["end"]!.GetValue<string>());
        Assert.Equal(TimeSpan.FromDays(366), end - start);
        Assert.EndsWith("Z", args["start"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("2026-09-01T00:00:00Z", null)]
    [InlineData(null, "2026-09-01T00:00:00Z")]
    public void SearchEvents_OneSidedRangeIsCompletedToLegalWindow(string? start, string? end)
    {
        var args = new JsonObject { ["q"] = "planning" };
        if (start is not null) args["start"] = start;
        if (end is not null) args["end"] = end;

        Assert.Null(McpToolInputPolicy.Apply("search_calendar_events", args));

        var parsedStart = DateTimeOffset.Parse(args["start"]!.GetValue<string>());
        var parsedEnd = DateTimeOffset.Parse(args["end"]!.GetValue<string>());
        Assert.Equal(TimeSpan.FromDays(366), parsedEnd - parsedStart);
    }

    [Fact]
    public void SearchEvents_ExplicitRangeOver366DaysIsRejected()
    {
        var args = new JsonObject
        {
            ["q"] = "planning",
            ["start"] = "2025-01-01T00:00:00Z",
            ["end"] = "2026-01-02T00:00:01Z",
        };

        Assert.Equal(400, McpToolInputPolicy.Apply("search_calendar_events", args)!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("get_tasks")]
    [InlineData("get_events")]
    public void Queries_ApplyPaginationEvenWhenCallerOmitsDefaults(string name)
    {
        var args = JsonNode.Parse("""{"start":"2026-10-01","end":"2026-10-02","page":null}""")!.AsObject();
        Assert.Null(McpToolInputPolicy.Apply(name, args));
        Assert.Equal(1, args["page"]!.GetValue<int>());
        Assert.Equal(20, args["pageSize"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("\"2\"")]
    [InlineData("1.2")]
    [InlineData("true")]
    [InlineData("2147483648")]
    public void Queries_RejectWrongPaginationTypes(string page)
        => Assert.NotNull(McpToolInputPolicy.Apply("get_tasks", JsonNode.Parse("{\"page\":" + page + "}")!.AsObject()));

    [Fact]
    public void Registry_RejectsSectionFilterAndPointsToTheDetailTool()
    {
        var error = McpToolInputPolicy.Apply("get_today_sections", new JsonObject { ["sectionId"] = "pc.activity" });
        Assert.Contains("get_today_section(", error!["error"]!.GetValue<string>());
        Assert.Null(McpToolInputPolicy.Apply("get_today_section", new JsonObject { ["sectionId"] = "pc.activity" }));
    }

    [Fact]
    public void CategoryResource_IsExplicitAndPermissionsStayToolScoped()
    {
        Assert.Null(McpToolInputPolicy.Apply("delete_category", new JsonObject { ["resourceType"] = "appRule" }));
        Assert.Null(McpToolInputPolicy.Apply("delete_category", new JsonObject()));
        Assert.NotNull(McpToolInputPolicy.Apply("delete_category", new JsonObject { ["resourceType"] = "guess" }));
        Assert.True(McpWriteEndpointMap.IsAllowedForTool("delete_category", "DELETE", "/api/v1/pc/app-category-rules/id"));
        Assert.True(McpWriteEndpointMap.IsAllowedForTool("delete_category", "DELETE", "/api/v1/pc/categories/id"));
        Assert.False(McpWriteEndpointMap.IsAllowedForTool("create_category", "DELETE", "/api/v1/pc/app-category-rules/id"));
        Assert.False(McpWriteEndpointMap.IsAllowedForTool("delete_category", "POST", "/api/v1/pc/app-category-rules"));
    }

    [Theory]
    [InlineData("create_event")]
    [InlineData("update_event")]
    [InlineData("delete_event")]
    public void EventWrites_AdvertiseTransparentOutlookWriteback(string name)
    {
        var description = McpToolExecutor.ToolContract.Single(t => t.Name == name).Description;
        Assert.DoesNotContain("LOCAL EVENTS ONLY", description);
        Assert.DoesNotContain("does NOT expose", description);
        Assert.Contains("Outlook", description);
        Assert.Contains("writeback", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("clientOperationId", description);
        Assert.Contains("Outlook", McpToolCatalog.WriteTools.Single(t => t.Name == name).Description);

        var spec = McpToolTable.TryGet(name)!;
        Assert.Contains("clientOperationId", spec.QueryParams);
        if (name != "create_event")
            Assert.Contains("expectedEtag", spec.QueryParams);
    }

    [Fact]
    public void BatchDeleteEvents_StillAdvertisesTheLocalOnlyBoundary()
    {
        const string name = "batch_delete_events";
        var description = McpToolExecutor.ToolContract.Single(t => t.Name == name).Description;
        Assert.Contains("LOCAL EVENTS ONLY", description);
        Assert.Contains("does NOT expose", description);
        Assert.Contains("Outlook", McpToolCatalog.WriteTools.Single(t => t.Name == name).Description);
        Assert.DoesNotContain("clientOperationId", McpToolTable.TryGet(name)!.QueryParams);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MobileProjection_KeepsCanonicalItemsAndPaginationIncludingFallback(bool fallback)
    {
        var response = JsonNode.Parse("""{"code":0,"data":{"items":[{"kind":"session","id":"s"}],"sessions":[{"kind":"session","id":"s"}],"fallbackSummaries":[],"page":2,"totalCount":101,"hasMore":true,"truncated":true}}""")!;
        if (fallback)
        {
            var item = JsonNode.Parse("""{"kind":"fallback","id":"f"}""")!;
            response["data"]!["items"]!.AsArray().Add(item.DeepClone());
            response["data"]!["fallbackSummaries"]!.AsArray().Add(item);
        }
        var projected = McpToolResponseProjection.Apply("get_mobile_timeline", response)!;
        Assert.True(JsonNode.DeepEquals(response["data"]!["items"], projected["data"]!["items"]));
        Assert.Null(projected["data"]!["sessions"]);
        Assert.Null(projected["data"]!["fallbackSummaries"]);
        foreach (var field in new[] { "page", "totalCount", "hasMore", "truncated" })
            Assert.True(JsonNode.DeepEquals(response["data"]![field], projected["data"]![field]));
        Assert.NotNull(response["data"]!["sessions"]);
    }

    [Theory]
    [InlineData("{\"sessions\":[{\"id\":\"s\"}],\"fallbackSummaries\":[]}")]
    [InlineData("{\"items\":[],\"sessions\":[{\"id\":\"s\"}],\"fallbackSummaries\":[]}")]
    [InlineData("{\"items\":[{\"id\":\"a\"}],\"sessions\":[{\"id\":\"b\"}],\"fallbackSummaries\":[]}")]
    public void MobileProjection_DoesNotDiscardNonDuplicateOrUnknownShapes(string data)
    {
        var response = JsonNode.Parse("{\"code\":0,\"data\":" + data + "}")!;
        Assert.Same(response, McpToolResponseProjection.Apply("get_mobile_timeline", response));
    }

    [Fact]
    public void PcProjection_EmptyActivityGridDoesNotDiscardOtherEvidenceOrInventHasData()
    {
        var response = JsonNode.Parse("""{"code":0,"data":{"heatmap":[{"activeMinutes":0,"totalEvents":0,"intensityLevel":0}],"keystats":{"keyPresses":0},"sessions":[{"durationMinutes":0}],"metrics":{"idleDuration":"5m"}}}""")!;
        var projected = McpToolResponseProjection.Apply("get_pc_summary", response)!;
        Assert.Empty(projected["data"]!["heatmap"]!.AsArray());
        foreach (var field in new[] { "keystats", "sessions", "metrics" })
            Assert.True(JsonNode.DeepEquals(response["data"]![field], projected["data"]![field]));
        Assert.Null(projected["data"]!["hasData"]);
        Assert.Single(response["data"]!["heatmap"]!.AsArray());
    }

    [Theory]
    [InlineData("{\"activeMinutes\":0,\"totalEvents\":1,\"intensityLevel\":0}")]
    [InlineData("{\"activeMinutes\":1,\"totalEvents\":0,\"intensityLevel\":0}")]
    [InlineData("{\"activeMinutes\":0,\"intensityLevel\":0}")]
    public void PcProjection_ObservedZeroOrUnknownBucketIsPreserved(string bucket)
    {
        var response = JsonNode.Parse("{\"code\":0,\"data\":{\"heatmap\":[" + bucket + "]}}")!;
        Assert.Same(response, McpToolResponseProjection.Apply("get_pc_summary", response));
    }

    [Theory]
    [InlineData("create_event")]
    [InlineData("update_event")]
    [InlineData("delete_event")]
    public void OutlookWritebackProjection_HidesProviderIdentifiersAndKeepsReceiptFields(string toolName)
    {
        var response = JsonNode.Parse("""
        {
          "code": 0,
          "data": {
            "id": "local-event",
            "outlookEventId": "graph-event",
            "outlookCalendarBindingId": "binding-id",
            "outlookChangeKey": "change-key",
            "graphEventId": "graph-event-alias",
            "changeKey": "change-key-alias",
            "@odata.etag": "W/\"raw-etag\"",
            "outlookEtag": "W/\"etag\"",
            "clientOperationId": "operation-id",
            "requiresConfirmation": false,
            "undoAvailable": true,
            "latestEvent": { "outlookEventId": "nested-graph-event" }
          }
        }
        """)!;

        var projected = McpToolResponseProjection.Apply(toolName, response)!;
        var data = projected["data"]!.AsObject();

        foreach (var name in new[]
        {
            "outlookEventId", "outlookCalendarBindingId", "outlookChangeKey",
            "graphEventId", "changeKey", "@odata.etag"
        })
            Assert.Null(data[name]);

        Assert.Null(data["latestEvent"]!["outlookEventId"]);
        Assert.Equal("local-event", data["id"]!.GetValue<string>());
        Assert.Equal("W/\"etag\"", data["outlookEtag"]!.GetValue<string>());
        Assert.Equal("operation-id", data["clientOperationId"]!.GetValue<string>());
        Assert.True(data["undoAvailable"]!.GetValue<bool>());
        Assert.False(data["requiresConfirmation"]!.GetValue<bool>());

        Assert.Equal("graph-event", response["data"]!["outlookEventId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("create_event")]
    [InlineData("update_event")]
    [InlineData("delete_event")]
    public void OutlookWritebackProjection_HidesProviderIdentifiersFromConflictDetails(string toolName)
    {
        var response = JsonNode.Parse("""
        {
          "code": 409,
          "error": "HTTP 409",
          "latestEvent": { "outlookEventId": "graph-event", "outlookEtag": "W/\"latest\"" },
          "details": {
            "data": {
              "latestEvent": { "outlookCalendarBindingId": "binding-id", "changeKey": "change-key" },
              "outlookEventId": "graph-event"
            }
          },
          "latestEtag": "W/\"latest\""
        }
        """)!;

        var projected = McpToolResponseProjection.Apply(toolName, response)!;

        Assert.Null(projected["latestEvent"]!["outlookEventId"]);
        Assert.Equal("W/\"latest\"", projected["latestEvent"]!["outlookEtag"]!.GetValue<string>());
        Assert.Null(projected["details"]!["data"]!["outlookEventId"]);
        Assert.Null(projected["details"]!["data"]!["latestEvent"]!["outlookCalendarBindingId"]);
        Assert.Null(projected["details"]!["data"]!["latestEvent"]!["changeKey"]);
        Assert.Equal("W/\"latest\"", projected["latestEtag"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("get_mobile_timeline")]
    [InlineData("get_pc_summary")]
    public void Projection_NeverTransformsErrors(string name)
    {
        var error = JsonNode.Parse("""{"code":500,"error":"unavailable","data":{}}""")!;
        Assert.Same(error, McpToolResponseProjection.Apply(name, error));
    }
}
