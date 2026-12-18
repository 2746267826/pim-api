using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Calendar;

/// <summary>
/// R04 REST 多状态筛选验收专测（#446）：只封 REST 层真实 HTTP 入口
/// （<c>GET /api/v1/calendar/tasks</c>），经真实路由 / 鉴权 / 服务层读写隔离库。
/// 既有裁定原文（<c>CalendarModule</c> 与 <c>CalendarService.NormalizeTaskStatusFilter</c>）：
/// 重复 <c>status</c> 是 OR 并集、重复值去重；混入任意非法值（未知 / 逗号分隔 /
/// 小写 / 前后空格 / 空值混用）整单 400 + 2057，绝不静默返回 0 条；
/// 未声明的旧 <c>statuses</c> 单独出现时按未知参数忽略（兼容口径，走旧数组形态）；
/// <c>status</c> 与 <c>statuses</c> 同时出现时整单拒绝 400 + 2057。
/// 本类不重复服务层纯逻辑断言（见 CalendarTaskPlanningTests）与既有 HTTP 覆盖
/// （见 TaskListFilterHttpTests 的 taskBook 维度），只从验收四点逐项钉住上述裁定，
/// 并以故障对照（第一值口径 / 静默归零口径的错误预言）证明每条断言都会失败。
/// </summary>
public sealed class R04RestMultiStatusFilterAcceptanceTests
    : IClassFixture<R04RestMultiStatusFilterAcceptanceTests.SharedHostFixture>
{
    private const string Root = "/api/v1/calendar";
    private const int InvalidStatusCode = 2057;

    // 种子真值：A 的 6 条（四状态齐备）+ B 的 1 条（owner 隔离对照）。
    private static readonly (string Title, string Status)[] SeedA =
    [
        ("r04-a-open-1", "NEEDS-ACTION"),
        ("r04-a-open-2", "NEEDS-ACTION"),
        ("r04-a-proc-1", "IN-PROCESS"),
        ("r04-a-proc-2", "IN-PROCESS"),
        ("r04-a-done", "COMPLETED"),
        ("r04-a-cancelled", "CANCELLED"),
    ];

    private static readonly (string Title, string Status)[] SeedB =
    [
        ("r04-b-open", "NEEDS-ACTION"),
    ];

    public sealed class SharedHostFixture : IAsyncLifetime
    {
        public HttpClient ClientA { get; private set; } = null!;
        public HttpClient ClientB { get; private set; } = null!;
        private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory = null!;

        public async Task InitializeAsync()
        {
            _factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("r04-rest-multi-status"));

            var sessionA = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "r04-rest-a");
            var sessionB = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "r04-rest-b");
            ClientA = AuthRegistrationTestHost.Authed(_factory, sessionA.AccessToken);
            ClientB = AuthRegistrationTestHost.Authed(_factory, sessionB.AccessToken);

            foreach (var (title, status) in SeedA)
                await CreateTaskAsync(ClientA, title, status);
            foreach (var (title, status) in SeedB)
                await CreateTaskAsync(ClientB, title, status);
        }

        public Task DisposeAsync()
        {
            ClientA.Dispose();
            ClientB.Dispose();
            _factory.Dispose();
            return Task.CompletedTask;
        }

        private static async Task CreateTaskAsync(HttpClient client, string title, string status)
        {
            var response = await client.PostAsJsonAsync($"{Root}/tasks", new
            {
                title,
                status,
                priority = 1,
            });
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            _ = body;
        }
    }

    private readonly SharedHostFixture _host;

    public R04RestMultiStatusFilterAcceptanceTests(SharedHostFixture host) => _host = host;

    private async Task<(HttpStatusCode Status, JsonElement Root, string Body)> GetRawAsync(string query)
    {
        var response = await _host.ClientA.GetAsync($"{Root}/tasks?{query}");
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return (response.StatusCode, document.RootElement.Clone(), body);
    }

    private static JsonElement AssertPagedOk((HttpStatusCode Status, JsonElement Root, string Body) result)
    {
        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(0, result.Root.GetProperty("code").GetInt32());
        var data = result.Root.GetProperty("data");
        Assert.Equal(JsonValueKind.Object, data.ValueKind);
        return data;
    }

    private static void AssertInvalidStatusRejection(
        (HttpStatusCode Status, JsonElement Root, string Body) result)
    {
        // 不是 200 空页，而是整单拒绝：400 + 2057，且响应里没有成功分页信封。
        Assert.Equal(HttpStatusCode.BadRequest, result.Status);
        Assert.Equal(InvalidStatusCode, result.Root.GetProperty("code").GetInt32());
        Assert.DoesNotContain("totalCount", result.Body);
    }

    private static string[] TitlesOf(JsonElement pagedData) =>
        pagedData.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("title").GetString()!)
            .OrderBy(title => title, StringComparer.Ordinal)
            .ToArray();

    // ------------------------------------------------------------------
    // 1. 重复 status 多选返回并集（OR），重复值去重，single 仍可用，他人任务不混入。
    // ------------------------------------------------------------------

    [Fact]
    public async Task RepeatedStatus_ReturnsUnionOfRequestedStatuses()
    {
        var result = await GetRawAsync(
            "status=NEEDS-ACTION&status=IN-PROCESS&page=1&pageSize=100");

        var data = AssertPagedOk(result);
        Assert.Equal(4, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(
            new[] { "r04-a-open-1", "r04-a-open-2", "r04-a-proc-1", "r04-a-proc-2" },
            TitlesOf(data));
        Assert.All(
            data.GetProperty("items").EnumerateArray(),
            item => Assert.Contains(
                item.GetProperty("status").GetString(),
                new[] { "NEEDS-ACTION", "IN-PROCESS" }));
    }

    [Fact]
    public async Task RepeatedStatus_DuplicatesAreIgnoredAndOthersExcluded()
    {
        var duplicated = AssertPagedOk(await GetRawAsync(
            "status=NEEDS-ACTION&status=NEEDS-ACTION&page=1&pageSize=100"));
        Assert.Equal(2, duplicated.GetProperty("totalCount").GetInt32());
        Assert.Equal(new[] { "r04-a-open-1", "r04-a-open-2" }, TitlesOf(duplicated));

        var single = AssertPagedOk(await GetRawAsync("status=COMPLETED&page=1&pageSize=100"));
        Assert.Equal(1, single.GetProperty("totalCount").GetInt32());
        Assert.Equal(new[] { "r04-a-done" }, TitlesOf(single));

        // owner 隔离：并集里不得混入 B 的任务（B 恰好也有一条 NEEDS-ACTION）。
        Assert.DoesNotContain("r04-b-open", TitlesOf(duplicated));
    }

    // ------------------------------------------------------------------
    // 2. 混入未知/非法状态不静默归零：整单 400 + 2057。
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("status=NEEDS-ACTION&status=UNKNOWN")]       // 有效 + 未知混选
    [InlineData("status=UNKNOWN")]                            // 纯未知
    [InlineData("status=NEEDS-ACTION,IN-PROCESS")]            // 逗号分隔不合法
    [InlineData("status=needs-action&status=IN-PROCESS")]     // 大小写严格
    [InlineData("status=%20NEEDS-ACTION%20")]                 // 前后空格不 trim
    [InlineData("status=NEEDS-ACTION&status=")]               // 空值与有效值混用
    public async Task MixedInvalidStatus_FailsWholeRequestInsteadOfSilentZero(string query)
    {
        var result = await GetRawAsync(query);

        AssertInvalidStatusRejection(result);
    }

    // ------------------------------------------------------------------
    // 3. 旧 statuses 单独出现时的兼容口径：未声明参数被忽略，走旧无参路径。
    // ------------------------------------------------------------------

    [Fact]
    public async Task LegacyStatusesAlone_IsIgnoredOnLegacyArrayShape()
    {
        var result = await GetRawAsync("statuses=IN-PROCESS");

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(0, result.Root.GetProperty("code").GetInt32());
        var data = result.Root.GetProperty("data");

        // 旧形态是裸数组（非分页信封），且按「参数不存在」返回 A 的全部任务，
        // 状态集合四种齐备 —— 证明 statuses 没有被当作筛选条件消费。
        Assert.Equal(JsonValueKind.Array, data.ValueKind);
        var items = data.EnumerateArray().ToArray();
        Assert.Equal(SeedA.Length, items.Length);
        Assert.Equal(
            SeedA.Select(seed => seed.Title).OrderBy(title => title, StringComparer.Ordinal).ToArray(),
            items.Select(item => item.GetProperty("title").GetString()!)
                .OrderBy(title => title, StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(
            new[] { "CANCELLED", "COMPLETED", "IN-PROCESS", "NEEDS-ACTION" },
            items.Select(item => item.GetProperty("status").GetString()!)
                .Distinct()
                .OrderBy(status => status, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public async Task LegacyStatusesAlone_IsAlsoIgnoredWhenPagingParamsPresent()
    {
        // 带上分页参数走到分页分支后，statuses 仍是未声明参数：不筛选、不报错。
        var data = AssertPagedOk(await GetRawAsync(
            "statuses=COMPLETED&page=1&pageSize=100"));

        Assert.Equal(SeedA.Length, data.GetProperty("totalCount").GetInt32());
        Assert.Equal(
            SeedA.Select(seed => seed.Title).OrderBy(title => title, StringComparer.Ordinal).ToArray(),
            TitlesOf(data));

        // statuses 里放未知值单独出现时同样被忽略（兼容口径），不触发 2057。
        var unknownLegacy = await GetRawAsync("statuses=UNKNOWN");
        Assert.Equal(HttpStatusCode.OK, unknownLegacy.Status);
        Assert.Equal(
            SeedA.Length,
            unknownLegacy.Root.GetProperty("data").GetArrayLength());
    }

    // ------------------------------------------------------------------
    // 4. status 与 statuses 同时出现时的既有裁定：整单拒绝 400 + 2057。
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("status=NEEDS-ACTION&statuses=IN-PROCESS")]
    [InlineData("statuses=IN-PROCESS&status=NEEDS-ACTION")]
    [InlineData("status=NEEDS-ACTION&status=IN-PROCESS&statuses=COMPLETED")]
    [InlineData("status=NEEDS-ACTION&statuses=")]
    public async Task StatusAndStatusesTogether_AreRejectedAsAWhole(string query)
    {
        var result = await GetRawAsync(query);

        AssertInvalidStatusRejection(result);
    }

    // ------------------------------------------------------------------
    // 5. 故障对照：用旧故障口径（只取第一值 / 静默归零）的错误预言去断言真实
    //    REST 结果，必须失败 —— 以此证明上面各条断言不是恒真摆设。
    // ------------------------------------------------------------------

    private static bool AssertionFails(Action assertion)
    {
        try
        {
            assertion();
            return false;
        }
        catch (Exception)
        {
            // 故障对照专门捕获断言失败本身；真实结果由同组正向断言另行钉住。
            return true;
        }
    }

    [Fact]
    public async Task FaultControl_FirstValueOnlyOracleFailsUnionAssertion()
    {
        var data = AssertPagedOk(await GetRawAsync(
            "status=NEEDS-ACTION&status=IN-PROCESS&page=1&pageSize=100"));
        var realTotal = data.GetProperty("totalCount").GetInt32();

        // 故障口径：旧实现只认第一个 status → 预言 totalCount == 2。
        var faultyFirstValueTotal = SeedA.Count(seed => seed.Status == "NEEDS-ACTION");
        Assert.Equal(4, realTotal);
        Assert.True(
            AssertionFails(() => Assert.Equal(faultyFirstValueTotal, realTotal)),
            "第一值口径的错误预言必须被 union 断言拒绝，否则本专测的并集断言无效。");
    }

    [Fact]
    public async Task FaultControl_SilentZeroOracleFailsInvalidStatusAssertion()
    {
        var result = await GetRawAsync("status=NEEDS-ACTION&status=UNKNOWN");

        // 故障口径：非法值静默过滤 → 预言 HTTP 200 且 totalCount == 0。
        AssertInvalidStatusRejection(result);
        Assert.True(
            AssertionFails(() =>
            {
                Assert.Equal(HttpStatusCode.OK, result.Status);
                Assert.Equal(
                    0,
                    result.Root.GetProperty("data").GetProperty("totalCount").GetInt32());
            }),
            "静默归零的错误预言必须被整单拒绝断言拒绝，否则本专测的 400 断言无效。");
    }
}
