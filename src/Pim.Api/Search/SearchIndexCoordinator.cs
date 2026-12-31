using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Exceptions;
using Pim.Core.Modules;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Api.Search;

internal sealed record SearchExecutionRequest(
    string Query,
    string Scope,
    IReadOnlyList<string> Domains,
    SearchMatchMode Match,
    SearchSort Sort,
    int Page,
    int PageSize,
    string NoteFields,
    IReadOnlySet<string>? SelectedNoteFields,
    string? ResultSetRevision,
    string? PreviousResultSetRevision = null,
    int? PreviousLoadedCount = null,
    bool RefreshIndexes = true);

internal sealed class SearchIndexCoordinator(
    IServiceScopeFactory scopeFactory,
    ILogger<SearchIndexCoordinator> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] AllDomains = ["note", "task", "event"];
    private static readonly IReadOnlyDictionary<string, string> DomainLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["note"] = "笔记",
            ["task"] = "任务",
            ["event"] = "日程"
        };

    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan StaleRunLifetime = TimeSpan.FromMinutes(30);

    internal async Task<GlobalSearchResult> SearchAsync(
        Guid ownerId,
        SearchExecutionRequest request,
        string requestId,
        string correlationId,
        CancellationToken ct)
    {
        var requestHash = RequestHash(ownerId, request);
        if (request.Page > 1)
        {
            var existing = await FindSnapshotAsync(ownerId, request, requestHash, ct);
            return await ReadSnapshotPageAsync(
                ownerId, request, requestHash, existing.Revision, correlationId, ct);
        }

        var refreshes = request.RefreshIndexes
            ? await Task.WhenAll(request.Domains.Select(domain =>
                ReindexDomainAsync(ownerId, domain, "incremental", requestId, correlationId, ct)))
            : Array.Empty<SearchReindexDomainResult>();
        var runs = await ReadDomainsFromSnapshotAsync(
            ownerId, request, refreshes, requestId, correlationId, ct);
        var items = SearchIndexQueryEngine.Sort(
            runs.SelectMany(run => run.Items).ToArray(), request.Sort);
        var totalCount = runs.Sum(run => run.TotalCount);
        var generatedAt = DateTimeOffset.UtcNow;
        var domains = runs.Select(run => new SearchSnapshotDomain(
            run.Domain,
            run.TotalCount,
            run.Failure,
            run.SearchIndexId,
            run.ContentRevision)).ToArray();
        var payload = new SearchSnapshotPayload(
            requestHash, totalCount, items, domains, generatedAt);
        var revision = SnapshotRevision(ownerId, requestHash, domains);
        var retainedThroughPage = await RetainedThroughPageAsync(
            ownerId, request, requestHash, payload, ct);

        await SaveSnapshotAsync(ownerId, revision, payload, generatedAt, ct);
        return BuildPage(payload, request, revision, retainedThroughPage: retainedThroughPage);
    }

    internal async Task<SearchStatusResult> GetStatusAsync(Guid ownerId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var states = await db.SearchIndexStates.AsNoTracking()
            .Where(state => state.OwnerId == ownerId)
            .ToDictionaryAsync(state => state.Domain, StringComparer.Ordinal, ct);
        var statuses = AllDomains.Select(domain => states.TryGetValue(domain, out var state)
            ? ToStatus(state)
            : new SearchIndexStatus(domain, "uninitialized", false, null, null,
                null, 0, null, null, null, null, null, null, null, 0))
            .ToArray();
        return new SearchStatusResult("search-index", statuses, DateTimeOffset.UtcNow);
    }

    internal async Task<SearchReindexResult> ReindexAsync(
        Guid ownerId,
        SearchReindexRequest request,
        string requestId,
        string correlationId,
        CancellationToken ct)
    {
        var domain = NormalizeDomain(request.Domain);
        var mode = NormalizeMode(request.Mode);
        var result = await ReindexDomainAsync(
            ownerId, domain, mode, requestId, correlationId, ct);
        return new SearchReindexResult([result], result.CompletedAt);
    }

    private async Task<IReadOnlyList<DomainSearchRun>> ReadDomainsFromSnapshotAsync(
        Guid ownerId,
        SearchExecutionRequest request,
        IReadOnlyList<SearchReindexDomainResult> refreshes,
        string requestId,
        string correlationId,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await ExecuteInTransactionAsync(db, IsolationLevel.RepeatableRead, async () =>
        {
            var states = await db.SearchIndexStates.AsNoTracking()
                .Where(state => state.OwnerId == ownerId && request.Domains.Contains(state.Domain))
                .ToDictionaryAsync(state => state.Domain, StringComparer.Ordinal, ct);
            var activeIndexes = states.Values
                .Where(state => state.ActiveSearchIndexId is not null)
                .Select(state => state.ActiveSearchIndexId!.Value)
                .ToHashSet();
            var rows = activeIndexes.Count == 0
                ? new List<SearchIndexDocumentEntity>()
                : await db.SearchIndexDocuments.AsNoTracking()
                    .Where(document => document.OwnerId == ownerId &&
                        request.Domains.Contains(document.Domain) &&
                        activeIndexes.Contains(document.SearchIndexId))
                    .OrderBy(document => document.Domain)
                    .ThenBy(document => document.DocumentId)
                    .ToListAsync(ct);
            var refreshByDomain = refreshes.ToDictionary(
                refresh => refresh.Domain, StringComparer.Ordinal);
            var terms = SearchEndpoints.ValidatedTerms(request.Query);
            var runs = new List<DomainSearchRun>(request.Domains.Count);

            foreach (var domain in request.Domains)
            {
                states.TryGetValue(domain, out var state);
                var failure = refreshByDomain.TryGetValue(domain, out var refresh)
                    ? FailureFor(refresh, state, correlationId)
                    : FailureFromState(state, correlationId);
                var activeSearchIndexId = state?.ActiveSearchIndexId;
                if (activeSearchIndexId is null)
                {
                    runs.Add(new DomainSearchRun(
                        domain, [], 0, failure, null, state?.ContentRevision ?? 0));
                    continue;
                }

                try
                {
                    var documents = rows
                        .Where(row => row.Domain == domain &&
                            row.SearchIndexId == activeSearchIndexId.Value)
                        .Select(row => JsonSerializer.Deserialize<SearchIndexDocument>(row.PayloadJson, Json)
                            ?? throw new JsonException("Search index document is empty"))
                        .ToArray();
                    var items = SearchIndexQueryEngine.Search(
                        documents, terms, request.Match,
                        string.Equals(domain, "note", StringComparison.Ordinal)
                            ? request.SelectedNoteFields
                            : null);
                    runs.Add(new DomainSearchRun(
                        domain, items, items.Count, failure, activeSearchIndexId, state!.ContentRevision));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    logger.LogError(
                        "Search domain index read failed with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}; errorType {errorType}",
                        activeSearchIndexId, domain, refresh?.Mode ?? "read", refresh?.Attempt ?? 0, requestId, correlationId,
                        "50001", "该领域搜索暂时不可用，请稍后重试",
                        refresh?.StartedAt ?? DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow, 0, error.GetType().Name);
                    runs.Add(new DomainSearchRun(
                        domain, [], 0, new SearchGroupFailure(
                            "50001", "该领域搜索暂时不可用，请稍后重试", correlationId, true),
                        activeSearchIndexId, state!.ContentRevision));
                }
            }

            return runs;
        }, ct);
    }

    private async Task<SearchReindexDomainResult> ReindexDomainAsync(
        Guid ownerId,
        string domain,
        string mode,
        string requestId,
        string correlationId,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        Guid? searchIndexId = null;
        var attempt = 0;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<PimDbContext>();
            var state = await db.SearchIndexStates.SingleOrDefaultAsync(
                item => item.OwnerId == ownerId && item.Domain == domain, ct) ??
                new SearchIndexStateEntity { OwnerId = ownerId, Domain = domain };
            if (db.Entry(state).State == EntityState.Detached)
                db.SearchIndexStates.Add(state);

            if (state.RunningSearchIndexId is not null &&
                state.StartedAt > DateTimeOffset.UtcNow - StaleRunLifetime)
            {
                LogReindexOutcome(
                    LogLevel.Information, "Search index reindex skipped",
                    state.RunningSearchIndexId, domain, mode, state.Attempt, requestId,
                    correlationId, "40902", "该领域已有索引刷新正在进行", startedAt, 0);
                return BusyResult(domain, mode, state, requestId, correlationId, startedAt);
            }

            searchIndexId = mode == "incremental" && state.ActiveSearchIndexId is not null
                ? state.ActiveSearchIndexId.Value
                : Guid.NewGuid();
            state.RunningSearchIndexId = searchIndexId;
            state.Mode = mode;
            state.Attempt++;
            state.RequestId = requestId;
            state.CorrelationId = correlationId;
            state.StartedAt = startedAt;
            state.ErrorCode = null;
            state.ErrorMessage = null;
            state.AffectedCount = 0;
            state.Revision++;
            attempt = state.Attempt;

            var run = new SearchIndexRunEntity
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                Domain = domain,
                SearchIndexId = searchIndexId.Value,
                Mode = mode,
                Attempt = attempt,
                RequestId = requestId,
                CorrelationId = correlationId,
                StartedAt = startedAt
            };
            db.SearchIndexRuns.Add(run);

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                var latest = await ReadStateAsync(ownerId, domain, CancellationToken.None);
                if (latest is null) throw;
                LogReindexOutcome(
                    LogLevel.Information, "Search index reindex claim resolved concurrently",
                    latest.RunningSearchIndexId ?? latest.ActiveSearchIndexId, domain, mode,
                    latest.Attempt, requestId, correlationId,
                    latest.RunningSearchIndexId is null ? null : "40902",
                    latest.RunningSearchIndexId is null ? null : "该领域已有索引刷新正在进行",
                    startedAt, 0);
                return latest.RunningSearchIndexId is not null
                    ? BusyResult(domain, mode, latest, requestId, correlationId, startedAt)
                    : CompletedElsewhereResult(domain, mode, latest, requestId, correlationId, startedAt);
            }
            catch (DbUpdateException error)
            {
                var latest = await ReadStateAsync(ownerId, domain, CancellationToken.None);
                if (latest is null) throw;
                LogReindexOutcome(
                    LogLevel.Warning, "Search index reindex claim conflicted",
                    latest.RunningSearchIndexId ?? latest.ActiveSearchIndexId, domain, mode,
                    latest.Attempt, requestId, correlationId,
                    latest.RunningSearchIndexId is null ? null : "40902",
                    latest.RunningSearchIndexId is null ? null : "该领域已有索引刷新正在进行",
                    startedAt, 0);
                logger.LogWarning(error, "Search index reindex claim conflict details");
                return latest.RunningSearchIndexId is not null
                    ? BusyResult(domain, mode, latest, requestId, correlationId, startedAt)
                    : CompletedElsewhereResult(domain, mode, latest, requestId, correlationId, startedAt);
            }

            var claimedSearchIndexId = searchIndexId.Value;
            logger.LogInformation(
                "Search index reindex started with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}",
                claimedSearchIndexId, domain, mode, attempt, requestId, correlationId,
                null, null, startedAt, null, 0);

            try
            {
                var provider = services.GetServices<ISearchIndexProvider>()
                    .SingleOrDefault(item => string.Equals(item.Domain, domain,
                        StringComparison.OrdinalIgnoreCase));
                if (provider is null)
                    throw new DomainException(40401, "该领域没有注册搜索索引提供方");

                var documents = await provider.BuildIndexAsync(ownerId, ct);
                ValidateDocuments(domain, documents);

                var write = await ExecuteInTransactionAsync(db, isolationLevel: null, async () =>
                {
                    db.ChangeTracker.Clear();
                    var currentState = await db.SearchIndexStates.SingleOrDefaultAsync(
                        item => item.OwnerId == ownerId && item.Domain == domain, ct);
                    var currentRun = await db.SearchIndexRuns.SingleOrDefaultAsync(
                        item => item.OwnerId == ownerId && item.Domain == domain &&
                            item.Id == run.Id, ct);
                    if (currentState?.ActiveSearchIndexId == claimedSearchIndexId &&
                        currentRun?.CompletedAt is not null)
                    {
                        return (Completed: true,
                            Result: CompletedElsewhereResult(domain, mode, currentState,
                                requestId, correlationId, startedAt));
                    }
                    if (currentRun is null || !OwnsRun(currentState, claimedSearchIndexId,
                            mode, attempt, requestId, correlationId))
                    {
                        return (Completed: false,
                            Result: BusyResult(domain, mode, currentState, requestId,
                                correlationId, startedAt));
                    }
                    var ownedState = currentState!;

                    var affectedCount = mode == "full"
                        ? await WriteFullIndexAsync(
                            db, ownerId, domain, claimedSearchIndexId, documents, ct)
                        : await ApplyIncrementalIndexAsync(
                            db, ownerId, domain, ownedState, claimedSearchIndexId, documents, ct);

                    var contentChanged = mode == "full" ||
                        ownedState.ActiveSearchIndexId is null || affectedCount > 0;
                    if (mode == "full")
                    {
                        var previous = await db.SearchIndexDocuments.Where(document =>
                                document.OwnerId == ownerId && document.Domain == domain &&
                                document.SearchIndexId != claimedSearchIndexId)
                            .ToListAsync(ct);
                        db.SearchIndexDocuments.RemoveRange(previous);
                    }
                    if (contentChanged) ownedState.ContentRevision++;

                    var completedAt = DateTimeOffset.UtcNow;
                    ownedState.ActiveSearchIndexId = claimedSearchIndexId;
                    ownedState.RunningSearchIndexId = null;
                    ownedState.LastSucceededAt = completedAt;
                    ownedState.ErrorCode = null;
                    ownedState.ErrorMessage = null;
                    ownedState.AffectedCount = affectedCount;
                    ownedState.Revision++;
                    currentRun.CompletedAt = completedAt;
                    currentRun.AffectedCount = affectedCount;
                    await db.SaveChangesAsync(ct);
                    return (Completed: true,
                        Result: new SearchReindexDomainResult(
                            domain, mode, true, claimedSearchIndexId, attempt, affectedCount,
                            null, null, requestId, correlationId, startedAt, completedAt));
                }, ct);

                if (!write.Completed)
                {
                    await MarkRunSupersededAsync(
                        ownerId, domain, run.Id, claimedSearchIndexId, mode, attempt,
                        requestId, correlationId, startedAt);
                    return write.Result;
                }
                logger.LogInformation(
                    "Search index reindex completed with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}",
                    claimedSearchIndexId, domain, mode, attempt, requestId, correlationId,
                    null, null, startedAt, write.Result.CompletedAt, write.Result.AffectedCount);
                return write.Result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await RecordFailureAsync(ownerId, domain, claimedSearchIndexId, run.Id, mode,
                    attempt, requestId, correlationId, startedAt,
                    "49900", "搜索索引刷新已取消，请重试");
                LogReindexOutcome(
                    LogLevel.Warning, "Search index reindex cancelled",
                    claimedSearchIndexId, domain, mode, attempt, requestId, correlationId,
                    "49900", "搜索索引刷新已取消，请重试", startedAt, 0);
                throw;
            }
            catch (DbUpdateConcurrencyException)
            {
                var latest = await ReadStateAsync(ownerId, domain, CancellationToken.None);
                await MarkRunSupersededAsync(
                    ownerId, domain, run.Id, claimedSearchIndexId, mode, attempt,
                    requestId, correlationId, startedAt);
                if (latest?.RunningSearchIndexId is not null)
                    return BusyResult(domain, mode, latest, requestId, correlationId, startedAt);
                if (latest?.ActiveSearchIndexId is not null)
                    return CompletedElsewhereResult(
                        domain, mode, latest, requestId, correlationId, startedAt);
                return FailedResult(domain, mode, claimedSearchIndexId, attempt, requestId,
                    correlationId, startedAt, "40903", "索引状态已变化，请重试");
            }
            catch (Exception error)
            {
                var code = error is DomainException domainError
                    ? domainError.ErrorCode.ToString(CultureInfo.InvariantCulture)
                    : "50001";
                var message = error is DomainException safeError
                    ? safeError.Message
                    : "搜索索引刷新失败，请稍后重试";
                await RecordFailureAsync(ownerId, domain, claimedSearchIndexId, run.Id, mode,
                    attempt, requestId, correlationId, startedAt, code, message);
                logger.LogError(
                    "Search index reindex failed with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}; errorType {errorType}",
                    claimedSearchIndexId, domain, mode, attempt, requestId, correlationId, code,
                    message, startedAt, DateTimeOffset.UtcNow, 0, error.GetType().Name);
                return new SearchReindexDomainResult(
                    domain, mode, false, claimedSearchIndexId, attempt, 0,
                    code, message, requestId, correlationId, startedAt, DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DbUpdateConcurrencyException)
        {
            var latest = await ReadStateAsync(ownerId, domain, CancellationToken.None);
            var concurrentFailureCode = latest?.RunningSearchIndexId is not null
                ? "40902"
                : latest?.ActiveSearchIndexId is not null ? null : "40903";
            var concurrentFailureMessage = concurrentFailureCode switch
            {
                "40902" => "该领域已有索引刷新正在进行",
                "40903" => "索引状态已变化，请重试",
                _ => null
            };
            LogReindexOutcome(
                LogLevel.Information, "Search index reindex claim resolved concurrently",
                latest?.RunningSearchIndexId ?? latest?.ActiveSearchIndexId, domain, mode,
                latest?.Attempt ?? attempt, requestId, correlationId,
                concurrentFailureCode, concurrentFailureMessage,
                startedAt, 0);
            return latest?.RunningSearchIndexId is not null
                ? BusyResult(domain, mode, latest, requestId, correlationId, startedAt)
                : FailedResult(domain, mode, searchIndexId, attempt, requestId, correlationId,
                    startedAt, "40903", "索引状态已变化，请重试");
        }
        catch (Exception error)
        {
            var code = error is DomainException domainError
                ? domainError.ErrorCode.ToString(CultureInfo.InvariantCulture)
                : "50001";
            var message = error is DomainException safeError
                ? safeError.Message
                : "搜索索引刷新失败，请稍后重试";
            logger.LogError(
                "Search index reindex claim failed with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}; errorType {errorType}",
                searchIndexId, domain, mode, attempt, requestId, correlationId, code, message,
                startedAt, DateTimeOffset.UtcNow, 0, error.GetType().Name);
            return FailedResult(domain, mode, searchIndexId, attempt, requestId, correlationId,
                startedAt, code, message);
        }
    }

    private static async Task<int> WriteFullIndexAsync(
        PimDbContext db,
        Guid ownerId,
        string domain,
        Guid searchIndexId,
        IReadOnlyList<SearchIndexDocument> documents,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        db.SearchIndexDocuments.AddRange(documents.Select(document => new SearchIndexDocumentEntity
        {
            OwnerId = ownerId,
            Domain = domain,
            SearchIndexId = searchIndexId,
            DocumentId = document.DocumentId,
            PayloadJson = SerializeDocument(document),
            ContentHash = DocumentHash(document),
            IndexedAt = now
        }));
        await db.SaveChangesAsync(ct);
        return documents.Count;
    }

    private static async Task<int> ApplyIncrementalIndexAsync(
        PimDbContext db,
        Guid ownerId,
        string domain,
        SearchIndexStateEntity state,
        Guid searchIndexId,
        IReadOnlyList<SearchIndexDocument> documents,
        CancellationToken ct)
    {
        if (state.ActiveSearchIndexId is null)
            return await WriteFullIndexAsync(db, ownerId, domain, searchIndexId, documents, ct);

        var existing = await db.SearchIndexDocuments
            .Where(document => document.OwnerId == ownerId && document.Domain == domain &&
                document.SearchIndexId == searchIndexId)
            .ToDictionaryAsync(document => document.DocumentId, StringComparer.Ordinal, ct);
        var current = documents.ToDictionary(document => document.DocumentId, StringComparer.Ordinal);
        var affected = 0;

        foreach (var stale in existing.Values.Where(row => !current.ContainsKey(row.DocumentId)).ToArray())
        {
            db.SearchIndexDocuments.Remove(stale);
            affected++;
        }
        foreach (var document in current.Values)
        {
            var payload = SerializeDocument(document);
            var contentHash = DocumentHash(document);
            if (existing.TryGetValue(document.DocumentId, out var row))
            {
                if (string.Equals(row.ContentHash, contentHash, StringComparison.Ordinal)) continue;
                row.PayloadJson = payload;
                row.ContentHash = contentHash;
                row.IndexedAt = DateTimeOffset.UtcNow;
                affected++;
            }
            else
            {
                db.SearchIndexDocuments.Add(new SearchIndexDocumentEntity
                {
                    OwnerId = ownerId,
                    Domain = domain,
                    SearchIndexId = searchIndexId,
                    DocumentId = document.DocumentId,
                    PayloadJson = payload,
                    ContentHash = contentHash,
                    IndexedAt = DateTimeOffset.UtcNow
                });
                affected++;
            }
        }
        await db.SaveChangesAsync(ct);
        return affected;
    }

    private async Task RecordFailureAsync(
        Guid ownerId,
        string domain,
        Guid searchIndexId,
        Guid runId,
        string mode,
        int attempt,
        string requestId,
        string correlationId,
        DateTimeOffset startedAt,
        string errorCode,
        string message)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var state = await db.SearchIndexStates.SingleOrDefaultAsync(
                item => item.OwnerId == ownerId && item.Domain == domain);
            var run = await db.SearchIndexRuns.SingleOrDefaultAsync(
                item => item.OwnerId == ownerId && item.Domain == domain && item.Id == runId);
            var completedAt = DateTimeOffset.UtcNow;
            if (state is not null && OwnsRun(
                    state, searchIndexId, mode, attempt, requestId, correlationId))
            {
                state.RunningSearchIndexId = null;
                state.LastFailedAt = completedAt;
                state.ErrorCode = errorCode;
                state.ErrorMessage = message;
                state.AffectedCount = 0;
                state.Revision++;
            }
            if (run is not null)
            {
                run.ErrorCode = errorCode;
                run.ErrorMessage = message;
                run.CompletedAt = completedAt;
                run.AffectedCount = 0;
            }
            if (mode == "full" && state?.ActiveSearchIndexId != searchIndexId)
            {
                var staged = await db.SearchIndexDocuments.Where(document =>
                        document.OwnerId == ownerId && document.Domain == domain &&
                        document.SearchIndexId == searchIndexId)
                    .ToListAsync();
                db.SearchIndexDocuments.RemoveRange(staged);
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogError(
                "Search index failure could not be persisted with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}; errorType {errorType}",
                searchIndexId, domain, mode, attempt, requestId, correlationId, errorCode,
                message, startedAt, DateTimeOffset.UtcNow, 0, error.GetType().Name);
        }
    }

    private async Task MarkRunSupersededAsync(
        Guid ownerId,
        string domain,
        Guid runId,
        Guid searchIndexId,
        string mode,
        int attempt,
        string requestId,
        string correlationId,
        DateTimeOffset startedAt)
    {
        var completedAt = DateTimeOffset.UtcNow;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var run = await db.SearchIndexRuns.SingleOrDefaultAsync(
                item => item.OwnerId == ownerId && item.Domain == domain && item.Id == runId);
            if (run is null) return;
            run.ErrorCode = "40902";
            run.ErrorMessage = "索引刷新已被较新的运行取代";
            run.CompletedAt = completedAt;
            run.AffectedCount = 0;
            await db.SaveChangesAsync();
        }
        catch (Exception error)
        {
            logger.LogError(
                "Superseded search index run could not be recorded with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}; errorType {errorType}",
                searchIndexId, domain, mode, attempt, requestId, correlationId, "40902",
                "索引刷新已被较新的运行取代", startedAt, completedAt, 0, error.GetType().Name);
        }
        logger.LogWarning(
            "Search index run was superseded with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}",
            searchIndexId, domain, mode, attempt, requestId, correlationId, "40902",
            "索引刷新已被较新的运行取代", startedAt, completedAt, 0);
    }

    private static bool OwnsRun(
        SearchIndexStateEntity? state,
        Guid searchIndexId,
        string mode,
        int attempt,
        string requestId,
        string correlationId) =>
        state is not null &&
        state.RunningSearchIndexId == searchIndexId &&
        string.Equals(state.Mode, mode, StringComparison.Ordinal) &&
        state.Attempt == attempt &&
        string.Equals(state.RequestId, requestId, StringComparison.Ordinal) &&
        string.Equals(state.CorrelationId, correlationId, StringComparison.Ordinal);

    private void LogReindexOutcome(
        LogLevel level,
        string eventName,
        Guid? searchIndexId,
        string domain,
        string mode,
        int attempt,
        string requestId,
        string correlationId,
        string? errorCode,
        string? errorMessage,
        DateTimeOffset startedAt,
        int affectedCount)
    {
        logger.Log(level,
            "{eventName} with searchIndexId {searchIndexId}; domain {domain}; mode {mode}; attempt {attempt}; requestId {requestId}; correlationId {correlationId}; errorCode {errorCode}; errorMessage {errorMessage}; startedAt {startedAt}; completedAt {completedAt}; affectedCount {affectedCount}",
            eventName, searchIndexId, domain, mode, attempt, requestId, correlationId,
            errorCode, errorMessage, startedAt, DateTimeOffset.UtcNow, affectedCount);
    }

    private static SearchReindexDomainResult CompletedElsewhereResult(
        string domain,
        string mode,
        SearchIndexStateEntity state,
        string requestId,
        string correlationId,
        DateTimeOffset startedAt)
    {
        var completedAt = DateTimeOffset.UtcNow;
        return new SearchReindexDomainResult(
            domain, mode, state.ActiveSearchIndexId is not null, state.ActiveSearchIndexId,
            state.Attempt, 0, state.ActiveSearchIndexId is null ? "40902" : null,
            state.ActiveSearchIndexId is null ? "该领域当前没有可用索引，请重试" : null,
            requestId, correlationId, startedAt, completedAt);
    }

    private static SearchReindexDomainResult FailedResult(
        string domain,
        string mode,
        Guid? searchIndexId,
        int attempt,
        string requestId,
        string correlationId,
        DateTimeOffset startedAt,
        string errorCode,
        string message) =>
        new(domain, mode, false, searchIndexId, attempt, 0, errorCode, message,
            requestId, correlationId, startedAt, DateTimeOffset.UtcNow);

    private async Task<SearchIndexStateEntity?> ReadStateAsync(
        Guid ownerId, string domain, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await db.SearchIndexStates.AsNoTracking().SingleOrDefaultAsync(
            state => state.OwnerId == ownerId && state.Domain == domain, ct);
    }

    private async Task<SearchResultSnapshotEntity> FindSnapshotAsync(
        Guid ownerId,
        SearchExecutionRequest request,
        string requestHash,
        CancellationToken ct)
    {
        if (request.ResultSetRevision is null)
            throw ExpiredSnapshot();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var snapshot = await db.SearchResultSnapshots.AsNoTracking().SingleOrDefaultAsync(
            row => row.OwnerId == ownerId && row.Revision == request.ResultSetRevision &&
                   row.ExpiresAt > DateTimeOffset.UtcNow, ct);
        if (snapshot is null) throw ExpiredSnapshot();
        if (!string.Equals(snapshot.RequestHash, requestHash, StringComparison.Ordinal))
            throw SnapshotConflict();
        return snapshot;
    }

    private async Task<int> RetainedThroughPageAsync(
        Guid ownerId,
        SearchExecutionRequest request,
        string requestHash,
        SearchSnapshotPayload current,
        CancellationToken ct)
    {
        if (current.TotalCount == 0) return 0;
        var pageSize = request.PageSize;
        var totalPages = (int)Math.Ceiling(current.TotalCount / (double)pageSize);
        var retainedThroughPage = Math.Clamp(
            (int)Math.Ceiling((request.PreviousLoadedCount ?? pageSize) / (double)pageSize),
            1, totalPages);
        if (request.PreviousResultSetRevision is null) return retainedThroughPage;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var previous = await db.SearchResultSnapshots.AsNoTracking().SingleOrDefaultAsync(
            row => row.OwnerId == ownerId &&
                   row.Revision == request.PreviousResultSetRevision &&
                   row.ExpiresAt > DateTimeOffset.UtcNow, ct);
        if (previous is null) return retainedThroughPage;
        if (!string.Equals(previous.RequestHash, requestHash, StringComparison.Ordinal))
            throw SnapshotConflict();

        var priorPayload = JsonSerializer.Deserialize<SearchSnapshotPayload>(previous.PayloadJson, Json);
        if (priorPayload is null) return retainedThroughPage;
        var previouslyLoadedCount = Math.Min(
            priorPayload.Items.Count, request.PreviousLoadedCount!.Value);
        if (previouslyLoadedCount == 0) return retainedThroughPage;

        var currentPositions = current.Items
            .Select((item, index) => (Identity: ResultIdentity(item), Page: index / pageSize + 1))
            .ToDictionary(item => item.Identity, item => item.Page, StringComparer.Ordinal);
        for (var index = 0; index < previouslyLoadedCount; index++)
        {
            if (currentPositions.TryGetValue(ResultIdentity(priorPayload.Items[index]), out var page))
                retainedThroughPage = Math.Max(retainedThroughPage, page);
        }
        return Math.Min(retainedThroughPage, totalPages);
    }

    private static string ResultIdentity(SearchResult item) => string.Join(
        '|', item.Domain, item.Type, item.Id, item.EventOccurrence?.RecurrenceId ?? string.Empty);

    private async Task<GlobalSearchResult> ReadSnapshotPageAsync(
        Guid ownerId,
        SearchExecutionRequest request,
        string requestHash,
        string revision,
        string correlationId,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await ExecuteInTransactionAsync(db, IsolationLevel.RepeatableRead, async () =>
        {
            var snapshot = await db.SearchResultSnapshots.AsNoTracking().SingleOrDefaultAsync(
                row => row.OwnerId == ownerId && row.Revision == revision &&
                       row.ExpiresAt > DateTimeOffset.UtcNow, ct);
            if (snapshot is null) throw ExpiredSnapshot();
            if (!string.Equals(snapshot.RequestHash, requestHash, StringComparison.Ordinal))
                throw SnapshotConflict();
            var payload = JsonSerializer.Deserialize<SearchSnapshotPayload>(snapshot.PayloadJson, Json);
            if (payload is null) throw ExpiredSnapshot();

            var states = await db.SearchIndexStates.AsNoTracking()
                .Where(state => state.OwnerId == ownerId && request.Domains.Contains(state.Domain))
                .ToDictionaryAsync(state => state.Domain, StringComparer.Ordinal, ct);
            foreach (var domain in request.Domains)
            {
                var stored = payload.Domains.SingleOrDefault(item => item.Domain == domain);
                states.TryGetValue(domain, out var current);
                if (stored is null || stored.SearchIndexId != current?.ActiveSearchIndexId ||
                    stored.ContentRevision != (current?.ContentRevision ?? 0))
                    throw ExpiredSnapshot();
            }

            var failures = request.Domains.ToDictionary(
                domain => domain,
                domain => FailureFromState(
                    states.GetValueOrDefault(domain), correlationId),
                StringComparer.Ordinal);
            return BuildPage(payload, request, snapshot.Revision, failures);
        }, ct);
    }

    private static async Task<T> ExecuteInTransactionAsync<T>(
        PimDbContext db,
        IsolationLevel? isolationLevel,
        Func<Task<T>> operation,
        CancellationToken ct)
    {
        // EF's in-memory provider does not support transactions. Keep the transactional
        // snapshot semantics for relational stores while allowing endpoint tests to exercise
        // the same coordinator with an in-memory test database.
        if (!db.Database.IsRelational()) return await operation();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = isolationLevel is { } level
                ? await db.Database.BeginTransactionAsync(level, ct)
                : await db.Database.BeginTransactionAsync(ct);
            var result = await operation();
            await transaction.CommitAsync(ct);
            return result;
        });
    }

    private async Task SaveSnapshotAsync(
        Guid ownerId,
        string revision,
        SearchSnapshotPayload payload,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var expired = await db.SearchResultSnapshots.Where(snapshot =>
                snapshot.OwnerId == ownerId && snapshot.ExpiresAt <= now &&
                snapshot.Revision != revision)
            .ToListAsync(ct);
        db.SearchResultSnapshots.RemoveRange(expired);
        var existing = await db.SearchResultSnapshots.SingleOrDefaultAsync(
            snapshot => snapshot.OwnerId == ownerId && snapshot.Revision == revision, ct);
        if (existing is null)
        {
            existing = new SearchResultSnapshotEntity
            {
                Revision = revision,
                OwnerId = ownerId
            };
            db.SearchResultSnapshots.Add(existing);
        }
        existing.RequestHash = payload.RequestHash;
        existing.PayloadJson = JsonSerializer.Serialize(payload, Json);
        existing.CreatedAt = now;
        existing.ExpiresAt = now + SnapshotLifetime;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var concurrent = await db.SearchResultSnapshots.SingleOrDefaultAsync(
                snapshot => snapshot.OwnerId == ownerId && snapshot.Revision == revision, ct);
            if (concurrent is null) throw;
            concurrent.RequestHash = payload.RequestHash;
            concurrent.PayloadJson = JsonSerializer.Serialize(payload, Json);
            concurrent.CreatedAt = now;
            concurrent.ExpiresAt = now + SnapshotLifetime;
            await db.SaveChangesAsync(ct);
        }
    }

    private static GlobalSearchResult BuildPage(
        SearchSnapshotPayload payload,
        SearchExecutionRequest request,
        string revision,
        IReadOnlyDictionary<string, SearchGroupFailure?>? currentFailures = null,
        int? retainedThroughPage = null)
    {
        var totalPages = payload.TotalCount == 0
            ? 0
            : (int)Math.Ceiling(payload.TotalCount / (double)request.PageSize);
        var offset = (long)(request.Page - 1) * request.PageSize;
        var snapshotItems = offset >= payload.Items.Count
            ? Array.Empty<SearchResult>()
            : payload.Items.Skip((int)offset).Take(request.PageSize).ToArray();
        var domainFailures = request.Domains.ToDictionary(
            domain => domain,
            domain => currentFailures is not null && currentFailures.TryGetValue(domain, out var current)
                ? current
                : payload.Domains.SingleOrDefault(item => item.Domain == domain)?.Failure,
            StringComparer.Ordinal);
        var items = snapshotItems.Select(item => item with
        {
            Failure = domainFailures.GetValueOrDefault(item.Domain)
        }).ToArray();
        var groups = request.Domains.Select(domain =>
        {
            var snapshotDomain = payload.Domains.SingleOrDefault(item => item.Domain == domain);
            var domainItems = items.Where(item => item.Domain == domain).ToArray();
            var failure = domainFailures[domain];
            return new SearchGroup(
                domain,
                DomainLabels[domain],
                snapshotDomain?.TotalCount ?? 0,
                domainItems,
                failure);
        }).ToArray();
        return new GlobalSearchResult(
            items,
            request.Page,
            request.PageSize,
            payload.TotalCount,
            totalPages,
            request.Query,
            request.Scope,
            SearchEndpoints.FormatMatch(request.Match),
            SearchEndpoints.FormatSort(request.Sort),
            groups,
            payload.GeneratedAt,
            request.NoteFields,
            revision,
            retainedThroughPage);
    }

    private static SearchGroupFailure? FailureFor(
        SearchReindexDomainResult refresh,
        SearchIndexStateEntity? state,
        string fallbackCorrelationId)
    {
        if (refresh.Succeeded) return null;
        if (refresh.ErrorCode == "40902" && state?.ActiveSearchIndexId is not null)
            return null;
        return new SearchGroupFailure(
            refresh.ErrorCode ?? state?.ErrorCode ?? "50001",
            refresh.ErrorMessage ?? state?.ErrorMessage ?? "该领域索引刷新失败，当前结果来自最后一次成功索引",
            refresh.CorrelationId.Length > 0
                ? refresh.CorrelationId
                : state?.CorrelationId ?? fallbackCorrelationId,
            true);
    }

    private static SearchGroupFailure? FailureFromState(
        SearchIndexStateEntity? state, string fallbackCorrelationId)
    {
        if (state is null) return null;
        if (state.RunningSearchIndexId is not null && state.ActiveSearchIndexId is null)
            return new SearchGroupFailure(
                "40902", "该领域索引正在首次建立，当前没有可用结果",
                state.CorrelationId ?? fallbackCorrelationId, true);
        if (state.ErrorCode is null) return null;
        return new SearchGroupFailure(
            state.ErrorCode,
            state.ErrorMessage ?? "该领域索引刷新失败，当前结果来自最后一次成功索引",
            state.CorrelationId ?? fallbackCorrelationId, true);
    }

    private static void ValidateDocuments(
        string domain, IReadOnlyList<SearchIndexDocument> documents)
    {
        if (documents.Any(document => !string.Equals(document.Domain, domain, StringComparison.Ordinal)))
            throw new DomainException(50002, "搜索索引提供方返回了其他领域的数据");
        if (documents.Any(document => string.IsNullOrWhiteSpace(document.DocumentId) ||
                                      string.IsNullOrWhiteSpace(document.ObjectId)))
            throw new DomainException(50002, "搜索索引包含缺少稳定身份的对象");
        if (documents.Select(document => document.DocumentId)
                .Distinct(StringComparer.Ordinal).Count() != documents.Count)
            throw new DomainException(50002, "搜索索引包含重复文档身份");
    }

    private static string SerializeDocument(SearchIndexDocument document) =>
        JsonSerializer.Serialize(document, Json);

    private static string DocumentHash(SearchIndexDocument document) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SerializeDocument(document))))
            .ToLowerInvariant();

    private static SearchIndexStatus ToStatus(SearchIndexStateEntity state)
    {
        var status = state.RunningSearchIndexId is not null
            ? "rebuilding"
            : state.ErrorCode is not null
                ? "failed"
                : state.ActiveSearchIndexId is not null ? "ready" : "uninitialized";
        return new SearchIndexStatus(
            state.Domain,
            status,
            state.ActiveSearchIndexId is not null,
            state.ActiveSearchIndexId,
            state.RunningSearchIndexId,
            state.Mode,
            state.Attempt,
            state.RequestId,
            state.CorrelationId,
            state.StartedAt,
            state.LastSucceededAt,
            state.LastFailedAt,
            state.ErrorCode,
            state.ErrorMessage,
            state.AffectedCount);
    }

    private static SearchReindexDomainResult BusyResult(
        string domain,
        string mode,
        SearchIndexStateEntity? state,
        string requestId,
        string correlationId,
        DateTimeOffset startedAt) =>
        new(domain, mode, false, state?.ActiveSearchIndexId,
            state?.Attempt ?? 0, 0, "40902", "该领域已有索引刷新正在进行",
            requestId, correlationId, startedAt, DateTimeOffset.UtcNow);

    internal static DomainException ExpiredSnapshot() =>
        new(40901, "搜索结果已更新，请从第一页重新搜索");

    private static DomainException SnapshotConflict() =>
        new(40901, "续页的搜索词、范围、匹配、排序和每页数量必须与第一页一致");

    private static string RequestHash(Guid ownerId, SearchExecutionRequest request)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            ownerId,
            request.Query,
            request.Scope,
            request.Domains,
            request.Match,
            request.Sort,
            request.PageSize,
            request.NoteFields
        }, Json);
        return Hash(canonical);
    }

    private static string SnapshotRevision(
        Guid ownerId, string requestHash, IReadOnlyList<SearchSnapshotDomain> domains)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            ownerId,
            requestHash,
            domains = domains.OrderBy(item => item.Domain, StringComparer.Ordinal)
                .Select(item => new
                {
                    item.Domain,
                    item.SearchIndexId,
                    item.ContentRevision
                })
        }, Json);
        return Hash(canonical);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string NormalizeDomain(string value)
    {
        var domain = value?.Trim().ToLowerInvariant();
        return domain is "note" or "task" or "event"
            ? domain
            : throw new DomainException(40001, "domain 只能是 note、task 或 event");
    }

    private static string NormalizeMode(string value)
    {
        var mode = value?.Trim().ToLowerInvariant();
        return mode is "incremental" or "full"
            ? mode
            : throw new DomainException(40001, "mode 只能是 incremental 或 full");
    }

    private sealed record DomainSearchRun(
        string Domain,
        IReadOnlyList<SearchResult> Items,
        int TotalCount,
        SearchGroupFailure? Failure,
        Guid? SearchIndexId,
        int ContentRevision);
}
