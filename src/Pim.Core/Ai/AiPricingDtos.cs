namespace Pim.Core.Ai;

public static class AiPricingUnits
{
    public const string Tokens = "tokens";
    public const string Duration = "duration";
    public const string Seconds = "seconds";
    public const string RoundUpMinute = "minute";
}

public sealed record AiPriceRateDto(
    string Currency,
    string Billing,
    decimal? InputPerMillion = null,
    decimal? OutputPerMillion = null,
    bool SeparateCachedInput = false,
    decimal? CachedInputPerMillion = null,
    bool SeparateAudioInput = false,
    decimal? AudioInputPerMillion = null,
    decimal? PerMinute = null,
    string Rounding = AiPricingUnits.Seconds);

public sealed record AiModelPricingDto(
    Guid ModelId, Guid Revision, AiPriceRateDto? Standard, AiPriceRateDto? Batch);

public sealed record SaveAiModelPricingRequest(
    Guid ExpectedRevision, Guid ExpectedModelRevision, AiPriceRateDto? Standard, AiPriceRateDto? Batch);

public sealed record AiUsageAmountDto(decimal Amount, string Currency);

public sealed record AiUsageCostTotalDto(
    string Basis, string Currency, decimal Amount, int CompleteRequestCount, int PartialRequestCount);

public sealed record AiUsagePriceLineDto(
    string Component, decimal? Quantity, string Unit, decimal? UnitPrice, decimal? Amount);

/// <summary>Admin billing detail intentionally excludes request and response content and provider identifiers.</summary>
public sealed record AiUsageRequestDto(
    Guid LogId,
    DateTimeOffset InitiatedAt,
    string Model,
    string Status,
    bool Batch,
    bool? ProviderAttempted,
    int? InputTokens,
    int? OutputTokens,
    int? TotalTokens,
    int? CachedInputTokens,
    int? AudioInputTokens,
    int? CachedAudioInputTokens,
    Guid? PricingRevision,
    AiPriceRateDto? Rate,
    decimal? ProcessingSeconds,
    decimal? SourceSeconds,
    decimal? TranscribedSeconds,
    decimal? BilledSeconds,
    string? BilledSecondsSource,
    AiUsageAmountDto? ConfiguredEstimate,
    bool EstimatePartial,
    AiUsageAmountDto? ProviderActual,
    AiUsageAmountDto? ProviderEstimate,
    IReadOnlyList<AiUsagePriceLineDto> Lines);

public sealed record AiUsageRequestPageDto(
    string Period, string CycleKey, string TimeZoneId, int Offset, int TotalCount,
    IReadOnlyList<AiUsageRequestDto> Items);
