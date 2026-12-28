using Pim.Core.Common;

namespace Pim.Core.Ai;

public interface IAiUsageService
{
    Task<PagedResult<AiRequestLogListItemDto>> ListRequestsAsync(AiRequestLogFilter filter, CancellationToken ct = default);
    Task<AiRequestDetailView?> GetRequestDetailAsync(Guid id, Guid requesterUserId, CancellationToken ct = default);
    Task<AiRequestLogDetailDto?> GetOwnedRequestDetailAsync(Guid id, Guid requesterUserId, CancellationToken ct = default);
    Task<AiUsageSummaryDto> GetUsageSummaryAsync(DateTimeOffset? from, DateTimeOffset? to,
        CancellationToken ct = default, Guid? providerConnectionId = null,
        Guid? modelProfileId = null, string? purpose = null);
}
