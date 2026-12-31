using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi.Models;
using Pim.Api.Infrastructure;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Modules;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;

namespace Pim.Api.Search;

public static partial class SearchEndpoints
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
        var group = endpoints.MapGroup("/api/v1/search").RequireAuthorization();
        group.MapGet("/", async (
            string? q,
            string? scope,
            string? match,
            string? sort,
            int? page,
            int? pageSize,
            string? noteFields,
            string? resultSetRevision,
            string? previousResultSetRevision,
            int? previousLoadedCount,
            string? refresh,
            SearchIndexCoordinator coordinator,
            ICurrentUserService user,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (user.UserId is not Guid ownerId) return Results.Unauthorized();
            if (http.Request.Query.ContainsKey("type") || http.Request.Query.ContainsKey("limit"))
                throw new DomainException(40001, "type 和 limit 已从全局搜索接口移除");

            var query = (q ?? string.Empty).Trim();
            var domains = ResolveDomains(scope);
            var selectedMatch = ParseMatch(match);
            var selectedSort = ParseSort(sort);
            var selectedPage = ParsePage(page);
            var selectedPageSize = ParsePageSize(pageSize);
            var selectedNoteFields = ParseNoteFields(noteFields);
            var refreshIndexes = ParseRefreshIndexes(refresh);
            var noteFieldSelection = FormatNoteFields(selectedNoteFields);
            if (resultSetRevision is not null && selectedPage == 1)
                throw new DomainException(40001, "第一页不能携带 resultSetRevision");
            if (selectedPage > 1 && resultSetRevision is null)
                throw SearchIndexCoordinator.ExpiredSnapshot();
            if (selectedPage > 1 &&
                (resultSetRevision!.Length != 64 || !resultSetRevision.All(Uri.IsHexDigit)))
                throw new DomainException(40001, "resultSetRevision 必须是第一页返回的 64 位十六进制值");
            if ((previousResultSetRevision is null) != (previousLoadedCount is null))
                throw new DomainException(40001, "previousResultSetRevision 和 previousLoadedCount 必须同时提供");
            if (selectedPage > 1 && previousResultSetRevision is not null)
                throw new DomainException(40001, "前一搜索快照只能用于刷新第一页");
            if (previousResultSetRevision is not null &&
                (previousResultSetRevision.Length != 64 ||
                 !previousResultSetRevision.All(Uri.IsHexDigit)))
                throw new DomainException(40001, "previousResultSetRevision 必须是 64 位十六进制值");
            if (previousLoadedCount is < 0)
                throw new DomainException(40001, "previousLoadedCount 不能小于 0");

            var terms = ValidatedTerms(query);
            if (terms.Count == 0)
            {
                return Results.Ok(ApiResponse<GlobalSearchResult>.Ok(new GlobalSearchResult(
                    Array.Empty<SearchResult>(), selectedPage, selectedPageSize,
                    0, 0, string.Empty, FormatDomains(domains),
                    FormatMatch(selectedMatch), FormatSort(selectedSort),
                    domains.Select(domain => new SearchGroup(domain, DomainLabels[domain],
                        0, Array.Empty<SearchResult>())).ToArray(),
                    DateTimeOffset.UtcNow, noteFieldSelection, RetainedThroughPage: 0)));
            }

            var correlationId = http.Items[CorrelationIdMiddleware.HeaderName]?.ToString()
                ?? http.TraceIdentifier;
            var request = new SearchExecutionRequest(
                query,
                FormatDomains(domains),
                domains,
                selectedMatch,
                selectedSort,
                selectedPage,
                selectedPageSize,
                noteFieldSelection,
                selectedNoteFields,
                resultSetRevision,
                previousResultSetRevision,
                previousLoadedCount,
                refreshIndexes);
            var result = await coordinator.SearchAsync(
                ownerId, request, http.TraceIdentifier, correlationId, ct);
            return Results.Ok(ApiResponse<GlobalSearchResult>.Ok(result));
        })
        .Produces<ApiResponse<GlobalSearchResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500)
        .WithMetadata(CreateSearchOperationMetadata());

        group.MapGet("/status", async (
            SearchIndexCoordinator coordinator,
            ICurrentUserService user,
            CancellationToken ct) =>
        {
            if (user.UserId is not Guid ownerId) return Results.Unauthorized();
            var result = await coordinator.GetStatusAsync(ownerId, ct);
            return Results.Ok(ApiResponse<SearchStatusResult>.Ok(result));
        })
        .Produces<ApiResponse<SearchStatusResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reindex", async (
            [FromBody] SearchReindexRequest request,
            SearchIndexCoordinator coordinator,
            ICurrentUserService user,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (user.UserId is not Guid ownerId) return Results.Unauthorized();
            var correlationId = http.Items[CorrelationIdMiddleware.HeaderName]?.ToString()
                ?? http.TraceIdentifier;
            var result = await coordinator.ReindexAsync(
                ownerId, request, http.TraceIdentifier, correlationId, ct);
            return Results.Ok(ApiResponse<SearchReindexResult>.Ok(result));
        })
        .Accepts<SearchReindexRequest>("application/json")
        .Produces<ApiResponse<SearchReindexResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
    }

    internal static IReadOnlyList<string> ValidatedTerms(string query)
    {
        if (query.Length > MaxQueryLength)
            throw new DomainException(40001, $"q 最多允许 {MaxQueryLength} 个字符");
        var terms = TermsPattern().Split(query)
            .Where(term => term.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length > MaxTerms)
            throw new DomainException(40001, $"q 最多允许 {MaxTerms} 个关键词");
        return terms;
    }

    internal static async Task<Guid[]> SelectAllNotesAsync(
        string? rawQuery,
        string? match,
        string? noteFields,
        SearchIndexCoordinator coordinator,
        Guid ownerId,
        string requestId,
        string correlationId,
        CancellationToken ct)
    {
        var query = rawQuery?.Trim() ?? string.Empty;
        if (ValidatedTerms(query).Count == 0)
            throw new DomainException(40001, "请先输入搜索关键词");

        var selectedFields = ParseNoteFields(noteFields);
        var formattedFields = FormatNoteFields(selectedFields);
        var first = await coordinator.SearchAsync(
            ownerId,
            new SearchExecutionRequest(
                query, "note", ["note"], ParseMatch(match), SearchSort.Relevance,
                1, MaxPageSize, formattedFields, selectedFields, null),
            requestId, correlationId, ct);
        var group = first.Groups.Single();
        if (group.Failure is not null || first.ResultSetRevision is null)
            throw new DomainException(50301, "未能取得完整搜索范围，请重试全选");

        var ids = new List<Guid>(first.TotalCount);
        AppendNoteIds(first.Items, ids);
        for (var page = 2; page <= first.TotalPages; page++)
        {
            var next = await coordinator.SearchAsync(
                ownerId,
                new SearchExecutionRequest(
                    query, "note", ["note"], ParseMatch(match), SearchSort.Relevance,
                    page, MaxPageSize, formattedFields, selectedFields, first.ResultSetRevision),
                requestId, correlationId, ct);
            if (next.Groups.Single().Failure is not null ||
                !string.Equals(next.ResultSetRevision, first.ResultSetRevision, StringComparison.Ordinal))
                throw new DomainException(50301, "搜索内容已变化，请重新执行全选");
            AppendNoteIds(next.Items, ids);
        }

        if (ids.Count != first.TotalCount)
            throw new DomainException(50301, "未能取得完整搜索范围，请重试全选");
        return ids.Distinct().ToArray();
    }

    private static void AppendNoteIds(IReadOnlyList<SearchResult> items, ICollection<Guid> ids)
    {
        foreach (var item in items)
        {
            if (!Guid.TryParse(item.Id, out var id))
                throw new DomainException(50002, "笔记搜索结果包含无效身份");
            ids.Add(id);
        }
    }

    internal static string FormatMatch(SearchMatchMode value) =>
        value == SearchMatchMode.Any ? "any" : "all";

    internal static string FormatSort(SearchSort value) => value switch
    {
        SearchSort.RecentEdited => "recent_edited",
        SearchSort.RecentCreated => "recent_created",
        _ => "relevance"
    };

    private static IReadOnlyList<string> ResolveDomains(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return AllDomains;
        var domain = value.Trim().ToLowerInvariant();
        if (domain is "note" or "task" or "event") return [domain];
        throw new DomainException(40001, "scope 只能是 all、note、task 或 event");
    }

    private static string FormatDomains(IReadOnlyList<string> domains) =>
        domains.Count == AllDomains.Length ? "all" : string.Join(',', domains);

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
        if (string.Equals(value.Trim(), "recent_edited", StringComparison.OrdinalIgnoreCase))
            return SearchSort.RecentEdited;
        if (string.Equals(value.Trim(), "recent_created", StringComparison.OrdinalIgnoreCase))
            return SearchSort.RecentCreated;
        throw new DomainException(40001, "sort 只能是 relevance、recent_edited 或 recent_created");
    }

    private static int ParsePage(int? value)
    {
        if (value is null) return 1;
        if (value < 1) throw new DomainException(40001, "page 必须大于等于 1");
        return value.Value;
    }

    private static int ParsePageSize(int? value)
    {
        if (value is null) return 20;
        if (value is < 1 or > MaxPageSize)
            throw new DomainException(40001, $"pageSize 必须在 1 到 {MaxPageSize} 之间");
        return value.Value;
    }

    private static bool ParseRefreshIndexes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(value.Trim(), "none", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new DomainException(40001, "refresh 只能是 auto 或 none");
    }

    private static IReadOnlySet<string>? ParseNoteFields(string? value)
    {
        if (value is null) return null;
        var fields = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Any(field => !AllowedNoteFields.Contains(field)))
            throw new DomainException(40001, "noteFields 包含不支持的笔记字段");
        return fields.Select(field => field.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string FormatNoteFields(IReadOnlySet<string>? fields)
    {
        if (fields is null || NoteFieldOrder.All(fields.Contains)) return "all";
        return string.Join(',', NoteFieldOrder.Where(fields.Contains));
    }

    private static OpenApiOperation CreateSearchOperationMetadata() => new()
    {
        Tags = [new OpenApiTag { Name = "Pim.Api" }],
        Parameters =
        [
            QueryParameter("q", "Search text, up to 200 characters and 10 whitespace-separated terms."),
            QueryParameter("scope", "Search scope all, note, task, or event. Files remain on the independent file search endpoint."),
            QueryParameter("match", "Match mode all or any. Defaults to all."),
            QueryParameter("sort", "Unified ordering relevance, recent_edited, or recent_created."),
            QueryParameter("page", "One-based page number. Page continuations require resultSetRevision."),
            QueryParameter("pageSize", "Unified page size from 1 to 100, default 20."),
            QueryParameter("noteFields", "Comma-separated note fields title, body, transcript, summary, overview, and tags."),
            QueryParameter("resultSetRevision", "Opaque 64-digit snapshot revision returned by page 1. The snapshot expires after 30 minutes."),
            QueryParameter("previousResultSetRevision", "Previous first-page revision used to preserve the loaded result window after content refresh."),
            QueryParameter("previousLoadedCount", "Number of results loaded from the previous revision before refresh."),
            QueryParameter("refresh", "First-page index refresh mode auto or none. Defaults to auto; none reads current indexes. Continuation pages always read the first-page content snapshot.")
        ],
        Responses = new OpenApiResponses
        {
            ["200"] = JsonResponse("Unified search results from one persisted content snapshot. A failed domain keeps its independent failure state."),
            ["400"] = JsonResponse("Invalid query, scope, match, sort, pagination, note field selection, or legacy type/limit parameter."),
            ["401"] = new OpenApiResponse { Description = "Unauthorized" },
            ["409"] = JsonResponse("Search result snapshot expired. Restart from page 1.")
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

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex TermsPattern();
}
