using System.Text.Json;
using Pim.Core.Ai;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

/// <summary>Allowlisted billing facts retained separately from prompts, transcripts and transport data.</summary>
internal sealed record AiRequestBilling(
    bool Batch = false,
    Guid? Revision = null,
    AiPriceRateDto? Rate = null,
    int? CachedInput = null,
    int? AudioInput = null,
    int? CachedAudioInput = null,
    decimal? ProcessingSeconds = null,
    decimal? SourceSeconds = null,
    decimal? TranscribedSeconds = null,
    decimal? BilledSeconds = null,
    string? BilledSecondsSource = null,
    AiUsageAmountDto? ProviderActual = null,
    AiUsageAmountDto? ProviderEstimate = null,
    bool ReceiptRecorded = false,
    bool UnmappedInput = false)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    private static AiRequestBilling Read(string? json)
    {
        if (json is null) return new();
        try { return JsonSerializer.Deserialize<AiRequestBilling>(json, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    // Only provider usage objects are inspected. A response's generated text is never a billing source.
    internal static void Record(AiRequestLogEntity row, string? response, double? sourceSeconds = null)
    {
        if (row.ProviderConnectionId is not null) row.ReminderPendingId = Guid.NewGuid();
        var frozen = Read(row.BillingJson);
        if (sourceSeconds is >= 0 and <= 1_000_000_000)
            frozen = frozen with { SourceSeconds = (decimal)sourceSeconds.Value };
        if (!string.IsNullOrWhiteSpace(response))
        {
            try
            {
                using var document = JsonDocument.Parse(response);
                frozen = frozen.WithReceipt(row, document.RootElement);
            }
            catch (JsonException) { /* A transport failure may have no complete JSON receipt. */ }
        }
        row.BillingJson = frozen.Serialize();
    }

    private AiRequestBilling WithReceipt(AiRequestLogEntity row, JsonElement root)
    {
        var parsed = root;
        if (Text(root, "recordFormat") == "asr-call-response-v1")
        {
            parsed = Property(root, "parsed");
            var raw = Property(root, "raw");
            root = raw.ValueKind == JsonValueKind.Object ? raw : parsed;
        }
        if (Text(root, "recordFormat") == "mimo-multimodal-v1") root = Property(root, "upstream");
        var usage = Property(root, "usage");
        var details = Property(usage, "prompt_tokens_details");
        if (details.ValueKind != JsonValueKind.Object) details = Property(usage, "input_tokens_details");
        // SDK defaults can disguise a missing field as zero. Prefer the original usage on first receipt.
        // Later partial receipts amend the same row, retaining previously reported fields.
        if (usage.ValueKind == JsonValueKind.Object)
        {
            var input = Count(usage, "prompt_tokens") ?? Count(usage, "input_tokens");
            var output = Count(usage, "completion_tokens") ?? Count(usage, "output_tokens");
            var total = Count(usage, "total_tokens");
            row.PromptTokens = input ?? (ReceiptRecorded ? row.PromptTokens : null);
            row.CompletionTokens = output ?? (ReceiptRecorded ? row.CompletionTokens : null);
            row.TotalTokens = total ?? (ReceiptRecorded ? row.TotalTokens : null);
        }
        var seconds = Number(usage, "seconds");
        // A generic processing duration, local file header or transcript coverage is not a billable duration.
        var billed = Number(usage, "billed_seconds");
        var source = "usage.billed_seconds";
        if (billed is null && Text(usage, "type") == "duration")
        {
            billed = seconds;
            source = "usage.duration.seconds";
        }
        var actual = ReportedAmount(usage, "cost_actual", AiUsageCostBases.ProviderActual)
            ?? ReportedAmount(usage, "actual_cost", AiUsageCostBases.ProviderActual);
        var estimate = ReportedAmount(usage, "estimated_cost", AiUsageCostBases.ProviderEstimate)
            ?? ReportedAmount(usage, "cost_estimate", AiUsageCostBases.ProviderEstimate);
        if (Text(usage, "cost_source") == AiUsageCostBases.ProviderActual)
            actual ??= ReportedAmount(usage, "cost", AiUsageCostBases.ProviderActual);
        if (Text(usage, "cost_source") == AiUsageCostBases.ProviderEstimate)
            estimate ??= ReportedAmount(usage, "cost", AiUsageCostBases.ProviderEstimate);
        return this with
        {
            ReceiptRecorded = true,
            CachedInput = Count(details, "cached_tokens") ?? CachedInput,
            AudioInput = Count(details, "audio_tokens") ?? AudioInput,
            CachedAudioInput = Count(details, "cached_audio_tokens") ?? CachedAudioInput,
            UnmappedInput = Count(details, "image_tokens") > 0 || Count(details, "video_tokens") > 0 ||
                Count(usage, "image_tokens") > 0 || Count(usage, "video_tokens") > 0 || UnmappedInput,
            ProcessingSeconds = seconds ?? ProcessingSeconds,
            TranscribedSeconds = Number(Property(parsed, "transcript"), "coverageSeconds") ?? TranscribedSeconds,
            BilledSeconds = billed ?? BilledSeconds,
            BilledSecondsSource = billed is null ? BilledSecondsSource : source,
            ProviderActual = actual ?? ProviderActual,
            ProviderEstimate = estimate ?? ProviderEstimate
        };
    }

    internal static AiUsageRequestDto Describe(AiRequestLogEntity row)
        => Describe(AiRequestBillingRow.From(row));

    internal static AiUsageRequestDto Describe(AiRequestBillingRow row)
    {
        var facts = Read(row.BillingJson);
        AiUsageAmountDto? configured = null;
        var actual = facts.ProviderActual;
        var providerEstimate = facts.ProviderEstimate;
        bool? attempted = null;
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson);
            var metadata = document.RootElement;
            attempted = Property(metadata, "providerAttempted").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
            if (row.BillingJson is null)
            {
                // Pre-snapshot adapters used explicit source markers in metadata. The legacy
                // EstimatedCost column alone says nothing about the source or the charging unit.
                configured = LegacyAmount(metadata, "costEstimate", AiUsageCostBases.ConfiguredEstimate);
                actual = LegacyAmount(metadata, "costActual", AiUsageCostBases.ProviderActual);
                providerEstimate = LegacyAmount(metadata, "providerEstimate", AiUsageCostBases.ProviderEstimate);
                if (row.EstimatedCost is >= 0 && ValidCurrency(row.Currency))
                {
                    var legacy = new AiUsageAmountDto(row.EstimatedCost.Value, row.Currency!);
                    var source = Text(metadata, "costSource");
                    if (string.Equals(source, AiUsageCostBases.ProviderActual, StringComparison.OrdinalIgnoreCase) &&
                        Property(metadata, "costActual").ValueKind == JsonValueKind.Undefined) actual = legacy;
                    if (string.Equals(source, AiUsageCostBases.ProviderEstimate, StringComparison.OrdinalIgnoreCase))
                        providerEstimate ??= legacy;
                }
            }
        }
        catch (JsonException) { /* Keep typed facts when legacy metadata is unreadable. */ }
        var lines = new List<AiUsagePriceLineDto>();
        if (attempted == false)
        {
            configured = null;
            actual = null;
            providerEstimate = null;
        }
        else if (facts.Rate is { } rate)
        {
            facts.Price(lines, row, rate);
            if (lines.Any(x => x.Amount.HasValue))
                configured = new(lines.Sum(x => x.Amount ?? 0m), rate.Currency);
        }
        return new(row.Id, row.InitiatedAt ?? row.StartedAt, row.ModelProfileName ?? row.Model, row.Status,
            facts.Batch, attempted, row.PromptTokens, row.CompletionTokens, row.TotalTokens,
            facts.CachedInput, facts.AudioInput, facts.CachedAudioInput, facts.Revision, facts.Rate, facts.ProcessingSeconds,
            facts.SourceSeconds, facts.TranscribedSeconds, facts.BilledSeconds, facts.BilledSecondsSource,
            configured, configured is not null && lines.Any(x => x.Amount is null), actual, providerEstimate, lines);
    }

    private void Price(List<AiUsagePriceLineDto> lines, AiRequestBillingRow row, AiPriceRateDto rate)
    {
        if (rate.Billing == AiPricingUnits.Duration)
        {
            var seconds = BilledSeconds;
            if (seconds is { } duration && rate.Rounding == AiPricingUnits.RoundUpMinute)
                seconds = decimal.Ceiling(duration / 60m) * 60m;
            lines.Add(new("duration", seconds, "seconds_per_minute", rate.PerMinute,
                seconds == 0 ? 0 : seconds * rate.PerMinute / 60m));
            return;
        }

        // Both categories are subsets of input. Cached audio is priced at the cache rate once.
        // Without an explicit intersection two positive subset counts cannot be assumed disjoint.
        // If two prices are equal a missing subset cannot change the amount. Compare decimals,
        // not the original strings. Keep the intersection when cached audio has another price.
        var splitAudio = rate.SeparateAudioInput && rate.AudioInputPerMillion != rate.InputPerMillion;
        var splitCache = rate.SeparateCachedInput && (rate.CachedInputPerMillion != rate.InputPerMillion || splitAudio);
        int? input = UnmappedInput ? null : row.PromptTokens;
        int? cached = splitCache ? CachedInput : 0;
        int? audio = splitAudio ? AudioInput : 0;
        int? overlap = cached == 0 || audio == 0 ? 0 : CachedAudioInput;
        if (input == 0 && (cached is null or 0) && (audio is null or 0)) cached = audio = overlap = 0;
        if (input is null || input < 0 || cached > input || audio > input || overlap > cached || overlap > audio ||
            (long?)cached + audio - overlap > input)
        {
            input = cached = audio = overlap = null;
        }
        var uncachedAudio = audio - overlap;
        AddTokens("input", input - cached - uncachedAudio, rate.InputPerMillion);
        if (splitCache) AddTokens("cached_input", cached, rate.CachedInputPerMillion);
        if (splitAudio) AddTokens("audio_input", uncachedAudio, rate.AudioInputPerMillion);
        AddTokens("output", row.CompletionTokens >= 0 ? row.CompletionTokens : null, rate.OutputPerMillion);

        void AddTokens(string component, int? quantity, decimal? price) =>
            lines.Add(new(component, quantity, "per_million", price, quantity == 0 ? 0 : quantity * price / 1_000_000m));
    }

    private static AiUsageAmountDto? ReportedAmount(JsonElement usage, string name, string expected)
    {
        var item = Property(usage, name);
        if (item.ValueKind == JsonValueKind.Object) return LegacyAmount(usage, name, expected);
        var currency = Text(usage, "currency");
        var value = Number(usage, name);
        return value.HasValue && ValidCurrency(currency) ? new(value.Value, currency!) : null;
    }

    private static AiUsageAmountDto? LegacyAmount(JsonElement parent, string key, string expected)
    {
        var item = Property(parent, key);
        foreach (var field in new[] { "basis", "source" })
            if (Property(item, field).ValueKind != JsonValueKind.Undefined &&
                !string.Equals(Text(item, field), expected, StringComparison.OrdinalIgnoreCase))
                return null;
        var amount = Number(item, "amount");
        var currency = Text(item, "currency");
        return amount.HasValue && ValidCurrency(currency) ? new(amount.Value, currency!) : null;
    }

    internal static bool ValidCurrency(string? currency) =>
        currency is { Length: 3 } && currency.All(c => c is >= 'A' and <= 'Z');

    private static JsonElement Property(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement json, string name) =>
        Property(json, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static decimal? Number(JsonElement json, string name) =>
        Property(json, name) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetDecimal(out var amount) && amount is >= 0 and <= 1_000_000_000_000m ? amount : null;

    private static int? Count(JsonElement json, string name) =>
        Property(json, name) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt32(out var count) && count >= 0 ? count : null;
}

internal sealed record AiRequestBillingRow(
    Guid Id,
    string Model,
    string? ModelProfileName,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? InitiatedAt,
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens,
    decimal? EstimatedCost,
    string? Currency,
    string? BillingJson,
    string MetadataJson)
{
    internal static AiRequestBillingRow From(AiRequestLogEntity row) => new(
        row.Id, row.Model, row.ModelProfileName, row.Status, row.StartedAt, row.InitiatedAt,
        row.PromptTokens, row.CompletionTokens, row.TotalTokens, row.EstimatedCost,
        row.Currency, row.BillingJson, row.MetadataJson);
}
