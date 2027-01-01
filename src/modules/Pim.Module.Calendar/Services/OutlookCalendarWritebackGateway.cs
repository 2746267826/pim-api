using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

/// <summary>
/// Bridges the public event endpoints to the controlled Outlook writeback service.
/// A null result means the event/calendar is local and the caller must continue
/// through <see cref="CalendarService"/> unchanged.
/// </summary>
public sealed class OutlookCalendarWritebackGateway
{
    private static readonly HashSet<string> GraphPatchFields = new(StringComparer.Ordinal)
    {
        "title", "description", "descriptionFormat", "location",
        "dtStart", "dtEnd", "timeZoneId", "isAllDay",
        "allDayStartDate", "allDayEndDateExclusive", "importance",
        "sensitivity", "showAs", "categories", "attendees",
        "isReminderOn", "reminderMinutesBeforeStart",
        "isOnlineMeeting", "onlineMeetingProvider", "rRule"
    };

    internal static bool HasGraphPatchFields(PatchEventRequest patch)
        => patch.ProvidedFields.Any(GraphPatchFields.Contains);

    private readonly PimDbContext _db;
    private readonly OutlookEventWriteService _writeService;

    public OutlookCalendarWritebackGateway(
        PimDbContext db,
        OutlookEventWriteService writeService)
    {
        _db = db;
        _writeService = writeService;
    }

    public async Task<OutlookWriteResult?> CreateAsync(
        Guid userId,
        CreateEventRequest request,
        Guid clientOperationId,
        CancellationToken ct)
    {
        var requestHash = OutlookEventWriteService.ComputeRequestHash(
            "create", null, request, "instance", null, null, null);
        var prior = await _writeService.TryReplayByRequestHashAsync(
            userId, "create", clientOperationId, null, requestHash, ct);
        if (prior is not null)
            return prior;

        var calendar = request.CalendarId == Guid.Empty
            ? await _db.Set<CalendarEntity>()
                .Where(c => c.UserId == userId && c.Kind == "calendar")
                .OrderByDescending(c => c.IsDefault)
                .FirstOrDefaultAsync(ct)
            : await _db.Set<CalendarEntity>()
                .FirstOrDefaultAsync(c => c.Id == request.CalendarId && c.UserId == userId, ct);
        if (calendar is null)
            return null;

        var binding = await FindBindingAsync(userId, calendar.Id, ct);
        if (binding is null)
            return null;

        var draft = request with { CalendarId = calendar.Id };
        return await _writeService.ExecuteAsync(
            userId,
            new OutlookWriteRequest(
                "create",
                binding.Id,
                null,
                draft,
                "instance",
                clientOperationId),
            ct,
            requestHash);
    }

    public async Task<OutlookWriteResult?> UpdateAsync(
        Guid userId,
        Guid eventId,
        UpdateEventRequest request,
        string? scope,
        string? recurrenceId,
        Guid? originalEventId,
        Guid clientOperationId,
        string? expectedEtag,
        CancellationToken ct)
    {
        var effectiveRecurrenceId = recurrenceId ?? request.RecurrenceId;
        var scopeHint = NormalizeScopeHint(scope);
        var requestHash = OutlookEventWriteService.ComputeRequestHash(
            "update",
            eventId,
            request,
            scopeHint,
            originalEventId,
            effectiveRecurrenceId,
            expectedEtag);
        var prior = await _writeService.TryReplayByRequestHashAsync(
            userId, "update", clientOperationId, eventId, requestHash, ct);
        if (prior is not null)
            return prior;
        var entity = await ResolveEventAsync(
            userId, eventId, scope, originalEventId, effectiveRecurrenceId, ct);
        if (entity is null)
        {
            return await _writeService.TryReplayWithoutEventAsync(
                userId,
                "update",
                clientOperationId,
                eventId,
                scopeHint,
                requestHash,
                ct);
        }

        var binding = await FindBindingAsync(userId, entity.CalendarId, ct);
        if (binding is null)
            return null;

        if (request.CalendarId != Guid.Empty && request.CalendarId != entity.CalendarId)
            throw new DomainException(02009, "Outlook 日程暂不支持跨日历移动，请在目标日历中重新创建。");

        var draft = OutlookEventDraftFactory.FromUpdate(entity, request) with
        {
            CalendarId = entity.CalendarId
        };
        return await _writeService.ExecuteAsync(
            userId,
            new OutlookWriteRequest(
                "update",
                binding.Id,
                eventId,
                draft,
                NormalizeScope(scope, entity),
                clientOperationId,
                ExpectedEtag: expectedEtag,
                OriginalEventId: originalEventId,
                RecurrenceId: effectiveRecurrenceId),
            ct,
            requestHash);
    }

