using System.Text;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Storage;

namespace Pim.Infrastructure.Ai;

internal sealed record AiStoredResponseReference(
    string Scope,
    Guid CollectionId,
    string Key,
    string Sha256,
    long SizeBytes,
    bool Complete);

internal static class AiResponseContentAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Configure(AiTextWireCapture capture, ManagedBinaryStore? store,
        Guid ownerId, Guid logId, string? credential, string? remoteAudioUrl = null)
    {
        if (store is null) return;
        capture.SetResponseContentStore(credential, RemoteAudioRedactions(remoteAudioUrl), async (body, ct) =>
        {
            var saved = await store.PutAsync(ownerId, ManagedBinaryStore.AiResponses,
                logId, body, AiTextResponseLimitHandler.HardMaxBytes, ct);
            return new AiStoredResponseContent(saved.Key, saved.Sha256, saved.SizeBytes);
        });
    }

    internal static IReadOnlyList<AiResponseRedactionRule> RemoteAudioRedactions(string? remoteAudioUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteAudioUrl) ||
            !Uri.TryCreate(remoteAudioUrl, UriKind.Absolute, out var uri))
            return [];

        var safeUrl = uri.GetLeftPart(UriPartial.Path);
        var redactions = new List<AiResponseRedactionRule>();
        void Add(string value, string replacement, bool appliesToTranscript = true, bool exactMatchOnly = false)
        {
            if (value.Length > 0 && value != replacement)
                redactions.Add(new(value, replacement, appliesToTranscript, exactMatchOnly));
        }

        void AddUrlForms(string value, string replacement, bool appliesToTranscript)
        {
            Add(value, replacement, appliesToTranscript);
            Add(JsonEncodedText.Encode(value).ToString(), replacement, appliesToTranscript);
            for (var slashEscapes = 0; slashEscapes <= 2; slashEscapes++)
            {
                var slashEscapedValue = EscapeJsonDelimiter(value, '/', "/", slashEscapes);
                var slashEscapedReplacement = EscapeJsonDelimiter(replacement, '/', "/", slashEscapes);
                for (var ampersandEscapes = 0; ampersandEscapes <= 2; ampersandEscapes++)
                {
                    var ampersandEscapedValue = EscapeJsonDelimiter(
                        slashEscapedValue, '&', "u0026", ampersandEscapes);
                    for (var equalsEscapes = 0; equalsEscapes <= 2; equalsEscapes++)
                    {
                        var fullyEscapedValue = EscapeJsonDelimiter(
                            ampersandEscapedValue, '=', "u003d", equalsEscapes);
                        Add(fullyEscapedValue, slashEscapedReplacement, appliesToTranscript);
                    }
                }
            }
            var encodedValue = Uri.EscapeDataString(value);
            var encodedReplacement = appliesToTranscript ? replacement : Uri.EscapeDataString(replacement);
            Add(encodedValue, encodedReplacement, appliesToTranscript);
            Add(encodedValue.ToLowerInvariant(), encodedReplacement.ToLowerInvariant(), appliesToTranscript);
        }

        static string EscapeJsonDelimiter(string value, char delimiter, string escapedValue, int backslashCount) =>
            backslashCount == 0
                ? value
                : value.Replace(delimiter.ToString(), new string('\\', backslashCount) + escapedValue,
                    StringComparison.Ordinal);

        AddUrlForms(remoteAudioUrl, safeUrl, appliesToTranscript: false);
        AddUrlForms(remoteAudioUrl, "[REDACTED_REMOTE_AUDIO_URL]", appliesToTranscript: true);
        Uri? decodedUri = null;
        try
        {
            var decodedUrl = Uri.UnescapeDataString(remoteAudioUrl);
            if (!string.Equals(decodedUrl, remoteAudioUrl, StringComparison.Ordinal) &&
                Uri.TryCreate(decodedUrl, UriKind.Absolute, out decodedUri))
            {
                AddUrlForms(decodedUrl, decodedUri.GetLeftPart(UriPartial.Path), appliesToTranscript: false);
                AddUrlForms(decodedUrl, "[REDACTED_REMOTE_AUDIO_URL]", appliesToTranscript: true);
            }
        }
        catch (UriFormatException)
        {
            // Keep the original, validated URL redaction forms.
        }

        var querySources = new List<Uri> { uri };
        if (decodedUri is not null) querySources.Add(decodedUri);
        foreach (var queryUri in querySources)
        {
            if (queryUri.Query.Length <= 1) continue;
            foreach (var sourcePair in queryUri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var decodedPair = DecodeOrOriginal(sourcePair);
                AddQueryPair(sourcePair);
                if (!string.Equals(decodedPair, sourcePair, StringComparison.Ordinal)) AddQueryPair(decodedPair);
            }
        }
        return redactions.Distinct().ToArray();

        void AddQueryPair(string pair)
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0) return;
            var key = pair[..separator];
            var replacement = key + "=[REDACTED_QUERY_VALUE]";
            Add(pair, replacement);
            Add(JsonEncodedText.Encode(pair).ToString(), replacement);
            Add(pair.Replace("=", "\\u003d", StringComparison.Ordinal), replacement);
            Add(pair.Replace("&", "\\u0026", StringComparison.Ordinal), replacement);
            var encodedPair = Uri.EscapeDataString(pair);
            Add(encodedPair, replacement);
            Add(encodedPair.ToLowerInvariant(), replacement);

            var value = pair[(separator + 1)..];
            AddSensitiveValue(value);
            var decodedValue = DecodeOrOriginal(value);
            if (!string.Equals(decodedValue, value, StringComparison.Ordinal)) AddSensitiveValue(decodedValue);
        }

        void AddSensitiveValue(string value)
        {
            if (value.Length == 0) return;
            Add(value, "[REDACTED_QUERY_VALUE]", appliesToTranscript: false, exactMatchOnly: true);
            if (value.Length >= 8)
                Add(value, "[REDACTED_QUERY_VALUE]", appliesToTranscript: false);
            var encodedValue = Uri.EscapeDataString(value);
            Add(encodedValue, "[REDACTED_QUERY_VALUE]", appliesToTranscript: false, exactMatchOnly: true);
        }

        static string DecodeOrOriginal(string value)
        {
            try { return Uri.UnescapeDataString(value); }
            catch (UriFormatException) { return value; }
        }
    }

    internal static string SanitizeRemoteJsonPayload(string json, string remoteAudioUrl, out bool redacted)
    {
        using var document = JsonDocument.Parse(json);
        using var output = new MemoryStream();
        redacted = WriteSanitizedJson(document, output, null, RemoteAudioRedactions(remoteAudioUrl));
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    internal static string SanitizeRemoteText(string? value, string? remoteAudioUrl, string? credential,
        bool transcriptText, out bool redacted)
    {
        var rules = RemoteAudioRedactions(remoteAudioUrl);
        redacted = false;
        return SanitizeString(value ?? string.Empty, credential, rules, transcriptText, ref redacted);
    }

    internal static bool WriteSanitizedJson(JsonDocument document, Stream destination, string? credential,
        IReadOnlyList<AiResponseRedactionRule> remoteRedactions)
    {
        var redacted = false;
        using (var writer = new Utf8JsonWriter(destination))
            WriteElement(document.RootElement, writer, credential, remoteRedactions, false, ref redacted);
        return redacted;
    }

    private static void WriteElement(JsonElement element, Utf8JsonWriter writer, string? credential,
        IReadOnlyList<AiResponseRedactionRule> remoteRedactions, bool transcriptText, ref bool redacted)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var isMessageObject = element.TryGetProperty("content", out _);
                foreach (var property in element.EnumerateObject())
                {
                    var name = SanitizeString(property.Name, credential, remoteRedactions, false, ref redacted);
                    writer.WritePropertyName(name);
                    var isTranscriptField = transcriptText ||
                        (isMessageObject && property.Name.Equals("content", StringComparison.OrdinalIgnoreCase)) ||
                        property.Name.Equals("transcript", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("output_text", StringComparison.OrdinalIgnoreCase) ||
                        (isMessageObject && property.Name.Equals("text", StringComparison.OrdinalIgnoreCase));
                    WriteElement(property.Value, writer, credential, remoteRedactions, isTranscriptField, ref redacted);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteElement(item, writer, credential, remoteRedactions, transcriptText, ref redacted);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(SanitizeString(element.GetString() ?? "", credential,
                    remoteRedactions, transcriptText, ref redacted));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string SanitizeString(string value, string? credential,
        IReadOnlyList<AiResponseRedactionRule> remoteRedactions, bool transcriptText, ref bool redacted)
    {
        var safe = value;
        if (!string.IsNullOrEmpty(credential))
        {
            foreach (var variant in new[] { credential, JsonEncodedText.Encode(credential).ToString() })
            {
                if (!safe.Contains(variant, StringComparison.Ordinal)) continue;
                safe = safe.Replace(variant, "[REDACTED_CREDENTIAL]", StringComparison.Ordinal);
                redacted = true;
            }
        }

        foreach (var rule in remoteRedactions.OrderByDescending(item => item.Value.Length))
        {
            if (transcriptText && !rule.AppliesToTranscript) continue;
            if (rule.ExactMatchOnly)
            {
                if (!string.Equals(safe, rule.Value, StringComparison.Ordinal)) continue;
                safe = rule.Replacement;
                redacted = true;
                continue;
            }
            if (!safe.Contains(rule.Value, StringComparison.Ordinal)) continue;
            safe = safe.Replace(rule.Value, rule.Replacement, StringComparison.Ordinal);
            redacted = true;
        }
        return safe;
    }

    internal static AiStoredResponseReference? Reference(AiTextWireCapture? capture, Guid logId) =>
        capture?.StoredResponseContent is { } stored
            ? new AiStoredResponseReference(ManagedBinaryStore.AiResponses, logId,
                stored.Key, stored.Sha256, stored.SizeBytes, capture.ResponseBodyComplete)
            : null;

    internal static void ApplyToLog(AiRequestLogEntity row, AiTextWireCapture? capture)
    {
        if (capture?.StoredResponseContent is { })
        {
            row.ResponseRawJson = "{}";
            row.ContentRedacted = row.ContentRedacted == true || capture.ResponseContentRedacted;
        }
        else if (capture?.ResponseStorageFailed == true)
        {
            row.ResponseRawJson = UnavailableBody("storage_failure");
        }
    }

    internal static string UnavailableBody(string reason) =>
        JsonSerializer.Serialize(new { responseBodyUnavailable = reason }, Json);

    internal static bool TryReadReference(AiRequestLogEntity row,
        out AiStoredResponseReference reference)
    {
        reference = default!;
        try
        {
            using var metadata = JsonDocument.Parse(row.MetadataJson);
            if (metadata.RootElement.ValueKind != JsonValueKind.Object ||
                !metadata.RootElement.TryGetProperty("responseContent", out var content) ||
                content.ValueKind != JsonValueKind.Object ||
                !content.TryGetProperty("scope", out var scope) ||
                scope.ValueKind != JsonValueKind.String ||
                scope.GetString() != ManagedBinaryStore.AiResponses ||
                !content.TryGetProperty("collectionId", out var collectionId) ||
                !collectionId.TryGetGuid(out var parsedCollectionId) || parsedCollectionId != row.Id ||
                !content.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String ||
                !content.TryGetProperty("sha256", out var sha256) || sha256.ValueKind != JsonValueKind.String ||
                !content.TryGetProperty("sizeBytes", out var size) || !size.TryGetInt64(out var sizeBytes) ||
                sizeBytes is < 0 or > AiTextResponseLimitHandler.HardMaxBytes)
                return false;

            var keyValue = key.GetString();
            var shaValue = sha256.GetString();
            if (string.IsNullOrWhiteSpace(keyValue) || keyValue != shaValue) return false;
            var complete = content.TryGetProperty("complete", out var completeValue) &&
                           completeValue.ValueKind == JsonValueKind.True;
            reference = new(ManagedBinaryStore.AiResponses, parsedCollectionId,
                keyValue, shaValue!, sizeBytes, complete);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool DeclaresReference(string? metadataJson)
    {
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson ?? "{}");
            return metadata.RootElement.ValueKind == JsonValueKind.Object &&
                   metadata.RootElement.TryGetProperty("responseContent", out var content) &&
                   content.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static async Task DeleteAsync(ManagedBinaryStore? store,
        AiRequestLogEntity row, CancellationToken ct)
    {
        if (!DeclaresReference(row.MetadataJson)) return;
        if (!TryReadReference(row, out var reference) || row.UserId is not { } ownerId || ownerId == Guid.Empty)
            throw new DomainException(40901, "AI 响应存储引用无效，调用内容仍保留以便核对");
        if (store is null)
            throw new DomainException(50301, "AI 响应内容清理服务暂不可用，调用内容和记录均已保留");

        await store.DeleteAsync(ownerId, reference.Scope, reference.CollectionId, reference.Key, ct);
    }
}
