using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Services;

/// <summary>
/// Builds the admin-only native-note MCP identity capacity view. Level 1 counts identities whose
/// full response body is still retained; level 2 counts every identity, folded included. The two
/// thresholds stay independent so one cannot mask the other.
/// </summary>
public sealed class NoteMcpCapacityStatusService(
    PimDbContext db,
    IOptions<NoteMcpOperationOptions> options)
{
    private const int MaxReportedOwners = 100;

    public async Task<NativeNoteMcpCapacityStatusDto> GetAsync(CancellationToken ct)
    {
        var limits = options.Value;
        var rows = await db.NoteMcpOperations.AsNoTracking()
            .GroupBy(x => x.OwnerId)
            .Select(group => new
            {
                OwnerId = group.Key,
                IdentityCount = group.LongCount(),
                RetainedResponseCount = group.Sum(x =>
                    x.State == "completed" && x.ResponseJson != null ? 1L : 0L),
            })
            .Where(x => x.IdentityCount >= limits.IdentityWarningThreshold ||
                        x.RetainedResponseCount >= limits.RetainedResponseWarningThreshold)
            .OrderByDescending(x => x.IdentityCount)
            .Take(MaxReportedOwners)
            .ToListAsync(ct);
        var items = rows.Select(owner => new NativeNoteMcpOwnerCapacityDto(
            owner.OwnerId,
            owner.IdentityCount,
            owner.RetainedResponseCount,
            owner.IdentityCount >= limits.IdentityWarningThreshold,
            owner.RetainedResponseCount >= limits.RetainedResponseWarningThreshold)).ToArray();
        return new NativeNoteMcpCapacityStatusDto(
            limits.MaxIdentityRowsPerOwner,
            limits.IdentityWarningThreshold,
            limits.MaxCompletedResponsesPerOwner,
            limits.RetainedResponseWarningThreshold,
            items.Any(item => item.IdentityWarning),
            "二级告警表示全部身份（含折叠身份）已达 80%。请从本管理入口定位账号，并由运维导出该" +
            "账号的 MCP 写入身份账本，或在评估后通过 " +
            "NativeNotes:McpIdempotency:MaxIdentityRowsPerOwner 下调上限（不得高于 200,000）；" +
            "未达到绝对上限前仍不拒绝新写入。",
            items);
    }
}
