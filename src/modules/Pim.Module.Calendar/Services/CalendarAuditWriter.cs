using Pim.Core.Operations;

namespace Pim.Module.Calendar.Services;

public sealed class CalendarAuditWriter
{
    private const string Source = "calendar";
    private readonly IAuditLogService _auditLog;

    public CalendarAuditWriter(IAuditLogService auditLog)
    {
        _auditLog = auditLog;
    }

    public Task RecordSuccessAsync(
        Guid userId,
        string action,
        string resourceType,
        Guid resourceId,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken ct = default,
        Guid? correlationId = null)
        => _auditLog.RecordAsync(CreateRequest(
            userId,
            action,
            resourceType,
            resourceId.ToString(),
            metadata,
            correlationId), ct);

    public AuditLogDto EnqueueSuccess(
        Guid userId,
        string action,
        string resourceType,
        Guid resourceId,
        IReadOnlyDictionary<string, string>? metadata = null,
        Guid? correlationId = null)
        => _auditLog.Enqueue(CreateRequest(
            userId,
            action,
            resourceType,
            resourceId.ToString(),
            metadata,
            correlationId));

    private static CreateAuditLogRequest CreateRequest(
        Guid userId,
        string action,
        string resourceType,
        string resourceId,
        IReadOnlyDictionary<string, string>? metadata,
        Guid? correlationId)
        => new(
            userId,
            AuditActorType.User,
            action,
            resourceType,
            resourceId,
            Source,
            AuditResult.Success,
            null,
            null,
            correlationId?.ToString("D"),
            metadata,
            null,
            null);
}
