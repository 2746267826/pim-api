using Pim.Infrastructure.Ai;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class J08ConnectionTestProbeValidationTests
{
    [Theory]
    [InlineData("stop", true)]
    [InlineData("STOP", true)]
    [InlineData("length", false)]
    [InlineData("content_filter", false)]
    [InlineData("tool_calls", false)]
    [InlineData(null, false)]
    public void ProbeRequiresANormalCompletionReason(string? finishReason, bool expected)
    {
        Assert.Equal(expected, AiConnectionTestService.HasSuccessfulFinishReason(finishReason));
    }

    [Theory]
    [InlineData("A solid red square.", true)]
    [InlineData("红色正方形", true)]
    [InlineData("OK", false)]
    [InlineData("A blue circle.", false)]
    [InlineData("The image is not a red square.", false)]
    [InlineData("图片不是红色正方形。", false)]
    [InlineData(null, false)]
    public void VisionProbeRequiresTheBuiltInImageDescription(string? response, bool expected)
    {
        Assert.Equal(expected, AiConnectionTestService.VisionResponseMatches(response));
    }

    [Fact]
    public void MiMoAudioUnderstandingRequiresCanonicalPositiveAudioTokenEvidence()
    {
        const string endpoint = "https://api.xiaomimimo.com/v1/";
        const string positive =
            "{\"usage\":{\"prompt_tokens_details\":{\"audio_tokens\":12}}}";
        const string zero =
            "{\"usage\":{\"prompt_tokens_details\":{\"audio_tokens\":0}}}";
        const string missing = "{\"usage\":{\"audio_tokens\":12}}";

        Assert.True(AiConnectionTestService.HasRequiredAudioUsageEvidence(endpoint, positive));
        Assert.False(AiConnectionTestService.HasRequiredAudioUsageEvidence(endpoint, zero));
        Assert.False(AiConnectionTestService.HasRequiredAudioUsageEvidence(endpoint, missing));
        Assert.False(AiConnectionTestService.HasRequiredAudioUsageEvidence(endpoint, "not-json"));
    }

    [Fact]
    public void OtherOpenAiCompatibleEndpointsDoNotRequireMiMoSpecificUsageFields()
    {
        Assert.True(AiConnectionTestService.HasRequiredAudioUsageEvidence(
            "https://provider.example/v1/", "{}"));
        Assert.True(AiConnectionTestService.HasRequiredAudioUsageEvidence(
            "https://api.xiaomimimo.com.attacker.example/v1/", "{}"));
    }
}
