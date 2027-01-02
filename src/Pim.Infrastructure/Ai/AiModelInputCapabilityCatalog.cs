using Pim.Core.Ai;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

/// <summary>
/// Capabilities are added only for exact canonical endpoint and model identifiers with an
/// evidence snapshot. Compatible endpoints keep an explicit unknown profile.
/// </summary>
public static class AiModelInputCapabilityCatalog
{
    public const string MimoEndpoint = "https://api.xiaomimimo.com/v1/";
    public const string MimoDocumentationRevision = "65bd4d102d7d22c1f89bba6b1f4f01a76c957025";
    public const string MimoImageTokenEstimatorId = "mimo-img-v1";
    public const string MimoAudioTokenEstimatorId =
        "mimo-audio-duration-six-point-two-five-tokens-per-second-v1";
    public const long MimoBase64ImagePayloadMaxBytes = 50_000_000;
    public const long MimoContextWindowTokens = 1_000_000;
    public const long MimoMaxOutputTokens = 131_072;
    public const int MimoImagePatchSizePixels = 16;
    public const int MimoImageSpatialMergeSize = 2;
    public const long MimoImageMinPixels = 8_192;
    public const long MimoImageMaxPixels = 8_388_608;

    private static readonly HashSet<string> MimoModels = new(StringComparer.Ordinal)
    {
        "mimo-v2.6-flash",
        "mimo-v2.6-pro",
        "mimo-v2.6-pro-ultraspeed"
    };

    private static readonly AiModelCapabilityEvidenceDto[] MimoEvidence =
    [
        new(
            "https://mimo.mi.com/docs/zh-CN/quick-start/summary/model?lang=zh-CN",
            MimoDocumentationRevision,
            "fdebdb1265c30917aeb8497bc8e63fc1b3aa54602f7c5c6c6661da930ca3b77e"),
        new(
            "https://mimo.mi.com/docs/en-US/api/chat/openai-api-post",
            MimoDocumentationRevision,
            "5945fa048e715c6db151b5d8da716573bb374cd80d48dad92c828a411f3211ab"),
        new(
            "https://mimo.mi.com/docs/zh-CN/quick-start/usage-guide/multimodal-understanding/image-understanding",
            MimoDocumentationRevision,
            "fe722ce32ab21eb660785c84532c7f4dc601118743196de102933120b393c045"),
        new(
            "https://mimo.mi.com/docs/en-US/quick-start/usage-guide/multimodal-understanding/image-understanding",
            MimoDocumentationRevision,
            "db55970c255e1cd490945370da5c7c03580159441d11fa880dc37186bcde08a6"),
        new(
            "https://mimo.mi.com/docs/en-US/quick-start/usage-guide/multimodal-understanding/audio-understanding",
            MimoDocumentationRevision,
            "a6a3d27878b87dcd28b9ae45a9393a425ce4da1883b4f59dca8398f63fdc15d0"),
        new(
            "https://mimo.mi.com/docs/en-US/quick-start/usage-guide/text-generation/deep-thinking.md",
            MimoDocumentationRevision,
            "0a50f53693c105ff2e3d6e80f5016df36e50f9c4c10e89affcfac44ca600791a"),
        new(
            "https://mimo.mi.com/docs/en-US/updates/model",
            MimoDocumentationRevision,
            "139cae29da365dbafe8bc035bcfaa797b2f62a9b26b05a995877a370de83c70a")
    ];

    public static AiModelInputCapabilityDto Describe(AiModelProfileEntity profile) =>
        Describe(profile.BaseUrl, profile.Model) with
        {
            EffectiveOutputTokens = profile.MaxOutputTokens
        };

    public static AiModelInputCapabilityDto Describe(string endpoint, string model)
    {
        if (!IsCanonicalMimoEndpoint(endpoint) || !MimoModels.Contains(model))
            return Unknown("未找到与标准 API 地址和精确模型 ID 同时匹配的官方能力证据");

        return new(
            "documented",
            ["image/jpeg", "image/png", "image/gif", "image/webp", "image/bmp"],
            MimoBase64ImagePayloadMaxBytes,
            [],
            null,
            ProviderRequestBodyMaxBytes: null,
            ApplicationRequestBodyCeilingBytes: AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes,
            ContextWindowTokens: MimoContextWindowTokens,
            ProviderMaxOutputTokens: MimoMaxOutputTokens,
            DocumentedOutputLimitParameter: "max_completion_tokens",
            TextTokenEstimatorId: null,
            MimoEvidence,
            MinImagePixels: MimoImageMinPixels,
            MaxImagePixels: MimoImageMaxPixels,
            ImagePatchSizePixels: MimoImagePatchSizePixels,
            ImageSpatialMergeSize: MimoImageSpatialMergeSize,
            ImageTokenEstimatorId: MimoImageTokenEstimatorId,
            AudioTokenEstimatorId: MimoAudioTokenEstimatorId,
            EffectiveOutputTokens: MimoMaxOutputTokens,
            AudioInputTransport: "remote-url-only");
    }

    private static AiModelInputCapabilityDto Unknown(string reason) => new(
        "unknown", [], null, [], null, null,
        AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes, null, null, null, null, [], reason);

    private static bool IsCanonicalMimoEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.IsDefaultPort &&
        string.Equals(uri.AbsoluteUri.TrimEnd('/') + "/", MimoEndpoint,
            StringComparison.Ordinal);
}

public interface IAiModelInputCapabilityResolver
{
    AiModelInputCapabilityDto Describe(AiModelProfileEntity profile);
}

public sealed class AiModelInputCapabilityResolver : IAiModelInputCapabilityResolver
{
    public AiModelInputCapabilityDto Describe(AiModelProfileEntity profile) =>
        AiModelInputCapabilityCatalog.Describe(profile);
}
