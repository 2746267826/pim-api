using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pim.Core.Exceptions;

namespace Pim.Module.Calendar.DTOs;

/// <summary>
/// Sparse event fields accepted by the MCP-scoped PATCH endpoint. JsonElement
/// preserves the difference between an omitted property (Undefined) and an
/// explicit JSON null. The endpoint parses the raw document before model binding
/// so duplicate and unknown top-level properties can be rejected.
/// </summary>
public sealed class PatchEventRequest
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();
    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "calendarId", "title", "description", "location", "dtStart", "dtEnd",
        "rRule", "uid", "isAllDay", "timeZoneId", "descriptionFormat",
        "showAs", "importance", "sensitivity", "categories", "isReminderOn",
        "reminderMinutesBeforeStart", "organizer", "attendees", "isOnlineMeeting",
        "onlineMeetingProvider", "onlineMeetingUrl", "externalLink",
        "attachmentReferences", "isMuted", "allDayStartDate",
        "allDayEndDateExclusive", "recurrenceId"
    };

    public static bool IsUpdateableField(string name)
        => name != "recurrenceId" && AllowedFields.Contains(name);

    private IReadOnlySet<string> _providedFields = new HashSet<string>(StringComparer.Ordinal);

    public JsonElement CalendarId { get; init; }
    public JsonElement Title { get; init; }
    public JsonElement Description { get; init; }
    public JsonElement Location { get; init; }
    public JsonElement DtStart { get; init; }
    public JsonElement DtEnd { get; init; }
    public JsonElement RRule { get; init; }
    public JsonElement Uid { get; init; }
    public JsonElement IsAllDay { get; init; }
    public JsonElement TimeZoneId { get; init; }
    public JsonElement DescriptionFormat { get; init; }
    public JsonElement ShowAs { get; init; }
    public JsonElement Importance { get; init; }
    public JsonElement Sensitivity { get; init; }
    public JsonElement Categories { get; init; }
    public JsonElement IsReminderOn { get; init; }
    public JsonElement ReminderMinutesBeforeStart { get; init; }
    public JsonElement Organizer { get; init; }
    public JsonElement Attendees { get; init; }
    public JsonElement IsOnlineMeeting { get; init; }
    public JsonElement OnlineMeetingProvider { get; init; }
    public JsonElement OnlineMeetingUrl { get; init; }
    public JsonElement ExternalLink { get; init; }
    public JsonElement AttachmentReferences { get; init; }
    public JsonElement IsMuted { get; init; }
    public JsonElement AllDayStartDate { get; init; }
    public JsonElement AllDayEndDateExclusive { get; init; }
    public JsonElement RecurrenceId { get; init; }

    [JsonIgnore]
    public string CanonicalJson { get; private set; } = string.Empty;

    [JsonIgnore]
    public IReadOnlySet<string> ProvidedFields => _providedFields;

    public string? GetRecurrenceId()
        => Has("recurrenceId")
            ? ReadNullableReference<string>(RecurrenceId, "recurrenceId")
            : null;

    public static PatchEventRequest Parse(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object)
            throw InvalidBody("PATCH body must be a JSON object.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.EnumerateObject())
        {
            if (!AllowedFields.Contains(property.Name))
                throw InvalidBody($"PATCH field '{property.Name}' is not supported.");
            if (!names.Add(property.Name))
                throw InvalidBody($"PATCH field '{property.Name}' was supplied more than once.");
        }
        if (names.Count == 0)
            throw InvalidBody("PATCH body must contain at least one event field.");
        if (names.Count == 1 && names.Contains("recurrenceId"))
            throw InvalidBody("PATCH body must include an event field to update.");

        var request = JsonSerializer.Deserialize<PatchEventRequest>(document.GetRawText(), SerializerOptions)
            ?? throw InvalidBody("PATCH body is invalid.");
        request._providedFields = names;
        request.CanonicalJson = Canonicalize(document);
        return request;
    }

    public static PatchEventRequest ParseCanonical(string canonicalJson)
    {
        using var document = JsonDocument.Parse(canonicalJson);
        return Parse(document.RootElement);
    }

    public CreateEventRequest Merge(CreateEventRequest snapshot)
    {
        var merged = snapshot;
        if (Has("calendarId")) merged = merged with { CalendarId = ReadRequired<Guid>(CalendarId, "calendarId") };
        if (Has("title")) merged = merged with { Title = ReadRequired<string>(Title, "title") };
        if (Has("description")) merged = merged with { Description = ReadNullableReference<string>(Description, "description") };
        if (Has("location")) merged = merged with { Location = ReadNullableReference<string>(Location, "location") };
        if (Has("dtStart")) merged = merged with { DtStart = ReadRequired<DateTimeOffset>(DtStart, "dtStart") };
        if (Has("dtEnd")) merged = merged with { DtEnd = ReadRequired<DateTimeOffset>(DtEnd, "dtEnd") };
        if (Has("rRule")) merged = merged with { RRule = ReadNullableReference<string>(RRule, "rRule") };
        if (Has("uid")) merged = merged with { Uid = ReadNullableReference<string>(Uid, "uid") };
        if (Has("isAllDay")) merged = merged with { IsAllDay = ReadRequired<bool>(IsAllDay, "isAllDay") };
        if (Has("timeZoneId")) merged = merged with { TimeZoneId = ReadNullableReference<string>(TimeZoneId, "timeZoneId") };
        if (Has("descriptionFormat")) merged = merged with { DescriptionFormat = ReadNullableReference<string>(DescriptionFormat, "descriptionFormat") ?? "plain" };
        if (Has("showAs")) merged = merged with { ShowAs = ReadNullableReference<string>(ShowAs, "showAs") ?? "free" };
        if (Has("importance")) merged = merged with { Importance = ReadNullableReference<string>(Importance, "importance") ?? "normal" };
        if (Has("sensitivity")) merged = merged with { Sensitivity = ReadNullableReference<string>(Sensitivity, "sensitivity") ?? "normal" };
        if (Has("categories")) merged = merged with { Categories = ReadNullableReference<IReadOnlyList<string>>(Categories, "categories") ?? Array.Empty<string>() };
        if (Has("isReminderOn")) merged = merged with { IsReminderOn = ReadNullableValue<bool>(IsReminderOn, "isReminderOn") ?? false };
        if (Has("reminderMinutesBeforeStart"))
            merged = merged with { ReminderMinutesBeforeStart = ReadNullableValue<int>(ReminderMinutesBeforeStart, "reminderMinutesBeforeStart") ?? 0 };
        if (Has("organizer")) merged = merged with { Organizer = ReadNullableReference<EventPersonDto>(Organizer, "organizer") };
        if (Has("attendees")) merged = merged with { Attendees = ReadNullableReference<IReadOnlyList<EventAttendeeDto>>(Attendees, "attendees") ?? Array.Empty<EventAttendeeDto>() };
        if (Has("isOnlineMeeting")) merged = merged with { IsOnlineMeeting = ReadNullableValue<bool>(IsOnlineMeeting, "isOnlineMeeting") ?? false };
        if (Has("onlineMeetingProvider"))
            merged = merged with { OnlineMeetingProvider = ReadNullableReference<string>(OnlineMeetingProvider, "onlineMeetingProvider") };
        if (Has("onlineMeetingUrl")) merged = merged with { OnlineMeetingUrl = ReadNullableReference<string>(OnlineMeetingUrl, "onlineMeetingUrl") };
        if (Has("externalLink")) merged = merged with { ExternalLink = ReadNullableReference<string>(ExternalLink, "externalLink") };
        if (Has("attachmentReferences"))
            merged = merged with { AttachmentReferences = ReadNullableReference<IReadOnlyList<EventAttachmentReferenceDto>>(AttachmentReferences, "attachmentReferences") ?? Array.Empty<EventAttachmentReferenceDto>() };
        if (Has("isMuted")) merged = merged with { IsMuted = ReadNullableValue<bool>(IsMuted, "isMuted") };
        if (Has("allDayStartDate")) merged = merged with { AllDayStartDate = ReadNullableValue<DateOnly>(AllDayStartDate, "allDayStartDate") };
        if (Has("allDayEndDateExclusive"))
            merged = merged with { AllDayEndDateExclusive = ReadNullableValue<DateOnly>(AllDayEndDateExclusive, "allDayEndDateExclusive") };
        return merged;
    }

    private bool Has(string name) => _providedFields.Contains(name);

    private static T ReadRequired<T>(JsonElement value, string name)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw InvalidBody($"PATCH field '{name}' cannot be null.");
        try
        {
            return value.Deserialize<T>(SerializerOptions)
                ?? throw InvalidBody($"PATCH field '{name}' has an invalid value.");
        }
        catch (JsonException)
        {
            throw InvalidBody($"PATCH field '{name}' has an invalid value.");
        }
    }

    private static T? ReadNullableReference<T>(JsonElement value, string name) where T : class
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Undefined)
            throw InvalidBody($"PATCH field '{name}' was not supplied.");
        return ReadRequired<T>(value, name);
    }

    private static T? ReadNullableValue<T>(JsonElement value, string name) where T : struct
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Undefined)
            throw InvalidBody($"PATCH field '{name}' was not supplied.");
        return ReadRequired<T>(value, name);
    }

    private static DomainException InvalidBody(string message) => new(02009, message);

    private static string Canonicalize(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteCanonical(writer, element);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var properties = element.EnumerateObject().ToArray();
                if (properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                    throw InvalidBody("PATCH JSON objects cannot contain duplicate properties.");
                writer.WriteStartObject();
                foreach (var property in properties.OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            }
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText());
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw InvalidBody("PATCH JSON contains an unsupported value.");
        }
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new ExplicitOffsetDateTimeOffsetConverter());
        return options;
    }
}
