using System.Net;
using System.Net.Http.Json;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pim.UnitTests.Harness;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// R04：任务列表的真实 HTTP 入口。重复 status 是 OR；statuses 只保留旧版兼容读取，
/// 与 status 同传必须 400/2057；taskBookId 在分页和 totalCount 之前生效，且先受 owner 约束。
/// </summary>
public sealed class TaskListFilterHttpTests : IClassFixture<TaskListFilterHttpTests.SharedHostFixture>
{
    private const string Root = "/api/v1/calendar";

    public sealed class SharedHostFixture : IAsyncLifetime
    {
        public WebApplicationFactory<Program> Factory { get; private set; } = null!;
        public HttpClient ClientA { get; private set; } = null!;
        public HttpClient ClientB { get; private set; } = null!;
        public Guid BookA1 { get; private set; }
        public Guid BookA2 { get; private set; }
        public Guid BookB1 { get; private set; }
        public Guid ForeignBookIdForB => BookA1;

        public async Task InitializeAsync()
        {
            Factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("task-list-filter"));

            // Q01 / e377：公开注册已移除；隔离落用户后走真实登录，保留 R04 的真实 HTTP 面。
            var sessionA = await AuthRegistrationTestHost.SeedAndLoginAsync(Factory, "task-list-a");
            var sessionB = await AuthRegistrationTestHost.SeedAndLoginAsync(Factory, "task-list-b");
            ClientA = AuthRegistrationTestHost.Authed(Factory, sessionA.AccessToken);
            ClientB = AuthRegistrationTestHost.Authed(Factory, sessionB.AccessToken);

            BookA1 = await CreateBookAsync(ClientA, "A1");
            BookA2 = await CreateBookAsync(ClientA, "A2");
            BookB1 = await CreateBookAsync(ClientB, "B1");

