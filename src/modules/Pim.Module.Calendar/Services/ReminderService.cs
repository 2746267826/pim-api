using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Services;

public sealed class ReminderService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> HighRiskLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "L2PimFactChange",
        "L3ExternalSourceOrWriteback",
        "L4BatchOrDestructiveGovernance"
    };

    private readonly PimDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly TimeProvider _clock;

    public ReminderService(PimDbContext db, ICurrentUserService currentUser, TimeProvider? clock = null)
    {
        _db = db;
        _currentUser = currentUser;
        _clock = clock ?? TimeProvider.System;
    }

    private Guid UserId => _currentUser.UserId ?? throw new DomainException(01002, "Login required");

    public async Task<ReminderResponse> CreateAsync(
        CreateReminderRequest request,
        CancellationToken ct = default)
    {
        ValidateRequired(request.Title, "Reminder title", 255);
        if (request.RelatedObjectId == Guid.Empty)
            throw new DomainException(02043, "RelatedObjectId must be a valid GUID.");
        if (request.ScheduledAt is null)
            throw new DomainException(02044, "ScheduledAt is required.");
        var now = _clock.GetUtcNow();
        var entity = new ReminderEntity
        {
            UserId = UserId,
            RelatedObjectType = Normalize(request.RelatedObjectType, "object"),
            RelatedObjectId = request.RelatedObjectId,
            Title = request.Title.Trim(),
            Body = NormalizeText(request.Body),
            TriggerReason = NormalizeText(request.TriggerReason),
            RiskLevel = Normalize(request.RiskLevel, "L1LowRiskAction"),
            ChannelsJson = JsonSerializer.Serialize(NormalizeChannels(request.Channels), JsonOptions),
            DoNotDisturbStart = request.DoNotDisturbStart,
            DoNotDisturbEnd = request.DoNotDisturbEnd,
            ScheduledAt = request.ScheduledAt!.Value.ToUniversalTime(),
            Status = "Open",
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Set<ReminderEntity>().Add(entity);
        await _db.SaveChangesAsync(ct);
        return Map(entity);
    }

    public async Task<IReadOnlyList<ReminderResponse>> ListAsync(CancellationToken ct = default)
    {
        var userId = UserId;
        var reminders = await _db.Set<ReminderEntity>()
            .AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderBy(r => r.ScheduledAt)
            .ToListAsync(ct);
        return reminders.Select(Map).ToList();
    }

    public Task<ReminderResponse> SnoozeAsync(Guid id, DateTimeOffset? scheduledAt, CancellationToken ct = default)
        => ChangeAsync(id, (reminder, now) =>
        {
            Snooze(reminder, scheduledAt ?? now.AddMinutes(15), now);
            return Map(reminder);
        }, ct);

    public Task<ReminderResponse> DismissAsync(Guid id, CancellationToken ct = default)
        => ChangeAsync(id, (reminder, now) =>
        {
            reminder.Status = "Dismissed";
            reminder.UpdatedAt = now;
            return Map(reminder);
        }, ct);

    public Task<ReminderResponse> RestoreAsync(Guid id, CancellationToken ct = default)
        => ChangeAsync(id, (reminder, now) =>
        {
            if (reminder.Status == "Dismissed")
            {
                reminder.Status = "Open";
                reminder.UpdatedAt = now;
                reminder.RestoreDeliveryState = DeliveryStateFor(reminder.ScheduledAt, now);
            }
            return Map(reminder);
        }, ct);

    public Task<ReminderActionResponse> HandleActionAsync(Guid id, string action, CancellationToken ct = default)
        => ChangeAsync(id, (reminder, now) =>
        {
            var normalizedAction = Normalize(action, "open").ToLowerInvariant();
            var result = "OpenDetailRequired";
            if (!HighRiskLevels.Contains(reminder.RiskLevel)
                || normalizedAction is "open" or "snooze" or "dismiss")
            {
                result = "Executed";
                if (normalizedAction == "dismiss")
                    reminder.Status = "Dismissed";
                else if (normalizedAction == "snooze")
                    Snooze(reminder, now.AddMinutes(15), now);

                reminder.UpdatedAt = now;
            }
            _db.Set<ReminderDeliveryEntity>().Add(CreateDelivery(reminder, BuildPayload(reminder),
                "Web", result, now, normalizedAction));
            return new ReminderActionResponse(result, reminder.Status, DetailUrl(reminder));
        }, ct);

    public async Task<ReminderNotificationPayloadDto> BuildNotificationPayloadAsync(
        Guid id,
        string channel,
        CancellationToken ct = default)
    {
        var reminder = await LoadAsync(id, ct);
        var payload = BuildPayload(reminder);
        _db.Set<ReminderDeliveryEntity>().Add(CreateDelivery(reminder, payload, channel, "Created", _clock.GetUtcNow()));
        await _db.SaveChangesAsync(ct);
        return payload;
    }

    public async Task<IReadOnlyList<ReminderDeliveryDto>> GetDeliveryLogAsync(CancellationToken ct = default)
    {
        var userId = UserId;
        var deliveries = await _db.Set<ReminderDeliveryEntity>()
            .AsNoTracking()
            .Where(d => d.UserId == userId)
            .OrderByDescending(d => d.CreatedAt)
            .Take(100)
            .ToListAsync(ct);
        return deliveries.Select(d => new ReminderDeliveryDto(
            d.Id,
            d.ReminderId,
            d.Channel,
            d.Status,
            d.PayloadJson,
            d.CreatedAt,
            d.RespondedAt)).ToList();
    }

    private async Task<ReminderEntity> LoadAsync(Guid id, CancellationToken ct)
        => await _db.Set<ReminderEntity>()
            .FirstOrDefaultAsync(r => r.Id == id && r.UserId == UserId, ct)
            ?? throw new DomainException(02041, "Reminder does not exist.");

    private async Task<TResult> ChangeAsync<TResult>(Guid id,
        Func<ReminderEntity, DateTimeOffset, TResult> change, CancellationToken ct)
    {
        if (!_db.Database.IsNpgsql())
        {
            var result = change(await LoadAsync(id, ct), _clock.GetUtcNow());
            await _db.SaveChangesAsync(ct);
            return result;
        }

        var userId = UserId;
        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            // Reload on each retry and serialize changes against due work for this same row.
            _db.ChangeTracker.Clear();
            await using var transaction = await _db.Database.BeginTransactionAsync(token);
            var reminder = await _db.Set<ReminderEntity>().FromSqlInterpolated($"""
                SELECT * FROM reminders
                WHERE id = {id} AND user_id = {userId} AND deleted_at IS NULL
                FOR UPDATE
                """).SingleOrDefaultAsync(token)
                ?? throw new DomainException(02041, "Reminder does not exist.");
            var result = change(reminder, _clock.GetUtcNow());
            await _db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return result;
        }, ct);
    }

    private static void Snooze(ReminderEntity reminder, DateTimeOffset scheduledAt, DateTimeOffset now)
    {
        var scheduledUtc = scheduledAt.ToUniversalTime();
        if (reminder.RestoreDeliveryState.HasValue && scheduledUtc != reminder.ScheduledAt)
            reminder.RestoreDeliveryState = DeliveryStateFor(scheduledUtc, now);
        reminder.ScheduledAt = scheduledUtc;
        reminder.Status = "Snoozed";
        reminder.UpdatedAt = now;
    }

    private static RestoredReminderDeliveryState DeliveryStateFor(DateTimeOffset scheduledAt, DateTimeOffset now)
        => scheduledAt > now ? RestoredReminderDeliveryState.Pending : RestoredReminderDeliveryState.Missed;

    internal static ReminderNotificationPayloadDto BuildPayload(ReminderEntity reminder)
        => new(
            reminder.Id,
            reminder.Title,
            reminder.Body,
            reminder.RiskLevel,
            reminder.RelatedObjectType,
            reminder.RelatedObjectId,
            DetailUrl(reminder),
            ["open", "snooze", "dismiss"]);
    internal static ReminderDeliveryEntity CreateDelivery(
        ReminderEntity reminder, ReminderNotificationPayloadDto payload,
        string channel, string status, DateTimeOffset now, string? action = null)
        => new()
        {
            ReminderId = reminder.Id,
            UserId = reminder.UserId,
            Channel = Normalize(channel, "Web"),
            Status = status,
            Action = action,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
            CreatedAt = now,
            RespondedAt = action is null ? null : now
        };

    private static ReminderResponse Map(ReminderEntity entity)
        => new(
            entity.Id,
            entity.RelatedObjectType,
            entity.RelatedObjectId,
            entity.Title,
            entity.Body,
            entity.TriggerReason,
            entity.RiskLevel,
            ReadChannels(entity.ChannelsJson),
            entity.DoNotDisturbStart,
            entity.DoNotDisturbEnd,
            entity.ScheduledAt,
            entity.Status,
            entity.RestoreDeliveryState == RestoredReminderDeliveryState.Missed);

    internal static IReadOnlyList<string> ReadChannels(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<IReadOnlyList<string>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string[] NormalizeChannels(IReadOnlyList<string>? channels)
        => channels is null
            ? []
            : channels
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private static string NormalizeText(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static string DetailUrl(ReminderEntity reminder)
        => reminder.RelatedObjectType.Equals("confirmation", StringComparison.OrdinalIgnoreCase)
            ? $"/confirmations/{reminder.RelatedObjectId}"
            : $"/reminders/{reminder.Id}";

    private static void ValidateRequired(string? value, string fieldName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
            throw new DomainException(02042, $"{fieldName} must be 1-{maxLength} characters.");
    }

    private static string Normalize(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
