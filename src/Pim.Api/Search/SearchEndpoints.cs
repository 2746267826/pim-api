using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Pim.Api.Infrastructure;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Modules;
using Pim.Infrastructure.Auth;

namespace Pim.Api.Search;

public static class SearchEndpoints
{
    private const int MaxQueryLength = 200;
    private const int MaxTerms = 10;
    private const int MaxPageSize = 100;
    private static readonly string[] AllDomains = ["note", "task", "event"];
    private static readonly string[] NoteFieldOrder =
        ["title", "body", "transcript", "summary", "overview", "tags"];
    private static readonly HashSet<string> AllowedNoteFields =
        new(NoteFieldOrder, StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, string> DomainLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["note"] = "笔记",
            ["task"] = "任务",
            ["event"] = "日程"
        };

    public static void MapSearchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/search")
            .RequireAuthorization();

        group.MapGet("/", async (
            string? q,
            string? type,
            int? limit,
            string? scope,
            string? match,
            string? sort,
            int? page,
            int? pageSize,
            string? noteFields,
            string? resultSetRevision,
            IServiceScopeFactory scopeFactory,
            ICurrentUserService user,
            HttpContext http,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Pim.Api.Search");
            var requestedPage = ParsePage(page);
            var requestedPageSize = ParsePageSize(pageSize, limit);
            var requestedMatch = ParseMatch(match);
            var requestedSort = ParseSort(sort);
            var requestedNoteFields = ParseNoteFields(noteFields);
            var noteFieldSelection = FormatNoteFields(requestedNoteFields);
            var domains = ResolveDomains(scope, type,
                allowLegacyFile: string.IsNullOrWhiteSpace(scope) && !string.IsNullOrWhiteSpace(type));
            var noteSearch = domains.Count == 1 && domains[0] == "note";
            var crossDomainSearch = !noteSearch && domains.Count > 0;
            if (resultSetRevision is not null
                && (requestedPage == 1
                    || resultSetRevision.Length != 64 || !resultSetRevision.All(Uri.IsHexDigit)))
                throw new DomainException(40001, "resultSetRevision 只接受续页的 64 位十六进制结果版本");

            var trimmed = q?.Trim() ?? string.Empty;
            var terms = ValidatedTerms(trimmed);

            var generatedAt = DateTimeOffset.UtcNow;
            if (terms.Count == 0)
            {
                if (resultSetRevision is not null)
                    throw new DomainException(40001, "续页须保留原搜索关键词");
                return Results.Ok(ApiResponse<GlobalSearchResult>.Ok(new GlobalSearchResult(
                    Array.Empty<SearchResult>(),
                    requestedPage,
                    requestedPageSize,
                    0,
                    0,
                    string.Empty,
                    FormatDomains(domains),
                    FormatMatch(requestedMatch),
                    FormatSort(requestedSort),
                    domains.Select(domain => new SearchGroup(
                        domain, DomainLabels[domain], 0, Array.Empty<SearchResult>())).ToArray(),
                    generatedAt,
                    noteFieldSelection)));
            }

            var correlationId = http.Items[CorrelationIdMiddleware.HeaderName]?.ToString()
                ?? http.TraceIdentifier;
            var providerQuery = new SearchProviderQuery(
                trimmed,
                terms,
                requestedMatch,
                requestedNoteFields);

            var runs = await Task.WhenAll(domains.Select(domain =>
                RunDomainAsync(domain, scopeFactory, providerQuery,
                    correlationId, logger, ct)));

            // The endpoint owns the global order and page boundary. Providers must return
            // their complete match set; truncating per domain would drop later pages.
            var allItems = runs
                .SelectMany(run => run.Response?.Items ?? Array.Empty<SearchResult>())
                .ToList();
            var ordered = SortItems(allItems, requestedSort);
            var totalCount = runs.Sum(run => run.Response?.Total ?? 0);
            // Return the domain failure before evaluating continuity so the client can retry that page.
            string? revision = null;
            if (noteSearch && runs[0].Failure is null)
            {
                var serialized = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    user.UserId,
                    Query = trimmed,
                    Match = requestedMatch,
                    NoteFields = noteFieldSelection,
                    Sort = requestedSort,
                    PageSize = requestedPageSize,
                    TotalCount = totalCount,
                    Items = ordered,
                });
                revision = Convert.ToHexString(SHA256.HashData(serialized)).ToLowerInvariant();
                if (resultSetRevision is not null &&
                    !string.Equals(resultSetRevision, revision, StringComparison.OrdinalIgnoreCase))
                    throw new DomainException(40901, "搜索结果已更新，请从第一页重新搜索");
            }
            else if (crossDomainSearch && runs.All(run => run.Failure is null))
            {
                revision = BuildCrossDomainRevision(
                    user.UserId,
                    domains,
                    trimmed,
                    terms,
                    requestedMatch,
                    noteFieldSelection,
                    requestedSort,
                    requestedPageSize,
                    totalCount,
                    ordered,
                    runs);
                if (resultSetRevision is not null &&
                    !string.Equals(resultSetRevision, revision, StringComparison.OrdinalIgnoreCase))
                    throw new DomainException(4001, "搜索结果已更新，请从第一页重新搜索");
            }

