using System.Text.Json;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class AiRequestBillingTests
{
    [Fact]
    public void FailedBatchReceiptRetainsUsageAndKeepsActualEstimateAndConfiguredRateSeparate()
    {
        var usage = new
        {
            prompt_tokens = 1_000,
            completion_tokens = 250,
            total_tokens = 1_250,
            prompt_tokens_details = new { cached_tokens = 200, audio_tokens = 100, cached_audio_tokens = 50 },
            cost_actual = new { amount = 0m, currency = "CNY", source = AiUsageCostBases.ProviderActual },
            estimated_cost = new { amount = 2m, currency = "USD" },
        };
        var line = JsonSerializer.Serialize(new
        {
            custom_id = "seg-0",
            response = new { status_code = 500, body = new { usage, private_prompt = "must not be retained" } },
            error = (object?)null,
        });
        var item = Assert.Single(MimoBatchResultParser.Reconcile(["seg-0"], line).Items);
        Assert.Equal(MimoBatchItemDisposition.NonSuccessStatus, item.Disposition);
        Assert.NotNull(item.FailureUsageJson);
        Assert.DoesNotContain("private_prompt", item.FailureUsageJson);

        var row = Log(new AiRequestBilling(Batch: true, Revision: Guid.NewGuid(), Rate: TokenRate()).Serialize());
        AiRequestBilling.Record(row, item.FailureUsageJson);
        var request = AiRequestBilling.Describe(row);

        Assert.True(request.Batch);
        Assert.Equal(1_250, request.TotalTokens);
        Assert.Equal(new AiUsageAmountDto(0m, "CNY"), request.ProviderActual);
        Assert.Equal(new AiUsageAmountDto(2m, "USD"), request.ProviderEstimate);
        Assert.Equal(new AiUsageAmountDto(.0033m, "CNY"), request.ConfiguredEstimate);
        Assert.False(request.EstimatePartial);
        Assert.Equal(new decimal?[] { .0015m, .0001m, .0002m, .0015m },
            request.Lines.Select(x => x.Amount).ToArray());
        Assert.DoesNotContain("private_prompt", row.BillingJson);
    }

    [Fact]
    public void MissingInputClassificationsRemainPartialWhileExplicitZeroRateRemainsZero()
    {
        var categorizedRate = TokenRate();
        var incomplete = Log(new AiRequestBilling(Batch: true, Rate: categorizedRate).Serialize());
        AiRequestBilling.Record(incomplete, JsonSerializer.Serialize(new
        {
            usage = new { prompt_tokens = 100, completion_tokens = 0, total_tokens = 100 },
        }));

        var partial = AiRequestBilling.Describe(incomplete);
        Assert.Equal(new AiUsageAmountDto(0m, "CNY"), partial.ConfiguredEstimate);
        Assert.True(partial.EstimatePartial);
        Assert.Null(Assert.Single(partial.Lines, x => x.Component == "input").Amount);
        Assert.Null(Assert.Single(partial.Lines, x => x.Component == "cached_input").Quantity);
        Assert.Null(Assert.Single(partial.Lines, x => x.Component == "audio_input").Quantity);
        Assert.Equal(0m, Assert.Single(partial.Lines, x => x.Component == "output").Amount);

        var freeRate = new AiPriceRateDto("CNY", AiPricingUnits.Tokens,
            InputPerMillion: 0m, OutputPerMillion: 0m);
        var free = Log(new AiRequestBilling(Rate: freeRate).Serialize());
        AiRequestBilling.Record(free, JsonSerializer.Serialize(new
        {
            usage = new { prompt_tokens = 100, completion_tokens = 25, total_tokens = 125 },
        }));

        var explicitZero = AiRequestBilling.Describe(free);
        Assert.Equal(new AiUsageAmountDto(0m, "CNY"), explicitZero.ConfiguredEstimate);
        Assert.False(explicitZero.EstimatePartial);
        Assert.All(explicitZero.Lines, line => Assert.Equal(0m, line.Amount));
    }

    [Theory]
    [InlineData(AiPricingUnits.Seconds, "0.0405", "121.5")]
    [InlineData(AiPricingUnits.RoundUpMinute, "0.06", "180")]
    public void DurationUsesOnlyBilledSecondsAndAppliesRoundingPerRequest(string rounding,
        string expectedCost, string expectedSeconds)
    {
        var rate = new AiPriceRateDto("CNY", AiPricingUnits.Duration, PerMinute: .02m, Rounding: rounding);
        var row = Log(new AiRequestBilling(Rate: rate).Serialize());
        AiRequestBilling.Record(row, """
            {"recordFormat":"asr-call-response-v1","parsed":{"transcript":{"coverageSeconds":117}},"raw":{"usage":{"seconds":120}}}
            """, 123.5);
        var unconfirmed = AiRequestBilling.Describe(row);
        Assert.Equal(123.5m, unconfirmed.SourceSeconds);
        Assert.Equal(120m, unconfirmed.ProcessingSeconds);
        Assert.Equal(117m, unconfirmed.TranscribedSeconds);
        Assert.Null(unconfirmed.BilledSeconds);
        Assert.Null(unconfirmed.ConfiguredEstimate);

        AiRequestBilling.Record(row, """{"usage":{"billed_seconds":121.5}}""");
        var confirmed = AiRequestBilling.Describe(row);
        Assert.Equal(121.5m, confirmed.BilledSeconds);
        Assert.Equal("usage.billed_seconds", confirmed.BilledSecondsSource);
        Assert.Equal(decimal.Parse(expectedSeconds, System.Globalization.CultureInfo.InvariantCulture),
            Assert.Single(confirmed.Lines).Quantity);
        Assert.Equal(decimal.Parse(expectedCost, System.Globalization.CultureInfo.InvariantCulture),
            confirmed.ConfiguredEstimate!.Amount);
        Assert.Equal(unconfirmed.SourceSeconds, confirmed.SourceSeconds);
        Assert.Equal(unconfirmed.ProcessingSeconds, confirmed.ProcessingSeconds);
        Assert.Equal(unconfirmed.TranscribedSeconds, confirmed.TranscribedSeconds);
    }

    [Fact]
    public void LaterAmountUpdatesOnlyItsOwnSourceAndPreservesTinyEstimatesAndUnknownTotals()
    {
        var revision = Guid.NewGuid();
        var rate = new AiPriceRateDto("CNY", AiPricingUnits.Tokens, .000001m, 6m, true, .000001m);
        var row = Log(new AiRequestBilling(Revision: revision, Rate: rate).Serialize());
        row.TotalTokens = 0; // SDK default for a field missing from the original receipt.
        AiRequestBilling.Record(row, """
            {"usage":{"prompt_tokens":1,"estimated_cost":{"amount":0.5,"currency":"USD"},"cost":20,"currency":"USD"}}
            """);
        var partial = AiRequestBilling.Describe(row);
        Assert.Null(partial.TotalTokens);
        Assert.Null(partial.ProviderActual);
        Assert.Equal(.000000000001m, partial.ConfiguredEstimate!.Amount);
        Assert.True(partial.EstimatePartial);
        AiRequestBilling.Record(row, """{"usage":{"cost_actual":{"amount":1,"currency":"CNY"}}}""");
        AiRequestBilling.Record(row, """{"usage":{"cost_actual":{"amount":2,"currency":"CNY"}}}""");
        var corrected = AiRequestBilling.Describe(row);
        Assert.Equal(new AiUsageAmountDto(2m, "CNY"), corrected.ProviderActual);
        Assert.Equal(new AiUsageAmountDto(.5m, "USD"), corrected.ProviderEstimate);
        Assert.Equal(partial.ConfiguredEstimate, corrected.ConfiguredEstimate);
        Assert.Equal(revision, corrected.PricingRevision);
        Assert.Equal(1, corrected.InputTokens);
        Assert.Null(corrected.TotalTokens);
    }

    [Fact]
    public void UnverifiedOverlapCannotDoubleChargeAudioAndCacheOrConvertEstimatesToActual()
    {
        var row = Log(new AiRequestBilling(Rate: TokenRate()).Serialize());
        AiRequestBilling.Record(row, """
            {"usage":{"prompt_tokens":1000,"completion_tokens":250,"total_tokens":1250,
                "prompt_tokens_details":{"cached_tokens":200,"audio_tokens":100},
                "cost_actual":{"amount":10,"currency":"USD","source":"provider_estimate"},
                "estimated_cost":{"amount":10,"currency":"?"}}}
            """);
        var request = AiRequestBilling.Describe(row);
        Assert.Null(request.ProviderActual);
        Assert.Null(request.ProviderEstimate);
        Assert.True(request.EstimatePartial);
        Assert.Null(Assert.Single(request.Lines, x => x.Component == "input").Amount);
        Assert.Null(Assert.Single(request.Lines, x => x.Component == "audio_input").Amount);
        Assert.Equal(.0016m, request.ConfiguredEstimate!.Amount);
    }

    private static AiPriceRateDto TokenRate() => new("CNY", AiPricingUnits.Tokens,
        InputPerMillion: 2m, OutputPerMillion: 6m,
        SeparateCachedInput: true, CachedInputPerMillion: .5m,
        SeparateAudioInput: true, AudioInputPerMillion: 4m);

    private static AiRequestLogEntity Log(string billingJson) => new()
    {
        ProviderConnectionId = Guid.NewGuid(),
        Model = "synthetic-model",
        ModelProfileName = "Synthetic model",
        Status = "failed",
        MetadataJson = "{\"providerAttempted\":true}",
        BillingJson = billingJson,
    };
}
