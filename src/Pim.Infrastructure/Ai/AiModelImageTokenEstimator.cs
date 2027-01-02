namespace Pim.Infrastructure.Ai;

/// <summary>Reproduces only the image estimate documented for MiMo's exact image pipeline.</summary>
public static class AiModelImageTokenEstimator
{
    public const string Version = "mimo-img-v1";

    public static long Estimate(string estimatorId, int width, int height)
    {
        if (!string.Equals(estimatorId, Version,
                StringComparison.Ordinal))
            throw new ArgumentException("No executable image estimator matches this capability ID",
                nameof(estimatorId));
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive");

        var factor = AiModelInputCapabilityCatalog.MimoImagePatchSizePixels *
            AiModelInputCapabilityCatalog.MimoImageSpatialMergeSize;
        var scaledHeight = Math.Round(height / (double)factor) * factor;
        var scaledWidth = Math.Round(width / (double)factor) * factor;
        var scaledPixels = scaledHeight * scaledWidth;

        if (scaledPixels > AiModelInputCapabilityCatalog.MimoImageMaxPixels)
        {
            var scale = Math.Sqrt((double)width * height /
                AiModelInputCapabilityCatalog.MimoImageMaxPixels);
            scaledHeight = Math.Floor(height / scale / factor) * factor;
            scaledWidth = Math.Floor(width / scale / factor) * factor;
        }
        else if (scaledPixels < AiModelInputCapabilityCatalog.MimoImageMinPixels)
        {
            var scale = Math.Sqrt(AiModelInputCapabilityCatalog.MimoImageMinPixels /
                ((double)width * height));
            scaledHeight = Math.Ceiling(height * scale / factor) * factor;
            scaledWidth = Math.Ceiling(width * scale / factor) * factor;
        }

        var gridHeight = scaledHeight / AiModelInputCapabilityCatalog.MimoImagePatchSizePixels;
        var gridWidth = scaledWidth / AiModelInputCapabilityCatalog.MimoImagePatchSizePixels;
        var mergeArea = (long)AiModelInputCapabilityCatalog.MimoImageSpatialMergeSize *
            AiModelInputCapabilityCatalog.MimoImageSpatialMergeSize;
        return checked((long)(gridHeight * gridWidth) / mergeArea);
    }
}