            var due = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
            var planned = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 3; i++)
            {
                await CreateTaskAsync(ClientA, $"A1 open {i}", "NEEDS-ACTION", 9, BookA1, due, planned);
                await CreateTaskAsync(ClientA, $"A1 process {i}", "IN-PROCESS", 5, BookA1, due, planned);
            }
            await CreateTaskAsync(ClientA, "A1 done", "COMPLETED", 1, BookA1, due, planned);
            await CreateTaskAsync(ClientA, "A2 open", "NEEDS-ACTION", 9, BookA2, due, planned);
            await CreateTaskAsync(ClientB, "B open", "NEEDS-ACTION", 9, BookB1, due, planned);
        }

        public Task DisposeAsync()
        {
            ClientA.Dispose();
            ClientB.Dispose();
            Factory.Dispose();
            return Task.CompletedTask;
        }

        private static async Task<Guid> CreateBookAsync(HttpClient client, string name)
        {
            var response = await client.PostAsJsonAsync($"{Root}/task-books", new { name });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadDataAsync(response)).GetProperty("id").GetGuid();
        }

        private static async Task CreateTaskAsync(
            HttpClient client,
            string title,
            string status,
            int priority,
            Guid taskBookId,
            DateTimeOffset due,
            DateTimeOffset planned)
        {
            var response = await client.PostAsJsonAsync($"{Root}/tasks", new
            {
                title,
                status,
                priority,
                taskBookId,
                due,
                dtStart = planned,
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
    }

    private readonly SharedHostFixture _host;

    public TaskListFilterHttpTests(SharedHostFixture host) => _host = host;

    [Theory]
    [InlineData("sortBy=unknown", 2062)]
    [InlineData("sortBy=priority&status=UNKNOWN&withoutTaskBook=true", 2057)]
    [InlineData("sortBy=due&status=COMPLETED&statuses=IN-PROCESS", 2057)]
    [InlineData("withoutTaskBook=true&taskBookId=11111111-1111-1111-1111-111111111111", 2062)]
    public async Task InvalidListFiltersRejectTheWholeRequest(string query, int code)
    {
        var (status, root) = await GetRawAsync(_host.ClientA, query);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(code, root.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task TodayFiltersUseShanghaiFourAmAndRespectPlanRemovalOnTheHttpRoute()
    {
        // 上海 12 月 21 日 03:30，仍属于 12 月 20 日业务日。
        var now = new DateTimeOffset(2026, 12, 20, 19, 30, 0, TimeSpan.Zero);
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("task-list-today"))
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(ServiceTestBase.Time(now));
            }));
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "task-list-today");
        using var client = AuthRegistrationTestHost.Authed(factory, session.AccessToken);
        var end = now.AddMinutes(30);
        var start = end.AddDays(-1);

        async Task<Guid> CreateAsync(string title, DateTimeOffset due, int priority)
        {
            var task = await ReadDataAsync(await client.PostAsJsonAsync($"{Root}/tasks", new { title, priority, due }));
            return task.GetProperty("id").GetGuid();
        }

        var atStart = await CreateAsync("start", start, 1);
        await CreateAsync("before", start.AddTicks(-1), 9);
        var beforeEnd = await CreateAsync("late", end.AddTicks(-1), 9);
        await CreateAsync("next", end, 9);

        async Task<Guid[]> QueryAsync(string filter)
        {
            var data = await ReadDataAsync(await client.GetAsync($"{Root}/tasks?{filter}"));
            var ids = data.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal(ids.Length, data.GetProperty("totalCount").GetInt32());
            return ids;
        }

        Assert.Equal(new[] { atStart, beforeEnd }, await QueryAsync("dueToday=true&sortBy=due"));
        Assert.Equal(new[] { beforeEnd, atStart }, await QueryAsync("dueToday=true&sortBy=priority"));
        Assert.Equal(4, (await QueryAsync("withoutTaskBook=true")).Length);
        Assert.Equal(4, (await QueryAsync("sortBy=due")).Length);

        var segments = $"{Root}/tasks/{atStart}/segments";
        var segment = await ReadDataAsync(await client.PostAsJsonAsync(segments, new
        {
            startsAt = start.AddHours(-1), endsAt = start.AddHours(1), status = "planned", source = "manual"
        }));
        const string planned = "plannedToday=true&withoutTaskBook=true&status=NEEDS-ACTION&status=IN-PROCESS";
        Assert.Equal(new[] { atStart }, await QueryAsync(planned));
        (await client.DeleteAsync($"{segments}/{segment.GetProperty("id").GetGuid()}")).EnsureSuccessStatusCode();
        Assert.Empty(await QueryAsync(planned));
    }

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        Assert.Equal(0, document.RootElement.GetProperty("code").GetInt32());
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Root)> GetRawAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"{Root}/tasks?{query}");
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return (response.StatusCode, document.RootElement.Clone());
    }

    [Fact]
    public async Task TaskBookAndRepeatedStatusAreAndedBeforePagingAndTotal()
    {
        var (status, root) = await GetRawAsync(
            _host.ClientA,
            $"taskBookId={_host.BookA1}&status=NEEDS-ACTION&status=IN-PROCESS&page=2&pageSize=2");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = root.GetProperty("data");
        Assert.Equal(6, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, data.GetProperty("totalPages").GetInt32());
        Assert.Equal(2, data.GetProperty("items").GetArrayLength());
        Assert.All(data.GetProperty("items").EnumerateArray(), item =>
        {
            Assert.Equal(_host.BookA1, item.GetProperty("taskBookId").GetGuid());
            Assert.True(item.GetProperty("status").GetString() is "NEEDS-ACTION" or "IN-PROCESS");
        });
    }

    [Fact]
    public async Task TaskBookOwnershipWinsBeforeStatusAndReturnsAnEmptyPage()
    {
        var (status, root) = await GetRawAsync(
            _host.ClientB,
            $"taskBookId={_host.ForeignBookIdForB}&status=NEEDS-ACTION");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = root.GetProperty("data");
        Assert.Equal(0, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, data.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task StatusAndStatusesTogetherReturn400With2057()
    {
        var (status, root) = await GetRawAsync(
            _host.ClientA,
            "status=NEEDS-ACTION&statuses=IN-PROCESS");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(2057, root.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UndeclaredStatusesAloneKeepsTheLegacyArrayShape()
    {
        var (status, root) = await GetRawAsync(_host.ClientA, "statuses=IN-PROCESS");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = root.GetProperty("data");
        Assert.Equal(JsonValueKind.Array, data.ValueKind);
        Assert.Equal(8, data.GetArrayLength());
    }

    [Fact]
    public async Task InvalidStatusWithTaskBookReturns400With2057()
    {
        var (status, root) = await GetRawAsync(
            _host.ClientA,
            $"taskBookId={_host.BookA1}&status=UNKNOWN");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(2057, root.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task SearchPriorityAndTimeWindowAreAndedWithStatusAndTaskBook()
    {
        var (status, root) = await GetRawAsync(
            _host.ClientA,
            $"taskBookId={_host.BookA1}&status=NEEDS-ACTION&search=A1%20open&priority=9"
            + "&dueFrom=2026-12-20T00%3A00%3A00Z&dueTo=2026-12-20T23%3A59%3A59Z"
            + "&plannedFrom=2026-12-21T00%3A00%3A00Z&plannedTo=2026-12-21T23%3A59%3A59Z");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = root.GetProperty("data");
        Assert.Equal(3, data.GetProperty("totalCount").GetInt32());
        Assert.All(data.GetProperty("items").EnumerateArray(), item =>
        {
            Assert.Equal(_host.BookA1, item.GetProperty("taskBookId").GetGuid());
            Assert.Equal("NEEDS-ACTION", item.GetProperty("status").GetString());
            Assert.Equal(9, item.GetProperty("priority").GetInt32());
            Assert.StartsWith("A1 open", item.GetProperty("title").GetString()!);
        });
    }

    [Fact]
    public async Task ClearedStatusAndTaskBookSwitchKeepTotalsAndItemsScoped()
    {
        var (statusA1, rootA1) = await GetRawAsync(
            _host.ClientA,
            $"taskBookId={_host.BookA1}&page=1&pageSize=100");

        Assert.Equal(HttpStatusCode.OK, statusA1);
        var dataA1 = rootA1.GetProperty("data");
        Assert.Equal(7, dataA1.GetProperty("totalCount").GetInt32());
        var itemsA1 = dataA1.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(7, itemsA1.Length);
        Assert.Equal(7, itemsA1.Select(item => item.GetProperty("id").GetGuid()).Distinct().Count());
        Assert.All(itemsA1, item => Assert.Equal(_host.BookA1, item.GetProperty("taskBookId").GetGuid()));
        Assert.Contains(itemsA1, item => item.GetProperty("status").GetString() == "COMPLETED");

        var (statusA2, rootA2) = await GetRawAsync(
            _host.ClientA,
            $"taskBookId={_host.BookA2}&page=1&pageSize=100");

        Assert.Equal(HttpStatusCode.OK, statusA2);
        var dataA2 = rootA2.GetProperty("data");
        Assert.Equal(1, dataA2.GetProperty("totalCount").GetInt32());
        var itemA2 = Assert.Single(dataA2.GetProperty("items").EnumerateArray());
        Assert.Equal(_host.BookA2, itemA2.GetProperty("taskBookId").GetGuid());
        Assert.Equal("A2 open", itemA2.GetProperty("title").GetString());
    }
}
