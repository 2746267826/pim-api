using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pim.Core.Modules;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Search;

public sealed class SearchEndpointTests
{
    [Fact]
    public async Task BlankQueryReturnsEmptySuccessWithoutCallingProviders()
    {
        var note = new StubProvider("note", _ => Response("note"));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-blank");

        using var response = await client.GetAsync("/api/v1/search?q=%20%20");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await ReadDataAsync(response);
        Assert.Empty(data.GetProperty("items").EnumerateArray());
        Assert.Equal(0, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, note.Calls);
    }

    [Fact]
    public async Task NoMatchesReturnsEmptyGroupsWithStableEnvelope()
    {
        var note = new StubProvider("note", _ => Response("note"));
        var task = new StubProvider("task", _ => Response("task"));
        var @event = new StubProvider("event", _ => Response("event"));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-no-match");

        using var response = await client.GetAsync("/api/v1/search?q=%E4%B8%8D%E5%AD%98%E5%9C%A8");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await ReadDataAsync(response);
        Assert.Equal(0, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, data.GetProperty("totalPages").GetInt32());
        Assert.Empty(data.GetProperty("items").EnumerateArray());
        Assert.Equal(3, data.GetProperty("groups").GetArrayLength());
        Assert.All(data.GetProperty("groups").EnumerateArray(), group =>
        {
            Assert.Equal(0, group.GetProperty("totalCount").GetInt32());
            Assert.Empty(group.GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, group.GetProperty("failure").ValueKind);
        });
        Assert.Equal(1, note.Calls);
        Assert.Equal(1, task.Calls);
        Assert.Equal(1, @event.Calls);
    }

