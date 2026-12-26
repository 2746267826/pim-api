using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

/// <summary>Connection reminders are evaluated after receipts commit and never participate in admission.</summary>
public sealed class AiUsageLimitService(
    PimDbContext db,
    ICurrentUserService currentUser,
    TimeProvider? clock = null,
    DbContextOptions<PimDbContext>? isolatedOptions = null,
    ILogger<AiUsageLimitService>? logger = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string DefaultTimeZone = "Asia/Shanghai";
    private const long LockSalt = 0x4A30395F55534147L; // "J09_USAG"

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<IReadOnlyList<AiProviderConnectionDto>> ListConnectionsAsync(CancellationToken ct = default)
    {
        EnsureAdmin();
        var connections = await db.AiProviderConnections.AsNoTracking()
            .OrderBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var rules = await db.AiUsageLimitRules.AsNoTracking()
            .ToDictionaryAsync(x => x.ConnectionId, ct);
        var counts = await db.AiModelProfiles.AsNoTracking()
            .Where(x => x.ProviderConnectionId != null)
            .GroupBy(x => x.ProviderConnectionId!.Value)
            .Select(x => new { ConnectionId = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Count, ct);
        return connections.Select(connection => Map(connection,
            rules.GetValueOrDefault(connection.Id) ?? DefaultRule(connection.Id),
            counts.GetValueOrDefault(connection.Id))).ToArray();
    }

    public async Task<AiProviderConnectionDto> CreateConnectionAsync(string name,
        CancellationToken ct = default)
    {
        EnsureAdmin();
        var clean = CleanName(name);
        var normalized = clean.ToUpperInvariant();
        if (await db.AiProviderConnections.CountAsync(ct) >= 64)
            throw Invalid("最多保存64个AI服务连接");
        if (await db.AiProviderConnections.AnyAsync(x => x.NormalizedName == normalized, ct))
            throw Conflict("已有同名AI服务连接");
        var now = Now;
        var connection = new AiProviderConnectionEntity
        {
            Name = clean, NormalizedName = normalized, CreatedAt = now, UpdatedAt = now
        };
        var rule = DefaultRule(connection.Id);
        rule.Revision = Guid.NewGuid();
        rule.UpdatedAt = now;
        db.AiProviderConnections.Add(connection);
        db.AiUsageLimitRules.Add(rule);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            throw Conflict("已有同名AI服务连接");
        }
        return Map(connection, rule, 0);
    }

    public async Task<AiProviderConnectionDto> UpdateConnectionAsync(Guid id,
        SaveAiProviderConnectionRequest request, CancellationToken ct = default)
    {
        EnsureAdmin();
        var connection = await db.AiProviderConnections.SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new DomainException(40401, "AI服务连接不存在");
        if (connection.Revision != (request.ExpectedRevision ?? Guid.Empty)) throw Stale();
        var clean = CleanName(request.Name);
        var normalized = clean.ToUpperInvariant();
        if (await db.AiProviderConnections.AnyAsync(x => x.Id != id && x.NormalizedName == normalized, ct))
            throw Conflict("已有同名AI服务连接");
        var standardLimit = request.StandardConcurrencyLimit ?? connection.StandardConcurrencyLimit;
        var batchLimit = request.BatchConcurrencyLimit ?? connection.BatchConcurrencyLimit;
        if (standardLimit < 1 || batchLimit < 1)
            throw Invalid("Provider并发上限须为正整数");
        var schedulingChanged = standardLimit != connection.StandardConcurrencyLimit ||
                                batchLimit != connection.BatchConcurrencyLimit;
        connection.Name = clean;
        connection.NormalizedName = normalized;
        connection.StandardConcurrencyLimit = standardLimit;
        connection.BatchConcurrencyLimit = batchLimit;
        if (schedulingChanged) connection.SchedulingRevision = Guid.NewGuid();
        connection.Revision = Guid.NewGuid();
        connection.UpdatedAt = Now;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Stale(); }
        catch (DbUpdateException error) when (IsUniqueViolation(error)) { throw Conflict("已有同名AI服务连接"); }
        var rule = await db.AiUsageLimitRules.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == id, ct) ?? DefaultRule(id);
        var count = await db.AiModelProfiles.AsNoTracking().CountAsync(x => x.ProviderConnectionId == id, ct);
        return Map(connection, rule, count);
    }

    public async Task<AiUsageLimitRuleDto> GetRuleAsync(Guid connectionId,
        CancellationToken ct = default)
    {
        EnsureAdmin();
        if (!await db.AiProviderConnections.AnyAsync(x => x.Id == connectionId, ct))
            throw new DomainException(40401, "AI服务连接不存在");
        var rule = await db.AiUsageLimitRules.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == connectionId, ct) ?? DefaultRule(connectionId);
        return Map(rule);
    }

    public Task<AiUsageLimitRuleDto> SaveRuleAsync(Guid connectionId,
        SaveAiUsageLimitRuleRequest request, CancellationToken ct = default)
    {
        EnsureAdmin();
        return AdvisoryLock.RunAsync(db, LockKey(connectionId), () => SaveRuleCoreAsync(connectionId, request, ct), ct);
    }

    private async Task<AiUsageLimitRuleDto> SaveRuleCoreAsync(Guid connectionId,
        SaveAiUsageLimitRuleRequest request, CancellationToken ct)
    {
        if (!await db.AiProviderConnections.AnyAsync(x => x.Id == connectionId, ct))
            throw new DomainException(40401, "AI服务连接不存在");

        var rule = await db.AiUsageLimitRules.SingleOrDefaultAsync(x => x.ConnectionId == connectionId, ct);
        if (rule is null)
        {
            if (request.ExpectedRevision != Guid.Empty) throw Stale();
            rule = DefaultRule(connectionId);
            rule.Revision = Guid.NewGuid();
            db.AiUsageLimitRules.Add(rule);
        }
        else if (rule.Revision != request.ExpectedRevision) throw Stale();

        var period = ValidatePeriod(request.Period);
        if (request.WarningPercent is < 1 or > 99) throw Invalid("提前提醒比例须为1–99的整数");
        if (request.TokenLimit is <= 0) throw Invalid("Token提醒值须为正整数");
        if (request.CostLimit is { } limit && (limit is <= 0 or >= 10_000_000_000m || decimal.Round(limit, 8) != limit))
            throw Invalid("费用提醒值须为小于 100 亿的正数，最多保留八位小数");
        if (request.Enabled && request.TokenLimit is null && request.CostLimit is null)
            throw Invalid("启用提醒时至少填写Token或费用提醒值");
        var timeZone = ValidateTimeZone(request.TimeZoneId);
        var currency = NormalizeCurrency(request.Currency);
        if (request.CostLimit is not null && currency is null)
            throw Invalid("填写费用提醒值时必须选择3位大写币种代码");
        if (request.CostLimit is null) currency = null;
        var costBasis = NormalizeCostBasis(request.CostBasis);

        rule.Enabled = request.Enabled;
        rule.Period = period;
        rule.WarningPercent = request.WarningPercent;
        rule.TokenLimit = request.TokenLimit;
        rule.CostLimit = request.CostLimit;
        rule.Currency = currency;
        rule.CostBasis = costBasis;
        rule.TimeZoneId = timeZone;
        rule.Revision = Guid.NewGuid();
        rule.UpdatedAt = Now;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Stale(); }
        catch (DbUpdateException error) when (IsUniqueViolation(error)) { throw Stale(); }

        if (rule.Enabled) await EvaluateLockedAsync(db, rule, Now, Now, ct);
        return Map(rule);
    }

    public async Task<AiUsageLimitUsageDto> GetUsageAsync(Guid connectionId, string? period,
        string? cycleKey, CancellationToken ct = default, Guid? reminderId = null)
    {
        var (connection, rule, scope) = await QueryScopeAsync(connectionId, period, cycleKey, reminderId, ct);
        if (rule.Enabled && reminderId is null) await EvaluateAsync(connectionId, ct);
        return await ComputeUsageAsync(db, connectionId, connection.Name, rule, scope, ct);
    }

    public async Task<AiUsageRequestPageDto> ListRequestsAsync(Guid connectionId, string? period,
        string? cycleKey, Guid? reminderId, int offset, int limit, CancellationToken ct = default)
    {
        var (_, rule, scope) = await QueryScopeAsync(connectionId, period, cycleKey, reminderId, ct);
        if (offset < 0 || limit is < 1 or > 100) throw Invalid("页码偏移须非负，每页可读取 1–100 条请求");
        var query = UsageRows(db, connectionId, scope);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.InitiatedAt ?? x.StartedAt).ThenByDescending(x => x.Id)
            .Skip(offset).Take(limit).ToListAsync(ct);
        return new(scope.Period, scope.CycleKey, rule.TimeZoneId, offset, count,
            rows.Select(AiRequestBilling.Describe).ToArray());
    }

    private async Task<(AiProviderConnectionEntity Connection, AiUsageLimitRuleEntity Rule, PeriodScope Scope)>
        QueryScopeAsync(Guid connectionId, string? period, string? cycleKey, Guid? reminderId, CancellationToken ct)
    {
        EnsureAdmin();
        var connection = await db.AiProviderConnections.AsNoTracking().SingleOrDefaultAsync(x => x.Id == connectionId, ct)
            ?? throw new DomainException(40401, "AI服务连接不存在");
        var rule = await db.AiUsageLimitRules.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == connectionId, ct) ?? DefaultRule(connectionId);
        if (reminderId is null)
            return (connection, rule, ResolvePeriod(period ?? rule.Period, cycleKey, Now, rule.TimeZoneId));

        var reminder = await db.AiUsageReminderEvents.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == reminderId && x.ConnectionId == connectionId, ct)
            ?? throw new DomainException(40401, "此连接下没有对应的提醒");
        if (period is not null && period != reminder.Period || cycleKey is not null && cycleKey != reminder.CycleKey)
            throw Invalid("查询周期与提醒原周期不一致");
        var snapshot = ParseSnapshot(reminder.SnapshotJson);
        rule.Period = reminder.Period;
        rule.TimeZoneId = reminder.TimeZoneId;
        rule.WarningPercent = reminder.WarningPercent;
        rule.TokenLimit = snapshot.TokenLimit;
        rule.CostLimit = snapshot.CostLimit;
        rule.Currency = snapshot.Currency;
        rule.CostBasis = snapshot.CostBasis;
        var scope = snapshot.StartsAt < snapshot.EndsAt
            ? new PeriodScope(reminder.Period, reminder.CycleKey, snapshot.StartsAt, snapshot.EndsAt)
            : ResolvePeriod(reminder.Period, reminder.CycleKey, Now, reminder.TimeZoneId);
        return (connection, rule, scope);
    }

    public async Task<IReadOnlyList<AiUsageReminderDto>> ListRemindersAsync(Guid? connectionId,
        bool unreadOnly, int limit, CancellationToken ct = default)
    {
        EnsureAdmin();
        var userId = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        var enabled = await db.AiUsageLimitRules.AsNoTracking()
            .Where(x => x.Enabled && (connectionId == null || x.ConnectionId == connectionId))
            .Select(x => x.ConnectionId).ToListAsync(ct);
        foreach (var id in enabled) await EvaluateAsync(id, ct);

        var take = Math.Clamp(limit, 1, 200);
        var query = db.AiUsageReminderEvents.AsNoTracking();
        if (connectionId is not null) query = query.Where(x => x.ConnectionId == connectionId);
        if (unreadOnly)
            query = query.Where(x => !db.AiUsageReminderEventReads.Any(r =>
                r.EventId == x.Id && r.UserId == userId));
        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Take(take).ToListAsync(ct);
        var eventIds = rows.Select(x => x.Id).ToArray();
        var read = (await db.AiUsageReminderEventReads.AsNoTracking()
            .Where(x => x.UserId == userId && eventIds.Contains(x.EventId))
            .Select(x => x.EventId).ToListAsync(ct)).ToHashSet();
        var names = await db.AiProviderConnections.AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        return rows.Select(x => Map(x, names.GetValueOrDefault(x.ConnectionId, "已删除连接"), read.Contains(x.Id)))
            .ToArray();
    }

    public async Task<bool> MarkReminderReadAsync(Guid eventId, CancellationToken ct = default)
    {
        EnsureAdmin();
        var userId = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        if (!await db.AiUsageReminderEvents.AsNoTracking().AnyAsync(x => x.Id == eventId, ct))
            throw new DomainException(40401, "用量提醒不存在");
        if (await db.AiUsageReminderEventReads.AsNoTracking()
                .AnyAsync(x => x.EventId == eventId && x.UserId == userId, ct))
            return true;
        db.AiUsageReminderEventReads.Add(new AiUsageReminderEventReadEntity
        {
            EventId = eventId, UserId = userId, ReadAt = Now
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            db.ChangeTracker.Clear();
        }
        return true;
    }

    /// <summary>
    /// Compatibility entry point for call sites that previously gated provider calls.
    /// J09 defines the configured values as reminders: a reached, unknown or busy state must
    /// never stop a task. The real work happens after the request is persisted, in
    /// <see cref="EvaluateAsync"/>, so this method deliberately performs no accounting or locking.
    /// </summary>
    public Task<AiUsageLimitDecision> TryBeginAsync(Guid? connectionId, string requestKey,
        string purpose, TimeSpan ttl, CancellationToken ct = default)
        => Task.FromResult(AiUsageLimitDecision.Allow());

    public Task EndAsync(AiUsageLimitLease? lease, CancellationToken ct = default)
        => Task.CompletedTask;

    internal async Task EvaluateReceiptAsync(AiRequestLogEntity row)
    {
        if (row.ProviderConnectionId is not { } connectionId || row.ReminderPendingId is null) return;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await EvaluateAsync(connectionId, budget.Token, row.InitiatedAt ?? row.StartedAt); }
        catch (Exception error)
        {
            logger?.LogWarning(error, "AI reminder evaluation deferred for connection {ConnectionId}", connectionId);
        }
    }

    public async Task EvaluateAsync(Guid connectionId, CancellationToken ct = default,
        DateTimeOffset? initiatedAt = null)
    {
        var now = Now;
        await WithIsolatedContextAsync(lockDb => AdvisoryLock.RunAsync(lockDb, LockKey(connectionId), async () =>
        {
            var rule = await lockDb.AiUsageLimitRules.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ConnectionId == connectionId, ct);
            // Capture receipt identities before summing. A concurrent backfill receives a new id
            // and stays pending even if it updates the same original request during evaluation.
            var pending = lockDb.AiRequestLogs.Where(x => x.ProviderConnectionId == connectionId &&
                x.ReminderPendingId != null);
            if (rule is { Enabled: true })
            {
                var scope = ResolvePeriod(rule.Period, null, initiatedAt ?? now, rule.TimeZoneId);
                pending = pending.Where(x => (x.InitiatedAt ?? x.StartedAt) >= scope.StartsAt &&
                    (x.InitiatedAt ?? x.StartedAt) < scope.EndsAt);
            }
            var ids = await pending.Select(x => x.ReminderPendingId!.Value).ToArrayAsync(ct);
            if (rule is { Enabled: true }) await EvaluateLockedAsync(lockDb, rule, initiatedAt ?? now, now, ct);
            if (ids.Length == 0) return true;
            var processed = pending.Where(x => ids.Contains(x.ReminderPendingId!.Value));
            if (lockDb.Database.IsRelational())
                await processed.ExecuteUpdateAsync(u => u.SetProperty(x => x.ReminderPendingId, (Guid?)null), ct);
            else
            {
                foreach (var row in await processed.ToListAsync(ct)) row.ReminderPendingId = null;
                await lockDb.SaveChangesAsync(ct);
            }
            return true;
        }, ct));
    }

    private static async Task EvaluateLockedAsync(PimDbContext lockDb, AiUsageLimitRuleEntity rule,
        DateTimeOffset initiatedAt, DateTimeOffset now, CancellationToken ct)
    {
        var connectionId = rule.ConnectionId;
        var scope = ResolvePeriod(rule.Period, null, initiatedAt, rule.TimeZoneId);
        var usage = await ComputeUsageAsync(lockDb, connectionId, "", rule, scope, ct);
        var tokenLevel = Level(usage.TotalTokens, rule.TokenLimit, rule.WarningPercent);
        var costLevel = Level(usage.EstimatedCost, rule.CostLimit, rule.WarningPercent);
        var highest = Highest(tokenLevel, costLevel);
        if (highest is null) return;
        var events = await lockDb.AiUsageReminderEvents.Where(x => x.ConnectionId == connectionId &&
            x.Period == rule.Period && x.CycleKey == scope.CycleKey).ToListAsync(ct);
        var existing = events.SingleOrDefault(x => x.Level == highest);
        var metrics = MetricsFor(highest, tokenLevel, costLevel, usage.Currency);
        var snapshot = Snapshot(usage);
        if (existing is not null)
        {
            await MergeEventAsync(lockDb, existing, metrics, snapshot, now, ct);
            return;
        }
        if (highest == AiUsageLimitLevels.Warning && events.Any(x => x.Level == AiUsageLimitLevels.Reached)) return;
        lockDb.AiUsageReminderEvents.Add(new AiUsageReminderEventEntity
        {
            ConnectionId = connectionId, Period = rule.Period, CycleKey = usage.CycleKey,
            Level = highest, WarningPercent = rule.WarningPercent,
            TimeZoneId = rule.TimeZoneId, MetricsJson = JsonSerializer.Serialize(metrics, Json),
            SnapshotJson = JsonSerializer.Serialize(snapshot, Json), CreatedAt = now, UpdatedAt = now
        });
        await lockDb.SaveChangesAsync(ct);
    }

    internal async Task<AiProviderConnectionEntity> CreateDedicatedConnectionForModelAsync(
        string modelName, Guid modelId, CancellationToken ct = default)
    {
        var basis = CleanName(modelName);
        var name = basis;
        var normalized = name.ToUpperInvariant();
        if (await db.AiProviderConnections.AnyAsync(x => x.NormalizedName == normalized, ct))
        {
            var suffix = " #" + modelId.ToString("N")[..8];
            name = basis.Length + suffix.Length <= 120 ? basis + suffix : basis[..(120 - suffix.Length)] + suffix;
            normalized = name.ToUpperInvariant();
        }
        var now = Now;
        var connection = new AiProviderConnectionEntity
        {
            Id = modelId, Name = name, NormalizedName = normalized, CreatedAt = now, UpdatedAt = now
        };
        var rule = DefaultRule(connection.Id);
        rule.Revision = Guid.NewGuid();
        rule.UpdatedAt = now;
        db.AiProviderConnections.Add(connection);
        db.AiUsageLimitRules.Add(rule);
        return connection;
    }

    // Exclude prompt, transcript, remote URL and response content from connection-wide queries.
    private static IQueryable<AiRequestLogEntity> UsageRows(PimDbContext context, Guid connectionId, PeriodScope scope) =>
        context.AiRequestLogs.AsNoTracking().Where(x => x.ProviderConnectionId == connectionId &&
            (x.Status != "blocked" || x.BillingJson != null) &&
            (x.InitiatedAt ?? x.StartedAt) >= scope.StartsAt && (x.InitiatedAt ?? x.StartedAt) < scope.EndsAt)
        .Select(x => new AiRequestLogEntity
        {
            Id = x.Id, StartedAt = x.StartedAt, InitiatedAt = x.InitiatedAt, Model = x.Model,
            ModelProfileName = x.ModelProfileName, Status = x.Status, PromptTokens = x.PromptTokens,
            CompletionTokens = x.CompletionTokens, TotalTokens = x.TotalTokens, EstimatedCost = x.EstimatedCost,
            Currency = x.Currency, MetadataJson = x.MetadataJson, BillingJson = x.BillingJson
        });

    private static async Task<AiUsageLimitUsageDto> ComputeUsageAsync(PimDbContext usageDb, Guid connectionId,
        string connectionName, AiUsageLimitRuleEntity rule, PeriodScope scope, CancellationToken ct)
    {
        var requests = 0;
        var running = 0;
        var incomplete = 0;
        var tokenKnown = 0;
        var tokenUnknown = 0;
        long tokens = 0;
        var costUnknown = 0;
        var costExcluded = 0;
        var totals = new Dictionary<(string Basis, string Currency), AiUsageCostTotalDto>();
        await foreach (var row in UsageRows(usageDb, connectionId, scope).AsAsyncEnumerable().WithCancellation(ct))
        {
            requests++;
            if (row.Status is "running" or "preparing" or "queued" or "cancelling") running++;
            if (row.Status is "incomplete" or "timed_out" or "cancelled" or "unknown") incomplete++;
            var request = AiRequestBilling.Describe(row);
            if (request.ProviderAttempted == false) continue;
            if (row.TotalTokens is { } total && total >= 0)
            {
                tokenKnown++;
                tokens += total;
            }
            else tokenUnknown++;
            Add(AiUsageCostBases.ConfiguredEstimate, request.ConfiguredEstimate, request.EstimatePartial);
            Add(AiUsageCostBases.ProviderActual, request.ProviderActual, false);
            Add(AiUsageCostBases.ProviderEstimate, request.ProviderEstimate, false);
            if (rule.Currency is null) continue;
            var selected = rule.CostBasis == AiUsageCostBases.ProviderActual
                ? request.ProviderActual : request.ConfiguredEstimate;
            if (selected is null) costUnknown++;
            else if (selected.Currency != rule.Currency) costExcluded++;
        }

        long? totalTokens = tokenKnown == 0 && (tokenUnknown > 0 || running > 0) ? null : tokens;
        var cost = totals.GetValueOrDefault((rule.CostBasis, rule.Currency ?? ""));
        var partial = cost?.PartialRequestCount ?? 0;
        var known = (cost?.CompleteRequestCount ?? 0) + partial;
        decimal? costUsed = rule.CostLimit is null ? null : tokenKnown + tokenUnknown + running == 0 ? 0m : cost?.Amount;
        var tokenStatus = Status(totalTokens, rule.TokenLimit, rule.WarningPercent, tokenUnknown);
        var costStatus = Status(costUsed, rule.CostLimit, rule.WarningPercent, costUnknown + partial);
        var notes = new List<string>();
        if (tokenUnknown > 0) notes.Add("部分请求未上报总 Token，累计仅包含已上报值");
        if (costUnknown + partial > 0) notes.Add("费用有待确认项目，累计仅包含已知金额");
        if (running > 0) notes.Add("进行中或排队请求的用量尚待确认");
        if (costExcluded > 0) notes.Add("其他币种费用单独统计");
        notes.Add(rule.CostBasis == AiUsageCostBases.ConfiguredEstimate
            ? "提醒按请求发起时固定的配置费率估算" : "提醒按服务商实际金额累计");
        return new(connectionId, connectionName, scope.Period, scope.CycleKey, scope.StartsAt, scope.EndsAt,
            rule.TimeZoneId, requests, running, incomplete, tokenKnown, tokenUnknown, totalTokens,
            known, costUnknown, costExcluded, costUsed, rule.Currency, rule.CostBasis,
            rule.TokenLimit, rule.CostLimit, rule.WarningPercent, tokenStatus, costStatus,
            HighestStatus(tokenStatus, costStatus), notes, partial,
            totals.Values.OrderBy(x => x.Basis, StringComparer.Ordinal).ThenBy(x => x.Currency, StringComparer.Ordinal).ToArray());

        void Add(string basis, AiUsageAmountDto? amount, bool isPartial)
        {
            if (amount is null) return;
            var key = (basis, amount.Currency);
            var previous = totals.GetValueOrDefault(key) ?? new AiUsageCostTotalDto(basis, amount.Currency, 0, 0, 0);
            totals[key] = previous with
            {
                Amount = previous.Amount + amount.Amount,
                CompleteRequestCount = previous.CompleteRequestCount + (isPartial ? 0 : 1),
                PartialRequestCount = previous.PartialRequestCount + (isPartial ? 1 : 0)
            };
        }
    }

    private static async Task MergeEventAsync(PimDbContext eventDb, AiUsageReminderEventEntity existing,
        IReadOnlyList<string> metrics, AiUsageLimitSnapshotDto snapshot, DateTimeOffset now,
        CancellationToken ct)
    {
        var original = ParseSnapshot(existing.SnapshotJson);
        var sameBasis = original.Currency == snapshot.Currency && original.CostBasis == snapshot.CostBasis;
        if (!sameBasis)
        {
            // The event belongs to its original pricing choice, even when the rule changes.
            metrics = metrics.Where(metric => metric == "tokens").ToArray();
            snapshot = snapshot with
            {
                Currency = original.Currency, CostBasis = original.CostBasis,
                CostLimit = original.CostLimit, EstimatedCost = original.EstimatedCost,
                CostUnknownRequestCount = original.CostUnknownRequestCount,
                CostPartialRequestCount = original.CostPartialRequestCount,
                CostExcludedRequestCount = original.CostExcludedRequestCount
            };
        }
        if (original.StartsAt != snapshot.StartsAt || original.EndsAt != snapshot.EndsAt) return;
        var previousMetrics = ParseMetrics(existing.MetricsJson);
        var merged = previousMetrics.ToList();
        foreach (var metric in metrics)
            if (!merged.Contains(metric, StringComparer.Ordinal)) merged.Add(metric);
        merged.Sort(StringComparer.Ordinal);
        // PostgreSQL jsonb normalizes whitespace and property order. Re-reading the same
        // facts must not change the event's update timestamp or create delivery work.
        if (original == snapshot && previousMetrics.SequenceEqual(merged, StringComparer.Ordinal)) return;
        existing.MetricsJson = JsonSerializer.Serialize(merged, Json);
        existing.SnapshotJson = JsonSerializer.Serialize(snapshot, Json);
        existing.UpdatedAt = now;
        await eventDb.SaveChangesAsync(ct);
    }

    /// <summary>
    /// AdvisoryLock clears the change tracker before each retry. Limit accounting must never
    /// clear the caller's pending audit/result entities, so use a fresh context when available.
    /// </summary>
    private async Task<T> WithIsolatedContextAsync<T>(Func<PimDbContext, Task<T>> operation)
    {
        if (isolatedOptions is null) return await operation(db);
        await using var isolated = new PimDbContext(isolatedOptions, currentUser);
        return await operation(isolated);
    }

    private static long LockKey(Guid connectionId)
    {
        var bytes = connectionId.ToByteArray();
        return BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8) ^ LockSalt;
    }

    private static PeriodScope ResolvePeriod(string period, string? cycleKey, DateTimeOffset nowUtc,
        string timeZoneId)
    {
        period = ValidatePeriod(period);
        var zone = FindTimeZone(timeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, zone);
        if (string.IsNullOrWhiteSpace(cycleKey))
            cycleKey = period == AiUsageLimitPeriods.Month
                ? localNow.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                : localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (period == AiUsageLimitPeriods.Month)
        {
            if (!DateTime.TryParseExact(cycleKey, "yyyy-MM", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var month) || month.Year is < 2000 or > 2200)
                throw Invalid("月度周期须为有效的YYYY-MM");
            var startLocal = new DateTime(month.Year, month.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);
            return new(period, cycleKey, ToUtc(startLocal, zone), ToUtc(startLocal.AddMonths(1), zone));
        }
        if (!DateTime.TryParseExact(cycleKey, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) || day.Year is < 2000 or > 2200)
            throw Invalid("每日周期须为有效的YYYY-MM-DD");
        var start = new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Unspecified);
        return new(period, cycleKey, ToUtc(start, zone), ToUtc(start.AddDays(1), zone));
    }

    private static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        try
        {
            var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
            return new DateTimeOffset(utc, TimeSpan.Zero);
        }
        catch (ArgumentException)
        {
            throw Invalid("周期时区边界无效");
        }
    }

    private static TimeZoneInfo FindTimeZone(string value)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(value); }
        catch (TimeZoneNotFoundException) { throw Invalid("时区不受服务器支持"); }
        catch (InvalidTimeZoneException) { throw Invalid("时区无效"); }
    }

    private static string ValidateTimeZone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > 128 || value.Any(char.IsControl))
            throw Invalid("时区不能为空或含控制字符");
        var trimmed = value.Trim();
        _ = FindTimeZone(trimmed);
        return trimmed;
    }

    private static string ValidatePeriod(string? value)
    {
        var period = value?.Trim().ToLowerInvariant();
        return period is AiUsageLimitPeriods.Day or AiUsageLimitPeriods.Month
            ? period
            : throw Invalid("周期仅支持每日或每月");
    }

    private static string? NormalizeCurrency(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var currency = value.Trim().ToUpperInvariant();
        if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z'))
            throw Invalid("币种须为3位大写字母代码，例如CNY或USD");
        return currency;
    }

    private static string NormalizeCostBasis(string? value)
    {
        var basis = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(basis)) return AiUsageCostBases.Default;
        return AiUsageCostBases.IsKnown(basis) ? basis : throw Invalid("费用依据仅支持服务商实际金额或配置费率估算");
    }

    private static string CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > 120 || value.Any(char.IsControl))
            throw Invalid("连接名称不能为空、超过120字符或含控制字符");
        return value.Trim();
    }

    private static string Status(long? used, long? limit, int warningPercent, int unknownCount)
    {
        if (limit is null) return AiUsageLimitStatuses.NotConfigured;
        if (used is null) return AiUsageLimitStatuses.Unknown;
        var level = Level(used, limit, warningPercent);
        if (level is not null) return level;
        return unknownCount > 0 ? AiUsageLimitStatuses.Unknown : AiUsageLimitStatuses.Normal;
    }

    private static string Status(decimal? used, decimal? limit, int warningPercent, int unknownCount)
    {
        if (limit is null) return AiUsageLimitStatuses.NotConfigured;
        if (used is null) return AiUsageLimitStatuses.Unknown;
        var level = Level(used, limit, warningPercent);
        if (level is not null) return level;
        return unknownCount > 0 ? AiUsageLimitStatuses.Unknown : AiUsageLimitStatuses.Normal;
    }

    private static string? Level(long? used, long? limit, int warningPercent)
        => used is null || limit is null ? null
            : used >= limit ? AiUsageLimitLevels.Reached
            : (decimal)used * 100 >= (decimal)limit * warningPercent ? AiUsageLimitLevels.Warning
            : null;

    private static string? Level(decimal? used, decimal? limit, int warningPercent)
        => used is null || limit is null ? null
            : used >= limit ? AiUsageLimitLevels.Reached
            : used * 100 >= limit * warningPercent ? AiUsageLimitLevels.Warning
            : null;

    private static string? Highest(string? first, string? second)
    {
        if (first == AiUsageLimitLevels.Reached || second == AiUsageLimitLevels.Reached)
            return AiUsageLimitLevels.Reached;
        if (first == AiUsageLimitLevels.Warning || second == AiUsageLimitLevels.Warning)
            return AiUsageLimitLevels.Warning;
        return null;
    }

    private static string HighestStatus(string first, string second)
    {
        static int Rank(string value) => value switch
        {
            AiUsageLimitStatuses.Reached => 4,
            AiUsageLimitStatuses.Warning => 3,
            AiUsageLimitStatuses.Unknown => 2,
            AiUsageLimitStatuses.Normal => 1,
            _ => 0
        };
        return Math.Max(Rank(first), Rank(second)) switch
        {
            4 => AiUsageLimitStatuses.Reached,
            3 => AiUsageLimitStatuses.Warning,
            2 => AiUsageLimitStatuses.Unknown,
            1 => AiUsageLimitStatuses.Normal,
            _ => AiUsageLimitStatuses.NotConfigured
        };
    }

    private static IReadOnlyList<string> MetricsFor(string level, string? tokenLevel,
        string? costLevel, string? currency)
    {
        var metrics = new List<string>();
        if (tokenLevel == level) metrics.Add("tokens");
        if (costLevel == level && currency is not null) metrics.Add("cost-" + currency);
        metrics.Sort(StringComparer.Ordinal);
        return metrics;
    }

    private static AiUsageLimitSnapshotDto Snapshot(AiUsageLimitUsageDto usage) => new(
        usage.TotalTokens, usage.TokenLimit, usage.EstimatedCost, usage.CostLimit, usage.Currency,
        usage.CostBasis,
        usage.RequestCount, usage.TokenUnknownRequestCount, usage.CostUnknownRequestCount,
        usage.StartsAt, usage.EndsAt, usage.CostPartialRequestCount, usage.CostExcludedRequestCount);

    private static AiProviderConnectionDto Map(AiProviderConnectionEntity connection,
        AiUsageLimitRuleEntity rule, int modelCount) => new(
            connection.Id, connection.Revision, connection.Name, modelCount,
            connection.StandardConcurrencyLimit, connection.BatchConcurrencyLimit, Map(rule), connection.UpdatedAt);

    private static AiUsageLimitRuleDto Map(AiUsageLimitRuleEntity rule) => new(
        rule.ConnectionId, rule.Revision, rule.Enabled, rule.Period, rule.WarningPercent,
        rule.TokenLimit, rule.CostLimit, rule.Currency,
        AiUsageCostBases.IsKnown(rule.CostBasis) ? rule.CostBasis : AiUsageCostBases.Default,
        rule.TimeZoneId);

    private static AiUsageReminderDto Map(AiUsageReminderEventEntity entity, string connectionName, bool read) =>
        new(entity.Id, entity.ConnectionId, connectionName, entity.Period, entity.CycleKey, entity.Level,
            entity.WarningPercent, entity.TimeZoneId, ParseMetrics(entity.MetricsJson),
            ParseSnapshot(entity.SnapshotJson), entity.CreatedAt, entity.UpdatedAt, read);

    private static IReadOnlyList<string> ParseMetrics(string? json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json ?? "[]", Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static AiUsageLimitSnapshotDto ParseSnapshot(string? json)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<AiUsageLimitSnapshotDto>(json ?? "{}", Json)
                ?? EmptySnapshot();
            return AiUsageCostBases.IsKnown(snapshot.CostBasis)
                ? snapshot
                : snapshot with { CostBasis = AiUsageCostBases.Default };
        }
        catch (JsonException) { return EmptySnapshot(); }
    }

    private static AiUsageLimitSnapshotDto EmptySnapshot() =>
        new(null, null, null, null, null, AiUsageCostBases.Default, 0, 0, 0, default, default);

    private static AiUsageLimitRuleEntity DefaultRule(Guid connectionId) => new()
    {
        ConnectionId = connectionId, Revision = Guid.Empty, Enabled = false,
        Period = AiUsageLimitPeriods.Month, WarningPercent = 80,
        CostBasis = AiUsageCostBases.Default, TimeZoneId = DefaultTimeZone
    };

    private void EnsureAdmin()
    {
        if (!string.Equals(currentUser.Role, "admin", StringComparison.OrdinalIgnoreCase))
            throw new DomainException(40301, "仅管理员可管理AI用量提醒");
    }

    private static bool IsUniqueViolation(DbUpdateException error) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static DomainException Invalid(string message) => new(40001, message);
    private static DomainException Conflict(string message) => new(40901, message);
    private static DomainException Stale() => new(40901, "用量设置已被修改，请刷新核对后再保存");

    private sealed record PeriodScope(string Period, string CycleKey, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
}