            var totalPages = totalCount == 0
                ? 0
                : (int)Math.Ceiling(totalCount / (double)requestedPageSize);
            var offset = ((long)requestedPage - 1) * requestedPageSize;
            var pageItems = offset >= ordered.Count
                ? new List<SearchResult>()
                : ordered.Skip((int)offset).Take(requestedPageSize).ToList();
            var groups = runs.Select(run => new SearchGroup(
                run.Domain,
                DomainLabels[run.Domain],
                run.Response?.Total ?? 0,
                pageItems.Where(item => string.Equals(item.Domain, run.Domain, StringComparison.Ordinal)).ToArray(),
                run.Failure)).ToArray();

            return Results.Ok(ApiResponse<GlobalSearchResult>.Ok(new GlobalSearchResult(
                pageItems,
                requestedPage,
                requestedPageSize,
                totalCount,
                totalPages,
                trimmed,
                FormatDomains(domains),
                FormatMatch(requestedMatch),
                FormatSort(requestedSort),
                groups,
                generatedAt,
                noteFieldSelection,
                revision)));
        })
        .Produces<ApiResponse<GlobalSearchResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500)
        .WithMetadata(CreateSearchOperationMetadata());
    }

    private static async Task<DomainRun> RunDomainAsync(
        string domain,
        IServiceScopeFactory scopeFactory,
        SearchProviderQuery query,
        string correlationId,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            // Each domain gets its own DbContext/current-user scope. A single request-scoped
            // context must not be used by concurrent providers (EF Core rejects overlapping work).
            await using var scope = scopeFactory.CreateAsyncScope();
            var providers = scope.ServiceProvider.GetServices<ISearchProvider>()
                .Where(provider => string.Equals(provider.Domain, domain,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (providers.Length == 0)
                return new DomainRun(domain,
                    new SearchProviderResponse(domain, 0, Array.Empty<SearchResult>()), null);

            var responses = new List<SearchProviderResponse>(providers.Length);
            foreach (var provider in providers)
                responses.Add(await provider.SearchAsync(query, ct));
            var items = responses
                .SelectMany(response => response.Items)
                .Select(item => item with
                {
                    Domain = domain,
                    SourceState = string.IsNullOrWhiteSpace(item.SourceState)
                        ? "server"
                        : item.SourceState
                })
                .ToArray();
            return new DomainRun(domain,
                new SearchProviderResponse(domain, responses.Sum(response => response.Total), items), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DomainException error)
        {
            logger.LogWarning(error,
                "Search domain {Domain} failed with domain error {ErrorCode}; correlation {CorrelationId}",
                domain, error.ErrorCode, correlationId);
            return new DomainRun(domain, null, new SearchGroupFailure(
                error.ErrorCode.ToString(CultureInfo.InvariantCulture), error.Message, correlationId,
                error.ErrorCode >= 50000));
        }
        catch (Exception error)
        {
            logger.LogError(error,
                "Search domain {Domain} failed; correlation {CorrelationId}", domain, correlationId);
            return new DomainRun(domain, null, new SearchGroupFailure(
                "50001", "该领域搜索暂时不可用，请稍后重试", correlationId, true));
        }
    }

    private static List<SearchResult> SortItems(
        IReadOnlyList<SearchResult> items, SearchSort sort)
    {
        IOrderedEnumerable<SearchResult> ordered = sort switch
        {
            SearchSort.RecentEdited => items
                .OrderByDescending(item => item.UpdatedAt ?? item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(item => item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(item => item.Domain, StringComparer.Ordinal),
            SearchSort.RecentCreated => items
                .OrderByDescending(item => item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(item => item.UpdatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(item => item.Domain, StringComparer.Ordinal),
            _ => items
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.UpdatedAt ?? item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(item => item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(item => item.Domain, StringComparer.Ordinal)
        };

        return ordered
            .ThenBy(item => item.Type, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ThenBy(item => item.EventOccurrence?.RecurrenceId ?? string.Empty, StringComparer.Ordinal)
            .Select(item => item with { SortKey = BuildSortKey(item, sort) })
            .ToList();
    }

    private static string BuildSortKey(SearchResult item, SearchSort sort)
    {
        // e139: an unknown edit time is written as a literal `none`, never as MinValue, so the
        // key names the value that was actually compared and unknown never reads as a timestamp.
        var primary = sort switch
        {
            SearchSort.RecentEdited => string.Join('|',
                OptionTime(item.UpdatedAt ?? item.CreatedAt),
                OptionTime(item.CreatedAt)),
            SearchSort.RecentCreated => string.Join('|',
                OptionTime(item.CreatedAt),
                OptionTime(item.UpdatedAt)),
            _ => string.Join('|',
                item.Score.ToString("R", CultureInfo.InvariantCulture),
                OptionTime(item.UpdatedAt ?? item.CreatedAt),
                OptionTime(item.CreatedAt))
        };
        return string.Join('|', primary, item.Domain, item.Type, item.Id,
            item.EventOccurrence?.RecurrenceId ?? string.Empty);
    }

    private static string OptionTime(DateTimeOffset? value) =>
        value is { } stamp ? stamp.ToString("O", CultureInfo.InvariantCulture) : "none";

    private static string BuildCrossDomainRevision(
        Guid? userId,
        IReadOnlyList<string> domains,
        string query,
        IReadOnlyList<string> terms,
        SearchMatchMode match,
        string noteFields,
        SearchSort sort,
        int pageSize,
        int totalCount,
        IReadOnlyList<SearchResult> ordered,
        IReadOnlyList<DomainRun> runs)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(new
        {
            UserId = userId,
            Domains = domains,
            Scope = FormatDomains(domains),
            Query = query,
            Terms = terms,
            Match = FormatMatch(match),
            NoteFields = noteFields,
            Sort = FormatSort(sort),
            PageSize = pageSize,
            TotalCount = totalCount,
            GroupTotals = runs.Select(run => new
            {
                run.Domain,
                Total = run.Response?.Total ?? 0
            }).ToArray(),
            Items = ordered,
        });
        return Convert.ToHexString(SHA256.HashData(serialized)).ToLowerInvariant();
    }

    private static OpenApiOperation CreateSearchOperationMetadata() => new()
    {
        Tags = [new OpenApiTag { Name = "Pim.Api" }],
        Parameters =
        [
            QueryParameter("q", "搜索词，最多 200 个字符；按空白拆分为最多 10 个词。"),
            QueryParameter("type", "旧客户端领域参数；保留 task、event、calendar 和 file 的既有兼容行为。"),
            QueryParameter("limit", "旧客户端每页数量；1 到 100，超过 100 按 100 处理。"),
            QueryParameter("scope", "领域范围 all、note、task、event 或 calendar；省略时等同 all。"),
            QueryParameter("match", "匹配方式 all 或 any；省略或空值等同 all。"),
            QueryParameter("sort", "排序 relevance、recent_edited 或 recent_created。"),
            QueryParameter("page", "页码，从 1 开始。"),
            QueryParameter("pageSize", "每页数量 1 到 100，默认 20。"),
            QueryParameter("noteFields",
                "笔记字段范围 title、body、transcript、summary、overview、tags 的逗号列表；省略表示全部。"),
            QueryParameter("resultSetRevision",
                "仅 page 大于 1 时可传的结果集版本，必须为 64 位十六进制。"
                + "跨任务、日程、笔记且所有选中领域成功时，同版本续页取得同一稳定结果集；"
                + "查询条件或可见内容变化时返回 HTTP 409 / 业务码 4001。"
                + "scope=notes 的续页继续使用 HTTP 409 / 业务码 40901；page=1 不接受该参数。")
        ],
        Responses = new OpenApiResponses
        {
            ["200"] = JsonResponse(
                "搜索成功。跨任务、日程、笔记且所有选中领域成功时，resultSetRevision 绑定用户、"
                + "范围、查询、匹配、笔记字段、排序、页大小、总数和完整有序结果；同版本续页稳定且不重复。"
                + "选中领域失败时仍返回 HTTP 200 部分结果，但不返回该版本。scope=notes 的版本语义保持原行为。"),
            ["400"] = JsonResponse(
                "参数校验失败，业务码 40001；包括非法分页、排序、匹配、noteFields、scope，"
                + "以及不是 64 位十六进制的 resultSetRevision。"),
            ["401"] = new OpenApiResponse { Description = "Unauthorized" },
            ["409"] = JsonResponse(
                "续页结果集已过期：非笔记范围返回业务码 4001；scope=notes 保留业务码 40901。"
                + "两者的 HTTP 状态均为 409，客户端应清理旧窗口并从第一页重取。"),
            ["500"] = JsonResponse("Internal Server Error")
        }
    };

    private static OpenApiParameter QueryParameter(string name, string description) => new()
    {
        Name = name,
        In = ParameterLocation.Query,
        Description = description,
        Required = false
    };

    private static OpenApiResponse JsonResponse(string description) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType>
        {
            ["application/json"] = new()
        }
    };

    private static int ParsePage(int? page)
    {
        var value = page ?? 1;
        if (value < 1) throw new DomainException(40001, "page 必须大于等于 1");
        return value;
    }

    private static int ParsePageSize(int? pageSize, int? legacyLimit)
    {
        if (pageSize is { } requested)
        {
            if (requested is < 1 or > MaxPageSize)
                throw new DomainException(40001, $"pageSize/limit 必须在 1 到 {MaxPageSize} 之间");
            return requested;
        }
        if (legacyLimit is { } legacy)
        {
            if (legacy < 1)
                throw new DomainException(40001, $"pageSize/limit 必须在 1 到 {MaxPageSize} 之间");
            // The legacy endpoint capped `limit` at 100 instead of rejecting it.
            return Math.Min(legacy, MaxPageSize);
        }
        return 20;
    }

    private static SearchMatchMode ParseMatch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return SearchMatchMode.All;
        if (string.Equals(value.Trim(), "any", StringComparison.OrdinalIgnoreCase))
            return SearchMatchMode.Any;
        throw new DomainException(40001, "match 只能是 all 或 any");
    }

    private static SearchSort ParseSort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value.Trim(), "relevance", StringComparison.OrdinalIgnoreCase))
            return SearchSort.Relevance;
        if (string.Equals(value.Trim(), "recent_edited", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value.Trim(), "recent", StringComparison.OrdinalIgnoreCase))
            return SearchSort.RecentEdited;
        if (string.Equals(value.Trim(), "recent_created", StringComparison.OrdinalIgnoreCase))
            return SearchSort.RecentCreated;
        throw new DomainException(40001, "sort 只能是 relevance、recent_edited 或 recent_created");
    }

    private static IReadOnlySet<string>? ParseNoteFields(string? value)
    {
        // Omitted means the confirmed six classes plus the two legacy derived sources.
        // An explicit empty value is a real empty scope: it must not fall back to all.
        if (value is null) return null;
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in value.Split(',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!AllowedNoteFields.Contains(token))
                throw new DomainException(40001,
                    "noteFields 只能是 title、body、transcript、summary、overview、tags 的逗号列表");
            selected.Add(token.ToLowerInvariant());
        }
        return selected;
    }

    private static IReadOnlyList<string> ResolveDomains(string? scope, string? legacyType,
        bool allowLegacyFile)
    {
        var raw = string.IsNullOrWhiteSpace(scope) ? legacyType : scope;
        if (string.IsNullOrWhiteSpace(raw)) return AllDomains;

        var selected = new HashSet<string>(StringComparer.Ordinal);
        var ignoredLegacyFile = false;
        var selectAll = false;
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "all":
                    selectAll = true;
                    break;
                case "note":
                case "notes":
                    selected.Add("note");
                    break;
                case "task":
                case "tasks":
                    selected.Add("task");
                    break;
                case "event":
                case "events":
                    selected.Add("event");
                    break;
                case "calendar":
                    selected.Add("task");
                    selected.Add("event");
                    break;
                case "file":
                case "files":
                    if (!allowLegacyFile)
                    {
                        throw new DomainException(40001,
                            "scope/type 只能是 all、note、task、event 或 calendar");
                    }
                    // Files keep their independent /api/v1/files/search endpoint. The former
                    // global endpoint accepted `type=file` but had no provider for it; keep that
                    // legacy call successful (and empty) instead of turning it into a 400.
                    ignoredLegacyFile = true;
                    break;
                default:
                    throw new DomainException(40001,
                        "scope/type 只能是 all、note、task、event 或 calendar");
            }
        }

        if (selectAll) return AllDomains;
        if (selected.Count == 0 && !ignoredLegacyFile)
            throw new DomainException(40001,
                "scope/type 只能是 all、note、task、event 或 calendar");
        return AllDomains.Where(selected.Contains).ToArray();
    }

    private static IReadOnlyList<string> ValidatedTerms(string query)
    {
        if (query.Length > MaxQueryLength)
            throw new DomainException(40001, $"搜索关键词最多 {MaxQueryLength} 个字符");
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(term => term.Trim())
            .Where(term => term.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length > MaxTerms)
            throw new DomainException(40001, $"搜索关键词最多 {MaxTerms} 个词");
        return terms;
    }

    internal static async Task<Guid[]> SelectAllNotesAsync(string? q, string? match, string? noteFields,
        IServiceScopeFactory scopeFactory, HttpContext http, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        var trimmed = q?.Trim() ?? string.Empty;
        var terms = ValidatedTerms(trimmed);
        if (terms.Count == 0) throw new DomainException(40001, "请先输入搜索关键词");
        var query = new SearchProviderQuery(trimmed, terms, ParseMatch(match), ParseNoteFields(noteFields));
        var correlation = http.Items[CorrelationIdMiddleware.HeaderName]?.ToString() ?? http.TraceIdentifier;
        var run = await RunDomainAsync("note", scopeFactory, query, correlation,
            loggerFactory.CreateLogger("Pim.Api.Search"), ct);
        if (run.Response is null || run.Response.Items.Count != run.Response.Total)
            throw new DomainException(50301, "未能取得完整搜索范围，请重试全选");
        return run.Response.Items.Select(item => Guid.Parse(item.Id)).Distinct().ToArray();
    }

    private static string FormatDomains(IReadOnlyList<string> domains)
        => domains.Count == AllDomains.Length ? "all" : string.Join(',', domains);

    private static string FormatMatch(SearchMatchMode match)
        => match == SearchMatchMode.Any ? "any" : "all";

    private static string FormatSort(SearchSort sort) => sort switch
    {
        SearchSort.RecentEdited => "recent_edited",
        SearchSort.RecentCreated => "recent_created",
        _ => "relevance"
    };

    private static string FormatNoteFields(IReadOnlySet<string>? fields)
    {
        if (fields is null) return "all";
        if (fields.Count == 0) return string.Empty;
        return string.Join(',', NoteFieldOrder.Where(fields.Contains));
    }

    private sealed record DomainRun(
        string Domain,
        SearchProviderResponse? Response,
        SearchGroupFailure? Failure);
}