    public async Task<OutlookWriteResult?> PatchAsync(
        Guid userId,
        Guid eventId,
        PatchEventRequest patch,
        string? scope,
        string? recurrenceId,
        Guid? originalEventId,
        Guid clientOperationId,
        Guid mcpClientId,
        string? expectedEtag,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken ct)
    {
        if (clientOperationId == Guid.Empty)
            throw new DomainException(02009, "Client operation ID is required.");
        if (mcpClientId == Guid.Empty)
            throw new DomainException(02009, "MCP client ID is required.");

        var bodyRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(patch.GetRecurrenceId());
        var queryRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(recurrenceId);
        if (bodyRecurrenceId is not null && queryRecurrenceId is not null
            && !string.Equals(bodyRecurrenceId, queryRecurrenceId, StringComparison.Ordinal))
            throw new DomainException(02009, "RecurrenceId 与查询参数不一致。");
        var effectiveRecurrenceId = queryRecurrenceId ?? bodyRecurrenceId;
        var effectiveScope = string.IsNullOrWhiteSpace(scope)
            && effectiveRecurrenceId is not null
            && originalEventId is not null
            ? "this"
            : scope;
        var requestHash = ComputePatchRequestHash(
            userId, eventId, scope, originalEventId,
            effectiveRecurrenceId, expectedEtag, expectedUpdatedAt, patch);

        // The durable caller identity is checked before any event or occurrence
        // snapshot is read. A replay therefore survives local and Graph changes.
        var prior = await _writeService.TryReplayByRequestHashAsync(
            userId, "update", clientOperationId, eventId, requestHash, ct);
        if (prior is not null)
            return prior;

        var entity = await ResolveEventAsync(
            userId, eventId, effectiveScope, originalEventId, effectiveRecurrenceId, ct);
        if (entity is null)
            return null;

        var binding = await FindBindingAsync(userId, entity.CalendarId, ct);
        if (binding is null)
            return null;

        if (patch.ProvidedFields.Contains("calendarId")
            && patch.Merge(OutlookEventDraftFactory.FromEntity(entity)).CalendarId != binding.PimCalendarId)
        {
            throw new DomainException(
                02009,
                "Outlook 日程暂不支持跨日历移动，请在目标日历中重新创建。");
        }

        if (!HasGraphPatchFields(patch))
        {
            if (patch.ProvidedFields.All(field => field == "recurrenceId"))
                throw new DomainException(02009, "PATCH body must include an event field to update.");
            if (expectedEtag is not null)
                throw new DomainException(02009, "expectedEtag is supported only when the PATCH includes an Outlook field.");

            // PIM-only fields are persisted by CalendarService. Sending a PATCH with
            // an empty Graph payload would fail after the durable operation starts.
            return null;
        }

        return await _writeService.ExecuteAsync(
            userId,
            new OutlookWriteRequest(
                "update",
                binding.Id,
                eventId,
                null,
                NormalizeScope(effectiveScope, entity),
                clientOperationId,
                ExpectedEtag: expectedEtag,
                OriginalEventId: originalEventId,
                RecurrenceId: effectiveRecurrenceId,
                ExpectedUpdatedAt: expectedUpdatedAt,
                SparseBodyJson: patch.CanonicalJson),
            ct,
            requestHash);
    }

    public static string ComputePatchRequestHash(
        Guid userId,
        Guid eventId,
        string? scope,
        Guid? originalEventId,
        string? recurrenceId,
        string? expectedEtag,
        DateTimeOffset? expectedUpdatedAt,
        PatchEventRequest patch)
    {
        var bodyRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(patch.GetRecurrenceId());
        var queryRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(recurrenceId);
        if (bodyRecurrenceId is not null && queryRecurrenceId is not null
            && !string.Equals(bodyRecurrenceId, queryRecurrenceId, StringComparison.Ordinal))
            throw new DomainException(02009, "RecurrenceId 与查询参数不一致。");

        return OutlookEventWriteService.ComputeSparseRequestHash(
            userId,
            eventId,
            NormalizeScopeHint(scope) ?? "auto",
            originalEventId,
            queryRecurrenceId ?? bodyRecurrenceId,
            expectedEtag,
            expectedUpdatedAt,
            patch.CanonicalJson);
    }

