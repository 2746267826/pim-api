using System.Text.Json;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class AiRequestContentPurgerTests
{
    [Fact]
    public void ClearLog_RetainsUsageAndTerminalClassificationWithoutRetainingPayloadMetadata()
    {
        var row = new AiRequestLogEntity
        {
            Status = "incomplete",
            PromptTokens = 12,
            CompletionTokens = null,
            TotalTokens = 12,
            EstimatedCost = 0.25m,
            Currency = "USD",
            ErrorCode = "provider_timeout",
            ErrorMessage = "sensitive request text",
            RequestMessagesJson = "[\"prompt body\"]",
            RequestPayloadJson = "{\"prompt\":\"prompt body\"}",
            ResponseRawJson = "{\"reply\":\"sensitive response text\"}",
            ResponseText = "sensitive response text",
            ParsedOutputJson = "{\"summary\":\"private\"}",
            OutputHash = "response-hash",
            MetadataJson = "{\"providerAttempted\":true,\"outcomeKnown\":false,\"recordFormat\":\"sdk-text-v1\",\"apiKeyFingerprint\":\"private\"}",
            BillingJson = "{\"receiptRecorded\":true}"
        };
        var purgedAt = DateTimeOffset.Parse("2026-12-26T12:00:00Z");

        AiRequestContentPurger.ClearLog(row, purgedAt, "owner_requested");

        Assert.Equal(12, row.PromptTokens);
        Assert.Null(row.CompletionTokens);
        Assert.Equal(12, row.TotalTokens);
        Assert.Equal(0.25m, row.EstimatedCost);
        Assert.Equal("USD", row.Currency);
        Assert.Equal("provider_timeout", row.ErrorCode);
        Assert.Null(row.ErrorMessage);
        Assert.Equal("[]", row.RequestMessagesJson);
        Assert.Equal("{}", row.RequestPayloadJson);
        Assert.Equal("{}", row.ResponseRawJson);
        Assert.Null(row.ResponseText);
        Assert.Null(row.ParsedOutputJson);
        Assert.Equal(string.Empty, row.OutputHash);
        Assert.Equal("{\"receiptRecorded\":true}", row.BillingJson);

        using var metadata = JsonDocument.Parse(row.MetadataJson);
        var root = metadata.RootElement;
        Assert.True(root.GetProperty("contentPurged").GetBoolean());
        Assert.True(root.GetProperty("providerAttempted").GetBoolean());
        Assert.False(root.GetProperty("outcomeKnown").GetBoolean());
        Assert.Equal("sdk-text-v1", root.GetProperty("recordFormat").GetString());
        Assert.False(root.TryGetProperty("apiKeyFingerprint", out _));
    }

    [Fact]
    public void ClearJob_RemovesPromptAndAudioIdentityWhileKeepingRequestState()
    {
        var job = new AiAsrJobEntity
        {
            Status = "succeeded",
            PromptText = "sensitive prompt",
            PromptSha256 = "prompt-hash",
            PromptTemplateSha256 = "template-hash",
            AudioName = "recording.ogg",
            AudioSha256 = "audio-hash",
            ConsentJson = "{\"destination\":\"private\"}",
            ErrorCode = "provider_error",
            ErrorMessage = "sensitive provider message",
            NextAction = "retry with private material"
        };

        AiRequestContentPurger.ClearJob(job);

        Assert.Equal("succeeded", job.Status);
        Assert.Equal(string.Empty, job.PromptText);
        Assert.Equal(string.Empty, job.PromptSha256);
        Assert.Equal(string.Empty, job.PromptTemplateSha256);
        Assert.Equal(string.Empty, job.AudioName);
        Assert.Equal(string.Empty, job.AudioSha256);
        Assert.Equal("{}", job.ConsentJson);
        Assert.Equal("provider_error", job.ErrorCode);
        Assert.Null(job.ErrorMessage);
        Assert.Null(job.NextAction);
    }
}
