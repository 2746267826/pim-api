using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Binds acknowledged ASR evidence to source spans reconstructed from the immutable task plan.
/// Caller-provided coverage remains available as opaque data, while reserved provenance fields
/// are always replaced with server-derived values.
/// </summary>
internal static class NoteAsrSourceAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> ReservedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "sourceAuditVersion", "sourceSpans", "providerAudioFormat",
        "providerAudioSha256", "decoderVersion", "executionEpoch"
    };

    internal static string BindEvidenceCoverage(string? suppliedCoverage, NoteAsrStep step,
        Guid? executionEpoch = null, bool bindExecutionEpoch = false)
    {
        var sourceSpans = NoteAsrPlan.ToSourceSpans(step);
        var result = new JsonObject();
        if (suppliedCoverage is not null)
        {
            using (var document = JsonDocument.Parse(suppliedCoverage,
                       new JsonDocumentOptions { MaxDepth = 32 }))
                RequireUniqueProperties(document.RootElement);
            var supplied = JsonNode.Parse(suppliedCoverage)
                ?? throw new JsonException("ASR evidence coverage is empty");
            if (supplied is JsonObject suppliedObject)
            {
                foreach (var property in suppliedObject)
                {
                    if (ReservedProperties.Contains(property.Key)) continue;
                    result[property.Key] = property.Value?.DeepClone();
                }
            }
            else
            {
                result["coverage"] = supplied.DeepClone();
            }
        }

        result["sourceAuditVersion"] = 1;
        result["sourceSpans"] = JsonSerializer.SerializeToNode(sourceSpans, Json);
        result["providerAudioFormat"] = step.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat;
        result["providerAudioSha256"] = step.ProviderAudioSha256;
        result["decoderVersion"] = step.DecoderVersion ?? NoteAsrPlan.DecoderVersionFor(sourceSpans);
        if (bindExecutionEpoch) result["executionEpoch"] = executionEpoch?.ToString("D");
        return result.ToJsonString(Json);
    }

    internal static bool ExecutionEpochMatches(string? coverageJson, NoteAsrStep step)
    {
        // Pre-snapshot evidence remains compatible until this segment has a second execution
        // record. A retry, no-content disposition, or restore advances its history and requires
        // evidence explicitly bound to the current epoch.
        if (string.IsNullOrWhiteSpace(coverageJson)) return step.Attempts.Count == 1;
        try
        {
            using var document = JsonDocument.Parse(coverageJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            RequireUniqueProperties(root);
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("executionEpoch", out var epoch))
                return step.Attempts.Count == 1;
            if (epoch.ValueKind == JsonValueKind.Null) return step.ExecutionEpoch is null;
            return epoch.ValueKind == JsonValueKind.String &&
                Guid.TryParse(epoch.GetString(), out var captured) && captured == step.ExecutionEpoch;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool MatchesStep(string? coverageJson, NoteAsrStep step)
    {
        var requiresSourceAudit = NoteAsrPlan.RequiresSourceAudit(step);
        if (requiresSourceAudit && !NoteAsrPlan.HasCompleteSourceAuditMetadata(step)) return false;
        if (string.IsNullOrWhiteSpace(coverageJson))
            return !requiresSourceAudit && NoteAsrPlan.SourcesOrLegacy(step).Count == 1;

        try
        {
            using var document = JsonDocument.Parse(coverageJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            RequireUniqueProperties(root);
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sourceSpans", out var spans))
                return !requiresSourceAudit && NoteAsrPlan.SourcesOrLegacy(step).Count == 1;
            if (!MatchesSourceSpans(spans, NoteAsrPlan.ToSourceSpans(step))) return false;
            if (root.TryGetProperty("sourceAuditVersion", out var auditVersion))
            {
                if (auditVersion.ValueKind != JsonValueKind.Number ||
                    !auditVersion.TryGetInt32(out var version) || version != 1)
                    return false;
            }
            else if (requiresSourceAudit) return false;

            var hasCurrentAudit = root.TryGetProperty("sourceAuditVersion", out _);
            if (step.ProviderAudioFormat is not null || hasCurrentAudit)
            {
                if (!root.TryGetProperty("providerAudioFormat", out var format) ||
                    format.ValueKind != JsonValueKind.String ||
                    format.GetString() != (step.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat))
                    return false;
            }
            else if (root.TryGetProperty("providerAudioFormat", out var format) &&
                format.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return false;

            if (step.ProviderAudioSha256 is { } expectedSha)
            {
                if (!root.TryGetProperty("providerAudioSha256", out var providerAudio) ||
                    providerAudio.ValueKind != JsonValueKind.String ||
                    providerAudio.GetString() != expectedSha)
                    return false;
            }
            else if (root.TryGetProperty("providerAudioSha256", out var providerAudio) &&
                providerAudio.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return false;
            if (root.TryGetProperty("decoderVersion", out var decoder) &&
                (decoder.ValueKind != JsonValueKind.String ||
                 decoder.GetString() != (step.DecoderVersion ??
                    NoteAsrPlan.DecoderVersionFor(NoteAsrPlan.ToSourceSpans(step)))))
                return false;
            if (requiresSourceAudit && !root.TryGetProperty("decoderVersion", out _))
                return false;
            return true;
        }
        catch (Exception error) when (error is JsonException or DomainException or
            InvalidOperationException or ArgumentException or OverflowException or NullReferenceException)
        { return false; }
    }

    internal static bool MatchesSourceSpans(JsonElement value,
        IReadOnlyList<NoteAsrSourceSpanDto> expected)
    {
        if (value.ValueKind != JsonValueKind.Array) return false;
        try
        {
            RequireUniqueProperties(value);
            var actual = value.Deserialize<NoteAsrSourceSpanDto[]>(Json);
            return actual is not null && actual.SequenceEqual(expected);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
            ArgumentException or NullReferenceException)
        { return false; }
    }

    internal static bool IsLegacyUnboundCoverage(string? coverageJson, NoteAsrStep step)
    {
        if (NoteAsrPlan.RequiresSourceAudit(step) || NoteAsrPlan.SourcesOrLegacy(step).Count != 1)
            return false;
        if (coverageJson is null) return true;
        try
        {
            using var document = JsonDocument.Parse(coverageJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            RequireUniqueProperties(root);
            return root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sourceSpans", out _);
        }
        catch (JsonException) { return false; }
    }

    internal static void RequireUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException("ASR coverage contains a duplicate property");
                RequireUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                RequireUniqueProperties(item);
        }
    }
}