    public async Task<OutlookWriteResult?> DeleteAsync(
        Guid userId,
        Guid eventId,
        string? scope,
        string? recurrenceId,
        Guid? originalEventId,
        Guid clientOperationId,
        string? expectedEtag,
        CancellationToken ct)
    {
        var scopeHint = NormalizeScopeHint(scope);
        var requestHash = OutlookEventWriteService.ComputeRequestHash(
            "delete",
            eventId,
            null,
            scopeHint,
            originalEventId,
            recurrenceId,
            expectedEtag);
        var prior = await _writeService.TryReplayByRequestHashAsync(
            userId, "delete", clientOperationId, eventId, requestHash, ct);
        if (prior is not null)
            return prior;
        var entity = await ResolveEventAsync(
            userId, eventId, scope, originalEventId, recurrenceId, ct);
        if (entity is null)
        {
            return await _writeService.TryReplayWithoutEventAsync(
                userId,
                "delete",
                clientOperationId,
                eventId,
                scopeHint,
                requestHash,
                ct);
        }

        var binding = await FindBindingAsync(userId, entity.CalendarId, ct);
        if (binding is null)
            return null;

        return await _writeService.ExecuteAsync(
            userId,
            new OutlookWriteRequest(
                "delete",
                binding.Id,
                eventId,
                null,
                NormalizeScope(scope, entity),
                clientOperationId,
                ExpectedEtag: expectedEtag,
                OriginalEventId: originalEventId,
                RecurrenceId: recurrenceId),
            ct,
            requestHash);
    }

    private async Task<EventEntity?> ResolveEventAsync(
        Guid userId,
        Guid eventId,
        string? scope,
        Guid? originalEventId,
        string? recurrenceId,
        CancellationToken ct)
    {
        var urlEntity = await _db.Set<EventEntity>()
            .Include(e => e.Calendar)
            .FirstOrDefaultAsync(e => e.Id == eventId && e.Calendar.UserId == userId, ct);

        EventEntity? originalEvent = null;
        if (originalEventId is { } original && original != Guid.Empty)
        {
            originalEvent = await _db.Set<EventEntity>()
                .Include(e => e.Calendar)
                .FirstOrDefaultAsync(
                    e => e.Id == original && e.Calendar.UserId == userId,
                    ct);
            if (originalEvent is null)
            {
                throw new DomainException(
                    02009,
                    "originalEventId 对应的事件不存在或不属于当前用户。");
            }
        }

        // A missing event with no originalEventId stays nullable so the caller can
        // replay a completed delete receipt for the same clientOperationId.
        if (originalEvent is null)
            return urlEntity;

        OutlookWriteTargetIdentity.Validate(
            eventId, urlEntity, originalEvent, scope, recurrenceId);
        return urlEntity ?? originalEvent;
    }

    private async Task<OutlookCalendarBindingEntity?> FindBindingAsync(
        Guid userId, Guid calendarId, CancellationToken ct)
    {
        var connectionIds = _db.Set<OutlookConnectionEntity>()
            .Where(c => c.UserId == userId)
            .Select(c => c.Id);
        return await _db.Set<OutlookCalendarBindingEntity>()
            .FirstOrDefaultAsync(
                b => b.PimCalendarId == calendarId && connectionIds.Contains(b.ConnectionId),
                ct);
    }

    private static string NormalizeScope(string? scope, EventEntity entity)
    {
        if (string.Equals(scope, "this", StringComparison.OrdinalIgnoreCase)
            || string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase))
            return "instance";
        if (string.Equals(scope, "series", StringComparison.OrdinalIgnoreCase))
            return "series";
        return entity.IsSeriesMaster || !string.IsNullOrEmpty(entity.RRule)
            ? "series"
            : "instance";
    }

    private static string? NormalizeScopeHint(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
            return null;
        if (string.Equals(scope, "this", StringComparison.OrdinalIgnoreCase)
            || string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase))
            return "instance";
        if (string.Equals(scope, "series", StringComparison.OrdinalIgnoreCase))
            return "series";
        return scope.Trim();
    }

}