    [Fact]
    public async Task AggregatesThreeDomainsWithGroupedHitsAndUnifiedFields()
    {
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", Guid.NewGuid().ToString(), "笔记结果", 60, searchText: "研究方法")));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", Guid.NewGuid().ToString(), "任务结果", 90, searchText: "研究方法")));
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", Guid.NewGuid().ToString(), "日程结果", 75, searchText: "研究方法")));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-cross-domain");

        using var response = await client.GetAsync($"/api/v1/search?q={Uri.EscapeDataString("研究方法")}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await ReadDataAsync(response);
        var items = data.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "task", "event", "note" }, items.Select(x => x.GetProperty("domain").GetString()).ToArray());
        Assert.All(items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("moduleName").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("type").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("id").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("title").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("snippet").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("url").GetString()));
            Assert.Equal("server", item.GetProperty("sourceState").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("failure").ValueKind);
            Assert.NotEmpty(item.GetProperty("matchedFields").EnumerateArray());
            var locations = item.GetProperty("fieldLocations").EnumerateArray().ToArray();
            Assert.NotEmpty(locations);
            Assert.All(item.GetProperty("matchedFields").EnumerateArray(), field =>
                Assert.Contains(locations, location =>
                    location.GetProperty("field").GetString() == field.GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("sortKey").GetString()));
        });
        var eventItem = items.Single(item => item.GetProperty("domain").GetString() == "event");
        var eventOccurrence = eventItem.GetProperty("eventOccurrence");
        Assert.Equal(Guid.Parse(eventItem.GetProperty("id").GetString()!),
            eventOccurrence.GetProperty("eventId").GetGuid());
        Assert.Null(eventOccurrence.GetProperty("recurrenceId").GetString());
        var groups = data.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(new[] { "note", "task", "event" }, groups.Select(x => x.GetProperty("domain").GetString()).ToArray());
        Assert.All(groups, group =>
        {
            Assert.Equal(1, group.GetProperty("totalCount").GetInt32());
            Assert.Single(group.GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, group.GetProperty("failure").ValueKind);
        });
    }

    [Fact]
    public async Task ProviderFailureIsIsolatedAndRetryRecoversOnlyThatDomain()
    {
        var failNote = true;
        var note = new StubProvider("note", _ => failNote
            ? throw new InvalidOperationException("synthetic note storage failure")
            : Response("note", Hit("note", Guid.NewGuid().ToString(), "研究方法", 60)));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", Guid.NewGuid().ToString(), "研究方法", 90)));
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", Guid.NewGuid().ToString(), "研究方法", 75)));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-partial-failure");
        var url = $"/api/v1/search?q={Uri.EscapeDataString("研究方法")}";

        using var failed = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        var correlation = failed.Headers.GetValues("X-Correlation-Id").Single();
        var failedData = await ReadDataAsync(failed);
        Assert.Equal(2, failedData.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, failedData.GetProperty("items").GetArrayLength());
        var noteGroup = failedData.GetProperty("groups").EnumerateArray()
            .Single(x => x.GetProperty("domain").GetString() == "note");
        var failure = noteGroup.GetProperty("failure");
        Assert.Equal("50001", failure.GetProperty("code").GetString());
        Assert.True(failure.GetProperty("retryable").GetBoolean());
        Assert.Equal(correlation, failure.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("synthetic note storage failure", failure.GetProperty("message").GetString());

        using var statusResponse = await client.GetAsync("/api/v1/search/status");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        var status = await ReadDataAsync(statusResponse);
        Assert.Equal("search-index", status.GetProperty("component").GetString());
        var statuses = status.GetProperty("domains").EnumerateArray().ToArray();
        var noteStatus = statuses.Single(item => item.GetProperty("domain").GetString() == "note");
        Assert.False(noteStatus.GetProperty("hasUsableIndex").GetBoolean());
        Assert.Equal("50001", noteStatus.GetProperty("errorCode").GetString());
        Assert.True(statuses.Single(item => item.GetProperty("domain").GetString() == "task")
            .GetProperty("hasUsableIndex").GetBoolean());
        Assert.True(statuses.Single(item => item.GetProperty("domain").GetString() == "event")
            .GetProperty("hasUsableIndex").GetBoolean());
        var otherClient = await AuthedClientAsync(factory, "search-status-other-owner");
        using (otherClient)
        using (var otherStatusResponse = await otherClient.GetAsync("/api/v1/search/status"))
        {
            Assert.Equal(HttpStatusCode.OK, otherStatusResponse.StatusCode);
            var otherStatuses = (await ReadDataAsync(otherStatusResponse))
                .GetProperty("domains").EnumerateArray();
            Assert.All(otherStatuses, item =>
            {
                Assert.False(item.GetProperty("hasUsableIndex").GetBoolean());
                Assert.Null(item.GetProperty("errorCode").GetString());
            });
        }

        var taskCalls = task.Calls;
        var eventCalls = @event.Calls;
        failNote = false;
        using var reindex = await client.PostAsJsonAsync(
            "/api/v1/search/reindex", new SearchReindexRequest("note", "incremental"));
        Assert.Equal(HttpStatusCode.OK, reindex.StatusCode);
        var reindexDomains = (await ReadDataAsync(reindex)).GetProperty("domains").EnumerateArray();
        var reindexResult = Assert.Single(reindexDomains);
        Assert.Equal("note", reindexResult.GetProperty("domain").GetString());
        Assert.Equal("incremental", reindexResult.GetProperty("mode").GetString());
        Assert.True(reindexResult.GetProperty("succeeded").GetBoolean());
        Assert.Equal(taskCalls, task.Calls);
        Assert.Equal(eventCalls, @event.Calls);

        using var recovered = await client.GetAsync(url + "&refresh=none");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var recoveredData = await ReadDataAsync(recovered);
        Assert.Equal(3, recoveredData.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, recoveredData.GetProperty("items").GetArrayLength());
        var recoveredNote = recoveredData.GetProperty("groups").EnumerateArray()
            .Single(x => x.GetProperty("domain").GetString() == "note");
        Assert.Equal(JsonValueKind.Null, recoveredNote.GetProperty("failure").ValueKind);
    }

    [Fact]
    public async Task FailedFullReindexKeepsTheLastSuccessfulIndexQueryable()
    {
        var failNote = false;
        var title = "alpha original";
        var note = new StubProvider("note", _ => failNote
            ? throw new InvalidOperationException("synthetic full rebuild failure")
            : Response("note", Hit("note", Guid.NewGuid().ToString("D"), title, 70)));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-full-reindex");

        using var first = await client.GetAsync("/api/v1/search?q=alpha&scope=note");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstData = await ReadDataAsync(first);
        var originalId = Assert.Single(firstData.GetProperty("items").EnumerateArray())
            .GetProperty("id").GetString();

        using var statusBefore = await client.GetAsync("/api/v1/search/status");
        var statusBeforeData = await ReadDataAsync(statusBefore);
        var originalIndexId = statusBeforeData.GetProperty("domains").EnumerateArray()
            .Single(item => item.GetProperty("domain").GetString() == "note")
            .GetProperty("searchIndexId").GetGuid();

        title = "alpha replacement";
        failNote = true;
        using var rebuild = await client.PostAsJsonAsync(
            "/api/v1/search/reindex", new SearchReindexRequest("note", "full"));
        Assert.Equal(HttpStatusCode.OK, rebuild.StatusCode);
        var failedRebuild = Assert.Single((await ReadDataAsync(rebuild))
            .GetProperty("domains").EnumerateArray());
        Assert.False(failedRebuild.GetProperty("succeeded").GetBoolean());
        Assert.Equal("50001", failedRebuild.GetProperty("errorCode").GetString());

        using var retained = await client.GetAsync("/api/v1/search?q=alpha&scope=note&refresh=none");
        Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
        var retainedItem = Assert.Single((await ReadDataAsync(retained))
            .GetProperty("items").EnumerateArray());
        Assert.Equal(originalId, retainedItem.GetProperty("id").GetString());
        Assert.Equal("alpha original", retainedItem.GetProperty("title").GetString());

        using var statusAfter = await client.GetAsync("/api/v1/search/status");
        var retainedStatus = (await ReadDataAsync(statusAfter)).GetProperty("domains").EnumerateArray()
            .Single(item => item.GetProperty("domain").GetString() == "note");
        Assert.True(retainedStatus.GetProperty("hasUsableIndex").GetBoolean());
        Assert.Equal(originalIndexId, retainedStatus.GetProperty("searchIndexId").GetGuid());
        Assert.Equal("50001", retainedStatus.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task SuccessfulFullReindexKeepsTheActiveIndexUntilTheReplacementIsReady()
    {
        var title = "alpha original";
        var noteId = Guid.NewGuid().ToString("D");
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", noteId, title, 70)));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-atomic-full-reindex");

        using var initial = await client.GetAsync("/api/v1/search?q=alpha&scope=note");
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        using var initialStatus = await client.GetAsync("/api/v1/search/status");
        var initialState = (await ReadDataAsync(initialStatus)).GetProperty("domains")
            .EnumerateArray().Single(item => item.GetProperty("domain").GetString() == "note");
        var previousIndexId = initialState.GetProperty("searchIndexId").GetGuid();

        title = "alpha replacement";
        var buildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        note.BeforeBuild = async ct =>
        {
            buildStarted.TrySetResult();
            await releaseBuild.Task.WaitAsync(ct);
        };

        var rebuild = client.PostAsJsonAsync(
            "/api/v1/search/reindex", new SearchReindexRequest("note", "full"));
        await buildStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var rebuildingStatus = await client.GetAsync("/api/v1/search/status");
        var rebuildingState = (await ReadDataAsync(rebuildingStatus)).GetProperty("domains")
            .EnumerateArray().Single(item => item.GetProperty("domain").GetString() == "note");
        Assert.Equal(previousIndexId, rebuildingState.GetProperty("searchIndexId").GetGuid());
        Assert.NotEqual(previousIndexId, rebuildingState.GetProperty("runningSearchIndexId").GetGuid());

        using var duringRebuild = await client.GetAsync(
            "/api/v1/search?q=alpha&scope=note&refresh=none");
        var retained = Assert.Single((await ReadDataAsync(duringRebuild))
            .GetProperty("items").EnumerateArray());
        Assert.Equal("alpha original", retained.GetProperty("title").GetString());

        releaseBuild.TrySetResult();
        using var completed = await rebuild;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var rebuilt = Assert.Single((await ReadDataAsync(completed))
            .GetProperty("domains").EnumerateArray());
        Assert.True(rebuilt.GetProperty("succeeded").GetBoolean());
        var replacementIndexId = rebuilt.GetProperty("searchIndexId").GetGuid();
        Assert.NotEqual(previousIndexId, replacementIndexId);

        note.BeforeBuild = null;
        using var afterRebuild = await client.GetAsync(
            "/api/v1/search?q=alpha&scope=note&refresh=none");
        var replacement = Assert.Single((await ReadDataAsync(afterRebuild))
            .GetProperty("items").EnumerateArray());
        Assert.Equal("alpha replacement", replacement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task UnifiedOrderingPaginatesWithStableSortKeys()
    {
        var noteId = Guid.NewGuid().ToString();
        var taskId = Guid.NewGuid().ToString();
        var eventId = Guid.NewGuid().ToString();
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", noteId, "低分", 10,
                updated: DateTimeOffset.Parse("2026-01-05T00:00:00Z"),
                created: DateTimeOffset.Parse("2026-01-01T00:00:00Z"), searchText: "研究")));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", taskId, "高分", 30,
                updated: DateTimeOffset.Parse("2026-01-04T00:00:00Z"),
                created: DateTimeOffset.Parse("2026-01-02T00:00:00Z"), searchText: "研究")));
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", eventId, "中分", 20,
                updated: DateTimeOffset.Parse("2026-01-03T00:00:00Z"),
                created: DateTimeOffset.Parse("2026-01-03T00:00:00Z"),
                recurrenceId: "2026-01-03T09:00:00Z", searchText: "研究")));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-pagination");

        using var first = await client.GetAsync(
            "/api/v1/search?q=%E7%A0%94%E7%A9%B6&page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstData = await ReadDataAsync(first);
        var revision = ReadRevision(firstData);
        Assert.Equal(new[] { taskId, @eventId }, ItemIds(firstData));

        using var relevance = await client.GetAsync(
            $"/api/v1/search?q=%E7%A0%94%E7%A9%B6&page=2&pageSize=2&resultSetRevision={revision}");
        var relevanceData = await ReadDataAsync(relevance);
        Assert.Equal(3, relevanceData.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, relevanceData.GetProperty("totalPages").GetInt32());
        var remaining = Assert.Single(relevanceData.GetProperty("items").EnumerateArray());
        Assert.Equal(noteId, remaining.GetProperty("id").GetString());
        Assert.Contains("note", remaining.GetProperty("sortKey").GetString()!);

        using var recent = await client.GetAsync(
            $"/api/v1/search?q=%E7%A0%94%E7%A9%B6&page=1&pageSize=10&sort=recent_edited");
        var recentData = await ReadDataAsync(recent);
        Assert.Equal(new[] { noteId, taskId, eventId },
            recentData.GetProperty("items").EnumerateArray()
                .Select(x => x.GetProperty("id").GetString()).ToArray());

        using var created = await client.GetAsync(
            $"/api/v1/search?q=%E7%A0%94%E7%A9%B6&page=1&pageSize=10&sort=recent_created");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var createdData = await ReadDataAsync(created);
        Assert.Equal(new[] { eventId, taskId, noteId },
            createdData.GetProperty("items").EnumerateArray()
                .Select(x => x.GetProperty("id").GetString()).ToArray());
    }

    [Fact]
    public async Task RefreshedFirstPageIncludesEveryPreviouslyLoadedMatchAtItsNewPosition()
    {
        var oldIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var newIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        IReadOnlyList<SearchIndexDocument> documents = Response("note",
            Hit("note", oldIds[0], "old note 0", 50, searchText: "alpha"),
            Hit("note", oldIds[1], "old note 1", 40, searchText: "alpha"),
            Hit("note", oldIds[2], "old note 2", 30, searchText: "alpha"),
            Hit("note", oldIds[3], "old note 3", 20, searchText: "alpha"));
        var note = new StubProvider("note", _ => documents);
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-refresh-boundary");

        using var initial = await client.GetAsync("/api/v1/search?q=alpha&scope=note&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        var initialData = await ReadDataAsync(initial);
        Assert.Equal(new[] { oldIds[0], oldIds[1] }, ItemIds(initialData));
        var previousRevision = ReadRevision(initialData);

        documents = Response("note",
            Hit("note", newIds[0], "new note 0", 100, searchText: "alpha"),
            Hit("note", newIds[1], "new note 1", 90, searchText: "alpha"),
            Hit("note", newIds[2], "new note 2", 80, searchText: "alpha"),
            Hit("note", newIds[3], "new note 3", 70, searchText: "alpha"),
            Hit("note", oldIds[0], "old note 0", 50, searchText: "alpha"),
            Hit("note", oldIds[1], "old note 1", 40, searchText: "alpha"),
            Hit("note", oldIds[2], "old note 2", 30, searchText: "alpha"),
            Hit("note", oldIds[3], "old note 3", 20, searchText: "alpha"));
        using var refreshed = await client.GetAsync(
            "/api/v1/search?q=alpha&scope=note&pageSize=2&previousResultSetRevision="
            + previousRevision + "&previousLoadedCount=2");

        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var refreshedData = await ReadDataAsync(refreshed);
        Assert.Equal(4, refreshedData.GetProperty("totalPages").GetInt32());
        Assert.Equal(3, refreshedData.GetProperty("retainedThroughPage").GetInt32());
        var refreshedRevision = ReadRevision(refreshedData);
        Assert.NotEqual(previousRevision, refreshedRevision);

        using var retained = await client.GetAsync(
            $"/api/v1/search?q=alpha&scope=note&page=3&pageSize=2&resultSetRevision={refreshedRevision}");
        Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
        Assert.Equal(new[] { oldIds[0], oldIds[1] }, ItemIds(await ReadDataAsync(retained)));
    }

    [Fact]
    public async Task ResultsBeyondOneThousandRemainPageableWithoutSilentTruncation()
    {
        var hits = Enumerable.Range(0, 1_005)
            .Select(_ => Hit("note", Guid.NewGuid().ToString("D"), "研究方法", 50))
            .ToArray();
        var note = new StubProvider("note", _ => Response("note", hits));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-large-result");

        using var first = await client.GetAsync(
            "/api/v1/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=1&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var revision = ReadRevision(await ReadDataAsync(first));

        using var response = await client.GetAsync(
            $"/api/v1/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=11&pageSize=100&resultSetRevision={revision}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await ReadDataAsync(response);
        Assert.Equal(1_005, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(11, data.GetProperty("totalPages").GetInt32());
        Assert.Equal(5, data.GetProperty("items").GetArrayLength());
        var group = Assert.Single(data.GetProperty("groups").EnumerateArray());
        Assert.Equal(1_005, group.GetProperty("totalCount").GetInt32());
        Assert.Equal(5, group.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task CrossDomainFirstPageReturnsStableRevisionAndContinuation()
    {
        var noteIds = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var taskIds = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var eventIds = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", noteIds[0], "alpha note 1", 10),
            Hit("note", noteIds[1], "alpha note 2", 50)));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", taskIds[0], "alpha task 1", 20),
            Hit("task", taskIds[1], "alpha task 2", 60)));
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", eventIds[0], "alpha event 1", 30,
                recurrenceId: "2026-01-01T09:00:00Z"),
            Hit("event", eventIds[1], "alpha event 2", 70,
                recurrenceId: "2026-01-02T09:00:00Z")));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-cross-revision");
        const string query = "/api/v1/search?q=alpha&pageSize=2";

        using var first = await client.GetAsync($"{query}&page=1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstData = await ReadDataAsync(first);
        Assert.Equal(6, firstData.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, firstData.GetProperty("items").GetArrayLength());
        var revision = ReadRevision(firstData);

        using var repeated = await client.GetAsync($"{query}&page=1");
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(revision, ReadRevision(await ReadDataAsync(repeated)));

        using var second = await client.GetAsync(
            $"{query}&page=2&resultSetRevision={revision}");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondData = await ReadDataAsync(second);
        Assert.Equal(revision, ReadRevision(secondData));
        var firstIds = ItemIds(firstData);
        var secondIds = ItemIds(secondData);
        Assert.Equal(2, secondIds.Length);
        Assert.Empty(firstIds.Intersect(secondIds, StringComparer.Ordinal));

        using var third = await client.GetAsync(
            $"{query}&page=3&resultSetRevision={revision}");
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        var thirdData = await ReadDataAsync(third);
        Assert.Equal(revision, ReadRevision(thirdData));
        var thirdIds = ItemIds(thirdData);
        Assert.Empty(firstIds.Concat(secondIds).Intersect(thirdIds, StringComparer.Ordinal));
        Assert.Equal(
            noteIds.Concat(taskIds).Concat(eventIds).OrderBy(id => id, StringComparer.Ordinal),
            firstIds.Concat(secondIds).Concat(thirdIds).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CrossDomainChangedVisibleDataExpiresRevisionAs40901()
    {
        var noteId = Guid.NewGuid().ToString("D");
        var taskId = Guid.NewGuid().ToString("D");
        var eventId = Guid.NewGuid().ToString("D");
        var title = "alpha note";
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", noteId, title, 50)));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", taskId, "alpha task", 60)));
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", eventId, "alpha event", 70,
                recurrenceId: "2026-01-01T09:00:00Z")));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-cross-changed-data");

        using var first = await client.GetAsync("/api/v1/search?q=alpha&page=1&pageSize=1");
        var revision = ReadRevision(await ReadDataAsync(first));
        title = "alpha note changed";

        using var rebuild = await client.PostAsJsonAsync(
            "/api/v1/search/reindex", new SearchReindexRequest("note", "incremental"));
        Assert.Equal(HttpStatusCode.OK, rebuild.StatusCode);
        Assert.True(Assert.Single((await ReadDataAsync(rebuild))
            .GetProperty("domains").EnumerateArray()).GetProperty("succeeded").GetBoolean());

        using var stale = await client.GetAsync(
            $"/api/v1/search?q=alpha&page=2&pageSize=1&resultSetRevision={revision}");

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(stale)).Code);
    }

    [Fact]
    public async Task CrossDomainChangedRequestContractExpiresRevisionAs40901()
    {
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", Guid.NewGuid().ToString("D"), "alpha note", 10)));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", Guid.NewGuid().ToString("D"), "alpha task", 20),
            Hit("task", Guid.NewGuid().ToString("D"), "alpha task two", 50)));
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", Guid.NewGuid().ToString("D"), "alpha event", 30,
                recurrenceId: "2026-01-01T09:00:00Z")));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-cross-contract");

        using var first = await client.GetAsync("/api/v1/search?q=alpha&page=1&pageSize=2");
        var revision = ReadRevision(await ReadDataAsync(first));
        var changedUrls = new[]
        {
            $"/api/v1/search?q=beta&page=2&pageSize=2&resultSetRevision={revision}",
            $"/api/v1/search?q=alpha&page=2&pageSize=2&resultSetRevision={revision}&scope=task",
            $"/api/v1/search?q=alpha&page=2&pageSize=2&resultSetRevision={revision}&sort=recent_created",
            $"/api/v1/search?q=alpha&page=2&pageSize=2&resultSetRevision={revision}&match=any",
            $"/api/v1/search?q=alpha&page=2&pageSize=3&resultSetRevision={revision}"
        };

        foreach (var url in changedUrls)
        {
            using var stale = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(stale)).Code);
        }
    }

    [Fact]
    public async Task NoteOnlyStaleContinuationKeeps40901()
    {
        var title = "alpha note";
        var firstId = Guid.NewGuid().ToString("D");
        var secondId = Guid.NewGuid().ToString("D");
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", firstId, title + " one", 10),
            Hit("note", secondId, title + " two", 20)));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-note-stale");

        using var first = await client.GetAsync(
            "/api/v1/search?q=alpha&scope=note&page=1&pageSize=1");
        var revision = ReadRevision(await ReadDataAsync(first));
        title = "alpha note changed";

        using var rebuild = await client.PostAsJsonAsync(
            "/api/v1/search/reindex", new SearchReindexRequest("note", "incremental"));
        Assert.Equal(HttpStatusCode.OK, rebuild.StatusCode);
        Assert.True(Assert.Single((await ReadDataAsync(rebuild))
            .GetProperty("domains").EnumerateArray()).GetProperty("succeeded").GetBoolean());

        using var stale = await client.GetAsync(
            $"/api/v1/search?q=alpha&scope=note&page=2&pageSize=1&resultSetRevision={revision}");

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(stale)).Code);
    }

    [Fact]
    public async Task MissingRevisionRejectsCrossDomainContinuationAs40901()
    {
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", Guid.NewGuid().ToString("D"), "alpha note", 10)));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", Guid.NewGuid().ToString("D"), "alpha task", 20),
            Hit("task", Guid.NewGuid().ToString("D"), "alpha task two", 30)));
        using var factory = CreateHost(note, task);
        using var client = await AuthedClientAsync(factory, "search-cross-missing-revision");

        using var response = await client.GetAsync("/api/v1/search?q=alpha&page=2&pageSize=2");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(response)).Code);
        Assert.Equal(0, note.Calls);
        Assert.Equal(0, task.Calls);
    }

    [Fact]
    public async Task MalformedCrossDomainRevisionIsValidationErrorBeforeProviders()
    {
        var note = new StubProvider("note", _ => Response("note",
            Hit("note", Guid.NewGuid().ToString("D"), "alpha note", 10)));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", Guid.NewGuid().ToString("D"), "alpha task", 20)));
        using var factory = CreateHost(note, task);
        using var client = await AuthedClientAsync(factory, "search-cross-bad-revision");

        foreach (var revision in new[] { "abc", new string('z', 64), new string('a', 63) })
        {
            using var response = await client.GetAsync(
                $"/api/v1/search?q=alpha&page=2&pageSize=2&resultSetRevision={revision}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(response)).Code);
        }

        Assert.Equal(0, note.Calls);
        Assert.Equal(0, task.Calls);
    }

    [Fact]
    public async Task EmptyCrossDomainResultIsSuccessfulAndRevisionBound()
    {
        var note = new StubProvider("note", _ => Response("note"));
        var task = new StubProvider("task", _ => Response("task"));
        var @event = new StubProvider("event", _ => Response("event"));
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-cross-empty");

        using var first = await client.GetAsync("/api/v1/search?q=missing&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstRoot = await ReadRootAsync(first);
        Assert.Equal(0, firstRoot.GetProperty("code").GetInt32());
        var firstData = firstRoot.GetProperty("data");
        Assert.Equal(0, firstData.GetProperty("totalCount").GetInt32());
        var revision = ReadRevision(firstData);

        using var second = await client.GetAsync(
            $"/api/v1/search?q=missing&page=2&pageSize=20&resultSetRevision={revision}");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondData = await ReadDataAsync(second);
        Assert.Equal(revision, ReadRevision(secondData));
        Assert.Empty(secondData.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ProviderFailureKeepsLastGoodIndexAndSnapshotRevision()
    {
        var failNote = false;
        var noteIds = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var taskIds = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var eventIds = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var noteDocuments = Response("note",
            Hit("note", noteIds[0], "alpha note 1", 10),
            Hit("note", noteIds[1], "alpha note 2", 40));
        var taskDocuments = Response("task",
            Hit("task", taskIds[0], "alpha task 1", 20),
            Hit("task", taskIds[1], "alpha task 2", 50));
        var eventDocuments = Response("event",
            Hit("event", eventIds[0], "alpha event 1", 30,
                recurrenceId: "2026-01-01T09:00:00Z"),
            Hit("event", eventIds[1], "alpha event 2", 60,
                recurrenceId: "2026-01-02T09:00:00Z"));
        var note = new StubProvider("note", _ => failNote
            ? throw new InvalidOperationException("synthetic note failure")
            : noteDocuments);
        var task = new StubProvider("task", _ => taskDocuments);
        var @event = new StubProvider("event", _ => eventDocuments);
        using var factory = CreateHost(note, task, @event);
        using var client = await AuthedClientAsync(factory, "search-cross-provider-failure");

        using var first = await client.GetAsync("/api/v1/search?q=alpha&page=1&pageSize=2");
        var revision = ReadRevision(await ReadDataAsync(first));
        failNote = true;

        var callsBeforeRefresh = note.Calls;
        using var failedRefresh = await client.GetAsync("/api/v1/search?q=alpha&page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, failedRefresh.StatusCode);
        var failedFirstPage = await ReadDataAsync(failedRefresh);
        Assert.Equal(revision, ReadRevision(failedFirstPage));
        Assert.Equal("50001", failedFirstPage.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "note")
            .GetProperty("failure").GetProperty("code").GetString());
        Assert.Equal(callsBeforeRefresh + 1, note.Calls);
        var callsAfterRefresh = note.Calls;

        using var failed = await client.GetAsync(
            $"/api/v1/search?q=alpha&page=2&pageSize=2&resultSetRevision={revision}");
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        var failedRoot = await ReadRootAsync(failed);
        Assert.Equal(0, failedRoot.GetProperty("code").GetInt32());
        var failedData = failedRoot.GetProperty("data");
        Assert.Equal(6, failedData.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, failedData.GetProperty("items").GetArrayLength());
        var noteGroup = failedData.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "note");
        Assert.Equal("50001", noteGroup.GetProperty("failure").GetProperty("code").GetString());
        Assert.Equal(revision, ReadRevision(failedData));
        Assert.Contains(failedData.GetProperty("items").EnumerateArray(),
            item => noteIds.Contains(item.GetProperty("id").GetString(), StringComparer.Ordinal));
        var failedNoteItems = failedData.GetProperty("items").EnumerateArray()
            .Where(item => noteIds.Contains(item.GetProperty("id").GetString(), StringComparer.Ordinal))
            .ToArray();
        Assert.NotEmpty(failedNoteItems);
        Assert.All(failedNoteItems, item =>
            Assert.Equal("50001", item.GetProperty("failure").GetProperty("code").GetString()));
        Assert.Equal(callsAfterRefresh, note.Calls);

        failNote = false;
        using var retry = await client.PostAsJsonAsync(
            "/api/v1/search/reindex", new SearchReindexRequest("note", "incremental"));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var recovered = await client.GetAsync(
            $"/api/v1/search?q=alpha&page=2&pageSize=2&resultSetRevision={revision}");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var recoveredData = await ReadDataAsync(recovered);
        Assert.Equal(revision, ReadRevision(recoveredData));
        var recoveredNoteItems = recoveredData.GetProperty("items").EnumerateArray()
            .Where(item => noteIds.Contains(item.GetProperty("id").GetString(), StringComparer.Ordinal))
            .ToArray();
        Assert.NotEmpty(recoveredNoteItems);
        Assert.All(recoveredNoteItems, item =>
            Assert.Equal(JsonValueKind.Null, item.GetProperty("failure").ValueKind));
        Assert.Null(recoveredData.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "note")
            .GetProperty("failure").GetString());
    }

    [Fact]
    public async Task MatchModeAndTermsAreAppliedByTheSelectedIndexDomain()
    {
        var note = new StubProvider("note", _ => Response("note",
            Document("note", Guid.NewGuid().ToString("D"), "Alpha note",
                new SearchIndexField("title", "标题", "alpha note", 70)),
            Document("note", Guid.NewGuid().ToString("D"), "Beta note",
                new SearchIndexField("title", "标题", "beta note", 70))));
        var task = new StubProvider("task", _ => Response("task"));
        using var factory = CreateHost(note, task);
        using var client = await AuthedClientAsync(factory, "search-match");

        using var response = await client.GetAsync(
            "/api/v1/search?q=alpha%20%20beta%20alpha&match=any&scope=note");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await ReadDataAsync(response);
        Assert.Equal(2, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, data.GetProperty("items").GetArrayLength());
        Assert.All(data.GetProperty("items").EnumerateArray(),
            item => Assert.Equal("note", item.GetProperty("domain").GetString()));
        Assert.Equal(1, note.Calls);
        Assert.Equal(0, task.Calls);

        using var all = await client.GetAsync(
            "/api/v1/search?q=alpha%20%20beta%20alpha&match=all&scope=note");
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Empty((await ReadDataAsync(all)).GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData("page=0", "page")]
    [InlineData("pageSize=101", "pageSize")]
    [InlineData("limit=0", "limit")]
    [InlineData("sort=unknown", "sort")]
    [InlineData("match=unknown", "match")]
    [InlineData("scope=file", "scope")]
    [InlineData("scope=unknown", "scope")]
    public async Task InvalidQueryRulesReturn400WithStableCode(string query, string _)
    {
        using var factory = CreateHost(new StubProvider("note", _ => Response("note")));
        using var client = await AuthedClientAsync(factory, "search-validation-" + Guid.NewGuid().ToString("N"));

        using var response = await client.GetAsync($"/api/v1/search?q=x&{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await AuthRegistrationTestHost.ReadErrorAsync(response);
        Assert.Equal(40001, error.Code);
    }

    [Fact]
    public async Task OverlongAndTermHeavyQueriesReturn400()
    {
        using var factory = CreateHost(new StubProvider("note", _ => Response("note")));
        using var client = await AuthedClientAsync(factory, "search-length");

        using var tooLong = await client.GetAsync(
            $"/api/v1/search?q={Uri.EscapeDataString(new string('长', 201))}");
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(tooLong)).Code);

        var terms = string.Join(' ', Enumerable.Range(0, 11).Select(i => $"t{i}"));
        using var tooManyTerms = await client.GetAsync(
            $"/api/v1/search?q={Uri.EscapeDataString(terms)}");
        Assert.Equal(HttpStatusCode.BadRequest, tooManyTerms.StatusCode);
        Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(tooManyTerms)).Code);
    }

    [Fact]
    public async Task LegacyTypeAndLimitParametersReturn40001()
    {
        var note = new StubProvider("note", _ => Response("note"));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-legacy");

        var queries = new[]
        {
            "type=task",
            "limit=20",
            "type=task&limit=1",
            "type=file&limit=20"
        };
        foreach (var query in queries)
        {
            using var response = await client.GetAsync("/api/v1/search?q=alpha&" + query);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(response)).Code);
        }

        Assert.Equal(0, note.Calls);
    }

    [Fact]
    public async Task AnonymousSearchIsUnauthorized()
    {
        using var factory = CreateHost(new StubProvider("note", _ => Response("note")));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/v1/search?q=x");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task NoteFieldsScopeIsParsedAndEchoedWithoutChangingOtherDomains()
    {
        var note = new StubProvider("note", _ => Response("note",
            Document("note", Guid.NewGuid().ToString("D"), "显示标题",
                new SearchIndexField("title", "标题", "显示标题", 70),
                new SearchIndexField("body", "正文", "研究正文", 40))));
        var task = new StubProvider("task", _ => Response("task",
            Hit("task", Guid.NewGuid().ToString("D"), "研究任务", 20)));
        using var factory = CreateHost(note, task);
        using var client = await AuthedClientAsync(factory, "search-note-fields");

        using var selected = await client.GetAsync(
            "/api/v1/search?q=%E7%A0%94%E7%A9%B6&noteFields=Title%2Cbody");
        Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
        var selectedData = await ReadDataAsync(selected);
        Assert.Equal("title,body", selectedData.GetProperty("noteFields").GetString());
        var noteGroup = selectedData.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "note");
        Assert.Equal(1, noteGroup.GetProperty("totalCount").GetInt32());
        var selectedNote = Assert.Single(noteGroup.GetProperty("items").EnumerateArray());
        Assert.Equal("body", Assert.Single(selectedNote.GetProperty("matchedFields").EnumerateArray())
            .GetString());
        Assert.Contains(selectedData.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("domain").GetString() == "task");

        using var empty = await client.GetAsync("/api/v1/search?q=%E7%A0%94%E7%A9%B6&noteFields=");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        var emptyData = await ReadDataAsync(empty);
        Assert.Equal(string.Empty, emptyData.GetProperty("noteFields").GetString());
        Assert.Equal(0, emptyData.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "note")
            .GetProperty("totalCount").GetInt32());

        using var omitted = await client.GetAsync("/api/v1/search?q=%E7%A0%94%E7%A9%B6");
        Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        var omittedData = await ReadDataAsync(omitted);
        Assert.Equal("all", omittedData.GetProperty("noteFields").GetString());
        Assert.Equal(1, omittedData.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "note")
            .GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task UnknownNoteFieldIsRejectedBeforeProvidersRun()
    {
        var note = new StubProvider("note", _ => Response("note"));
        using var factory = CreateHost(note);
        using var client = await AuthedClientAsync(factory, "search-note-fields-invalid");

        using var response = await client.GetAsync("/api/v1/search?q=x&noteFields=title%2Cbogus");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(response)).Code);
        Assert.Equal(0, note.Calls);
    }

    [Fact]
    public async Task IndexedDocumentsAreReturnedUnderTheirDeclaredDomain()
    {
        var eventId = Guid.NewGuid().ToString("D");
        var @event = new StubProvider("event", _ => Response("event",
            Hit("event", eventId, "未填领域", 10, searchText: "x")));
        using var factory = CreateHost(@event);
        using var client = await AuthedClientAsync(factory, "search-normalize");

        using var response = await client.GetAsync("/api/v1/search?q=x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await ReadDataAsync(response);
        var item = Assert.Single(data.GetProperty("items").EnumerateArray());
        Assert.Equal("event", item.GetProperty("domain").GetString());
        Assert.Equal("server", item.GetProperty("sourceState").GetString());
        var eventGroup = data.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("domain").GetString() == "event");
        Assert.Single(eventGroup.GetProperty("items").EnumerateArray());
    }

    private static WebApplicationFactory<Program> CreateHost(params StubProvider[] providers)
        => AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("search-endpoint"))
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ISearchProvider>();
                    services.RemoveAll<ISearchIndexProvider>();
                    foreach (var provider in providers)
                        services.AddSingleton<ISearchIndexProvider>(provider);
                });
            });

    private static async Task<HttpClient> AuthedClientAsync(
        WebApplicationFactory<Program> factory, string username)
    {
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, username + "-" + Guid.NewGuid().ToString("N"));
        return AuthRegistrationTestHost.Authed(factory, session.AccessToken);
    }

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
        => (await AuthRegistrationTestHost.ReadJsonAsync(response)).GetProperty("data");

    private static async Task<JsonElement> ReadRootAsync(HttpResponseMessage response)
        => await AuthRegistrationTestHost.ReadJsonAsync(response);

    private static string ReadRevision(JsonElement data)
    {
        var value = data.GetProperty("resultSetRevision");
        Assert.Equal(JsonValueKind.String, value.ValueKind);
        var revision = value.GetString()!;
        Assert.Equal(64, revision.Length);
        Assert.All(revision, character => Assert.True(Uri.IsHexDigit(character)));
        return revision;
    }

    private static string[] ItemIds(JsonElement data)
        => data.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!)
            .ToArray();

    private static IReadOnlyList<SearchIndexDocument> Response(
        string domain, params SearchIndexDocument[] items) => items;

    private static SearchIndexDocument Hit(
        string domain,
        string id,
        string title,
        double score,
        DateTimeOffset? updated = null,
        DateTimeOffset? created = null,
        string? recurrenceId = null,
        string? searchText = null)
    {
        var at = updated ?? DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var fields = new List<SearchIndexField>
        {
            new("title", "标题", title, score)
        };
        if (searchText is not null)
            fields.Add(new SearchIndexField("description", "描述", searchText, score));
        var documentId = recurrenceId is null ? id : $"{id}|{recurrenceId}";
        var occurrence = domain == "event"
            ? new SearchEventOccurrence(Guid.Parse(id), recurrenceId, null, at)
            : null;
        return new SearchIndexDocument(
            documentId,
            id,
            domain,
            domain == "note" ? "notes" : "calendar",
            domain,
            title,
            domain == "note" ? $"/native-notes?note={id}" : domain == "task"
                ? $"/tasks?task={id}"
                : $"/calendar?event={id}",
            fields,
            at,
            created ?? at.AddDays(-1),
            occurrence);
    }

    private static SearchIndexDocument Document(
        string domain,
        string id,
        string title,
        params SearchIndexField[] fields)
    {
        var at = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        return new SearchIndexDocument(
            id, id, domain, domain == "note" ? "notes" : "calendar", domain, title,
            domain == "note" ? $"/native-notes?note={id}" : domain == "task"
                ? $"/tasks?task={id}"
                : $"/calendar?event={id}",
            fields, at, at.AddDays(-1));
    }

    private sealed class StubProvider(
        string domain,
        Func<Guid, IReadOnlyList<SearchIndexDocument>> buildIndex) : ISearchIndexProvider
    {
        public string Domain => domain;
        public int Calls { get; private set; }
        public Func<CancellationToken, Task>? BeforeBuild { get; set; }

        public async Task<IReadOnlyList<SearchIndexDocument>> BuildIndexAsync(
            Guid ownerId, CancellationToken ct)
        {
            Calls++;
            ct.ThrowIfCancellationRequested();
            if (BeforeBuild is not null) await BeforeBuild(ct);
            return buildIndex(ownerId);
        }
    }
}
