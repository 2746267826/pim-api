using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Infrastructure.Ai;
using Pim.Core.Ai;
using SkiaSharp;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteDerivedAdaptedImageView(NoteDerivedImageView View, byte[] Bytes);

internal sealed record NoteDerivedImageAdaptation(
    int WidthPixels,
    int HeightPixels,
    string EncodedOrigin,
    IReadOnlyList<NoteDerivedAdaptedImageView> Views);

internal sealed class NoteDerivedImageAdaptationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Builds deterministic provider views from one immutable source occurrence. The MiMo token
/// estimate follows its published patch/merge algorithm. Crop geometry is derived from that
/// model's pixel ceiling and is recorded with every view.
/// </summary>
internal static class NoteDerivedImageAdapter
{
    internal const string PolicyRevision = "note-image-adaptation-v4";
    private const int TileOverlapDenominator = 5;

    internal static NoteDerivedImageAdaptation Build(
        string sourceKind,
        string sourceContentType,
        byte[] sourceBytes,
        string? inkJson,
        AiModelInputCapabilityDto capabilities)
    {
        if (capabilities.Status != "documented" ||
            capabilities.MaxBase64ImagePayloadBytes is not > 0 ||
            capabilities.MaxImagePixels is not > 0 ||
            capabilities.ImageMediaTypes.Count == 0 ||
            string.IsNullOrWhiteSpace(capabilities.ImageTokenEstimatorId))
            throw new NoteDerivedImageAdaptationException("model_image_budget_unknown",
                "所选模型没有可执行且可核验的图片格式、像素或 token 估值能力");

        if (sourceKind is not ("Photo" or "InkPreview"))
            throw new NoteDerivedImageAdaptationException("image_kind_invalid",
                $"无法适配图片材料类型 {sourceKind}");

        try
        {
            var ink = sourceKind == "InkPreview" ? ParseInk(inkJson) : null;
            if (sourceKind == "InkPreview" && ink is null)
                throw new NoteDerivedImageAdaptationException("ink_vector_missing",
                    "手写预览没有绑定到固定 note.json 中的同一笔迹修订");

            using var decoded = Decode(sourceBytes, out var origin);
            if (ink is { } vector)
            {
                var width = PixelDimension(vector.GetProperty("width").GetDouble());
                var height = PixelDimension(vector.GetProperty("height").GetDouble());
                if (origin is not (SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) ||
                    !MatchesUniformPreviewScale(decoded.Width, decoded.Height, width, height))
                    throw new NoteDerivedImageAdaptationException("ink_preview_vector_mismatch",
                        $"手写预览为 {decoded.Width}×{decoded.Height} 像素，无法与固定笔迹修订画布 {width}×{height} 建立统一比例");
                if ((long)width * height > NoteDerivedLimits.MaxImageProcessingPixels)
                    throw new NoteDerivedImageAdaptationException("ink_render_resource_limit",
                        $"固定笔迹画布为 {width}×{height} 像素，超过服务端渲染资源 ceiling " +
                        $"{NoteDerivedLimits.MaxImageProcessingPixels} 像素");
                return BuildViews(sourceContentType, sourceBytes, inkJson,
                    decoded, width, height, SKEncodedOrigin.TopLeft, ink, capabilities);
            }

            using var oriented = NormalizeOrientation(decoded, origin);
            if ((long)oriented.Width * oriented.Height >
                NoteDerivedLimits.MaxImageProcessingPixels)
                throw new NoteDerivedImageAdaptationException("image_decode_resource_limit",
                    $"来源图片为 {oriented.Width}×{oriented.Height} 像素，超过服务端解码资源 ceiling " +
                    $"{NoteDerivedLimits.MaxImageProcessingPixels} 像素");
            return BuildViews(sourceContentType, sourceBytes, null,
                oriented, oriented.Width, oriented.Height, origin, null, capabilities);
        }
        catch (NoteDerivedImageAdaptationException) { throw; }
        catch (Exception error) when (error is IOException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException or
            FormatException or OverflowException or IndexOutOfRangeException)
        {
            throw new NoteDerivedImageAdaptationException("image_processing_failed",
                "图片解码或适配失败：" + error.Message);
        }
    }

    private static NoteDerivedImageAdaptation BuildViews(string sourceContentType,
        byte[] sourceBytes, string? inkJson,
        SKBitmap oriented, int sourceWidth, int sourceHeight, SKEncodedOrigin origin,
        JsonElement? ink, AiModelInputCapabilityDto capabilities)
    {
        var maxPixels = capabilities.MaxImagePixels!.Value;
        var maxBase64PayloadBytes = capabilities.MaxBase64ImagePayloadBytes!.Value;
        var sourceSha256 = Digest(sourceBytes);
        var inkRevisionSha256 = inkJson is null ? null :
            Digest(Encoding.UTF8.GetBytes(inkJson));
        var sourceFitsModel = ink is null &&
            capabilities.ImageMediaTypes.Contains(sourceContentType,
                StringComparer.Ordinal) && origin == SKEncodedOrigin.TopLeft &&
            (long)sourceWidth * sourceHeight <= maxPixels &&
            AiVisionMaterialService.Base64PayloadByteCount(sourceBytes.LongLength) <=
                maxBase64PayloadBytes;
        if (sourceFitsModel)
        {
            var whole = CreateView("whole", "whole", 0, 0, sourceWidth, sourceHeight,
                sourceWidth, sourceHeight, sourceContentType, sourceBytes, capabilities,
                sourceSha256, inkRevisionSha256);
            return new(sourceWidth, sourceHeight, origin.ToString(),
                [new(whole, sourceBytes)]);
        }

        var outputContentType = SelectOutputContentType(sourceContentType,
            capabilities.ImageMediaTypes);
        if ((long)sourceWidth * sourceHeight <= maxPixels)
        {
            var wholeBytes = RenderView(oriented, ink, 0, 0, sourceWidth,
                sourceHeight, sourceWidth, sourceHeight, outputContentType);
            if (AiVisionMaterialService.Base64PayloadByteCount(wholeBytes.LongLength) <=
                maxBase64PayloadBytes)
            {
                var whole = CreateView("whole", "whole", 0, 0, sourceWidth,
                    sourceHeight, sourceWidth, sourceHeight, outputContentType,
                    wholeBytes, capabilities, sourceSha256, inkRevisionSha256);
                return new(sourceWidth, sourceHeight, origin.ToString(),
                    [new(whole, wholeBytes)]);
            }
        }

        var overviewSize = FitWithinPixels(sourceWidth, sourceHeight, maxPixels);
        var (overviewWidth, overviewHeight, overviewBytes) = RenderOverviewWithinBudget(
            oriented, ink, sourceWidth, sourceHeight, overviewSize.Width,
            overviewSize.Height, outputContentType, maxBase64PayloadBytes);
        var views = new List<NoteDerivedAdaptedImageView>
        {
            new(CreateView("overview", "overview", 0, 0, sourceWidth, sourceHeight,
                overviewWidth, overviewHeight, outputContentType, overviewBytes,
                capabilities, sourceSha256, inkRevisionSha256), overviewBytes)
        };
        views.AddRange(BuildTilesWithinBudget(oriented, sourceWidth, sourceHeight,
            ink, outputContentType, maxPixels, maxBase64PayloadBytes,
            capabilities, sourceSha256, inkRevisionSha256));
        return new(sourceWidth, sourceHeight, origin.ToString(), views);
    }

    private static SKBitmap Decode(byte[] bytes, out SKEncodedOrigin origin)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            throw new NoteDerivedImageAdaptationException("image_decode_failed",
                "来源图片不是可识别的完整图像格式");
        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (width <= 0 || height <= 0 ||
            (long)width * height > NoteDerivedLimits.MaxImageProcessingPixels)
            throw new NoteDerivedImageAdaptationException("image_decode_resource_limit",
                $"编码图片尺寸 {width}×{height} 超过服务端解码资源 ceiling " +
                $"{NoteDerivedLimits.MaxImageProcessingPixels} 像素");
        var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null)
            throw new NoteDerivedImageAdaptationException("image_decode_failed",
                "来源图片无法完整解码");
        origin = codec.EncodedOrigin;
        return bitmap;
    }

    private static SKBitmap NormalizeOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        var swapsDimensions = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or
            SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var outputWidth = swapsDimensions ? source.Height : source.Width;
        var outputHeight = swapsDimensions ? source.Width : source.Height;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default => Matrix(1, 0, 0, 0, 1, 0),
            SKEncodedOrigin.TopRight => Matrix(-1, 0, source.Width, 0, 1, 0),
            SKEncodedOrigin.BottomRight => Matrix(-1, 0, source.Width, 0, -1, source.Height),
            SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, source.Height),
            SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
            SKEncodedOrigin.RightTop => Matrix(0, -1, source.Height, 1, 0, 0),
            SKEncodedOrigin.RightBottom => Matrix(0, -1, source.Height, -1, 0, source.Width),
            SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, source.Width),
            _ => throw new NoteDerivedImageAdaptationException("image_orientation_unsupported",
                $"图片方向元数据值 {origin} 不受支持")
        };

        var output = new SKBitmap(outputWidth, outputHeight,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.White);
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        return output;
    }

    private static SKMatrix Matrix(float scaleX, float skewX, float transX,
        float skewY, float scaleY, float transY) => new()
    {
        ScaleX = scaleX,
        SkewX = skewX,
        TransX = transX,
        SkewY = skewY,
        ScaleY = scaleY,
        TransY = transY,
        Persp0 = 0,
        Persp1 = 0,
        Persp2 = 1
    };

    private static string SelectOutputContentType(string source,
        IReadOnlyList<string> accepted)
    {
        if (accepted.Contains(source, StringComparer.Ordinal) && IsEncodable(source))
            return source;
        foreach (var mediaType in new[]
                 { "image/png", "image/jpeg", "image/webp", "image/bmp" })
            if (accepted.Contains(mediaType, StringComparer.Ordinal)) return mediaType;
        throw new NoteDerivedImageAdaptationException("image_transcode_unsupported",
            $"来源格式 {source} 超出所选模型单图预算，且没有可编码的模型兼容派生格式；保留原件并阻断本次图片输入");
    }

    private static bool IsEncodable(string contentType) => contentType is
        "image/png" or "image/jpeg" or "image/webp" or "image/bmp";

    private static (int Width, int Height, byte[] Bytes) RenderOverviewWithinBudget(
        SKBitmap source, JsonElement? ink, int sourceWidth, int sourceHeight,
        int width, int height, string contentType,
        long maxBase64PayloadBytes)
    {
        while (true)
        {
            var bytes = RenderView(source, ink, 0, 0, sourceWidth,
                sourceHeight, width, height, contentType);
            var base64Bytes = AiVisionMaterialService.Base64PayloadByteCount(bytes.LongLength);
            if (base64Bytes <= maxBase64PayloadBytes)
                return (width, height, bytes);
            if (width == 1 && height == 1)
                throw new NoteDerivedImageAdaptationException("image_base64_budget_unreachable",
                    "单图 Base64 cap 小于模型可用的最小整图总览编码尺寸");

            var scale = Math.Sqrt(maxBase64PayloadBytes / (double)base64Bytes);
            var nextWidth = Math.Max(1, (int)Math.Floor(width * scale));
            var nextHeight = Math.Max(1, (int)Math.Floor(height * scale));
            if (nextWidth == width && nextHeight == height)
            {
                if (width >= height && width > 1) nextWidth--;
                else if (height > 1) nextHeight--;
            }
            width = nextWidth;
            height = nextHeight;
        }
    }

    private static IReadOnlyList<NoteDerivedAdaptedImageView> BuildTilesWithinBudget(
        SKBitmap source, int sourceWidth, int sourceHeight, JsonElement? ink,
        string contentType, long maxPixels, long maxBase64PayloadBytes,
        AiModelInputCapabilityDto capabilities, string sourceSha256,
        string? inkRevisionSha256)
    {
        var tileSize = TileSize(sourceWidth, sourceHeight, maxPixels);
        if (tileSize.Width >= sourceWidth && tileSize.Height >= sourceHeight)
        {
            if (sourceWidth >= sourceHeight && sourceWidth > 1)
                tileSize.Width = Math.Max(1, sourceWidth / 2);
            else if (sourceHeight > 1)
                tileSize.Height = Math.Max(1, sourceHeight / 2);
            else
                throw new NoteDerivedImageAdaptationException("image_base64_budget_unreachable",
                    "单图 Base64 cap 小于覆盖源图片所需的最小裁片编码尺寸");
        }

        while (true)
        {
            var candidates = new List<(int X, int Y, int Width, int Height, byte[] Bytes)>();
            var overlapX = tileSize.Width > 1
                ? Math.Max(1, tileSize.Width / TileOverlapDenominator)
                : 0;
            var overlapY = tileSize.Height > 1
                ? Math.Max(1, tileSize.Height / TileOverlapDenominator)
                : 0;
            var xTileCount = TileStartCount(sourceWidth, tileSize.Width, overlapX);
            var yTileCount = TileStartCount(sourceHeight, tileSize.Height, overlapY);
            var tileCount = checked(xTileCount * yTileCount);
            if (tileCount + 1 > NoteDerivedLimits.MaxEvidenceSteps)
                throw new NoteDerivedImageAdaptationException("image_adaptation_resource_limit",
                    $"来源图片 {sourceWidth}×{sourceHeight} 需要 {tileCount} 张细节裁片及 1 张总览，" +
                    $"超过 PIM 单次派生计划的 {NoteDerivedLimits.MaxEvidenceSteps} 个证据步骤资源 ceiling；未截断或派发图片");

            var xStarts = TileStarts(sourceWidth, tileSize.Width, overlapX);
            var yStarts = TileStarts(sourceHeight, tileSize.Height, overlapY);
            foreach (var y in yStarts)
            foreach (var x in xStarts)
            {
                var width = Math.Min(tileSize.Width, sourceWidth - x);
                var height = Math.Min(tileSize.Height, sourceHeight - y);
                var bytes = RenderView(source, ink, x, y, width, height,
                    width, height, contentType);
                candidates.Add((x, y, width, height, bytes));
            }

            var largestBase64Payload = candidates.Max(candidate =>
                AiVisionMaterialService.Base64PayloadByteCount(candidate.Bytes.LongLength));
            if (largestBase64Payload <= maxBase64PayloadBytes)
            {
                return candidates.Select((candidate, index) =>
                {
                    var view = CreateView($"tile-{index + 1:D4}", "tile",
                        candidate.X, candidate.Y, candidate.Width, candidate.Height,
                        candidate.Width, candidate.Height, contentType, candidate.Bytes,
                        capabilities, sourceSha256, inkRevisionSha256);
                    return new NoteDerivedAdaptedImageView(view, candidate.Bytes);
                }).ToArray();
            }

            if (tileSize.Width == 1 && tileSize.Height == 1)
                throw new NoteDerivedImageAdaptationException("image_base64_budget_unreachable",
                    "单图 Base64 cap 小于模型可用的最小裁片编码尺寸");

            var scale = Math.Sqrt(maxBase64PayloadBytes /
                (double)largestBase64Payload);
            var nextWidth = Math.Max(1, (int)Math.Floor(tileSize.Width * scale));
            var nextHeight = Math.Max(1, (int)Math.Floor(tileSize.Height * scale));
            if (nextWidth == tileSize.Width && nextHeight == tileSize.Height)
            {
                if (tileSize.Width >= tileSize.Height && tileSize.Width > 1)
                    nextWidth--;
                else if (tileSize.Height > 1)
                    nextHeight--;
            }
            tileSize = (nextWidth, nextHeight);
        }
    }

    private static (int Width, int Height) FitWithinPixels(int width, int height, long maxPixels)
    {
        var scale = Math.Min(1d, Math.Sqrt(maxPixels / ((double)width * height)));
        var fittedWidth = Math.Max(1, (int)Math.Floor(width * scale));
        var fittedHeight = Math.Max(1, (int)Math.Floor(height * scale));
        while ((long)fittedWidth * fittedHeight > maxPixels)
        {
            if (fittedWidth >= fittedHeight) fittedWidth--;
            else fittedHeight--;
        }
        return (fittedWidth, fittedHeight);
    }

    private static (int Width, int Height) TileSize(int width, int height, long maxPixels)
    {
        var shortSideLimit = Math.Max(1, (int)Math.Floor(Math.Sqrt(maxPixels)));
        if (width <= shortSideLimit)
            return (width, Math.Max(1, (int)Math.Min(height, maxPixels / width)));
        if (height <= shortSideLimit)
            return (Math.Max(1, (int)Math.Min(width, maxPixels / height)), height);
        return (shortSideLimit, shortSideLimit);
    }

    private static IReadOnlyList<int> TileStarts(int length, int tileLength, int overlap)
    {
        if (length <= tileLength) return [0];
        var step = Math.Max(1, tileLength - overlap);
        var starts = new List<int> { 0 };
        while (starts[^1] + tileLength < length)
        {
            var next = Math.Min(starts[^1] + step, length - tileLength);
            if (next <= starts[^1]) break;
            starts.Add(next);
        }
        return starts;
    }

    private static long TileStartCount(int length, int tileLength, int overlap)
    {
        if (length <= tileLength) return 1;
        var step = Math.Max(1, tileLength - overlap);
        var remaining = length - tileLength;
        return 1 + ((long)remaining + step - 1) / step;
    }

    private static byte[] RenderView(SKBitmap source, JsonElement? ink, int x, int y,
        int width, int height, int outputWidth,
        int outputHeight, string contentType)
    {
        if (ink is { } document)
            return NoteDerivedInkRenderer.Render(document, x, y, width, height,
                outputWidth, outputHeight, contentType);

        using var output = new SKBitmap(outputWidth, outputHeight,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(output))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(source,
                new SKRect(x, y, x + width, y + height),
                new SKRect(0, 0, outputWidth, outputHeight), paint);
            canvas.Flush();
        }
        return Encode(output, contentType);
    }

    private static JsonElement? ParseInk(string? inkJson)
    {
        if (inkJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(inkJson);
            var ink = document.RootElement;
            if (ink.ValueKind != JsonValueKind.Object ||
                !ink.TryGetProperty("width", out var width) ||
                !ink.TryGetProperty("height", out var height) ||
                !ink.TryGetProperty("strokes", out var strokes) ||
                strokes.ValueKind != JsonValueKind.Array)
                throw new NoteDerivedImageAdaptationException("ink_vector_invalid",
                    "固定笔迹修订缺少画布尺寸或笔画数据");
            _ = PixelDimension(width.GetDouble());
            _ = PixelDimension(height.GetDouble());
            return ink.Clone();
        }
        catch (NoteDerivedImageAdaptationException) { throw; }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or
            InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            throw new NoteDerivedImageAdaptationException("ink_vector_invalid",
                "固定笔迹修订 JSON 或画布尺寸无效：" + error.Message);
        }
    }

    private static bool MatchesUniformPreviewScale(int previewWidth, int previewHeight,
        int vectorWidth, int vectorHeight)
    {
        var smallestScale = Math.Max((previewWidth - 1d) / vectorWidth,
            (previewHeight - 1d) / vectorHeight);
        var largestScale = Math.Min((double)previewWidth / vectorWidth,
            (double)previewHeight / vectorHeight);
        return smallestScale <= largestScale;
    }

    private static NoteDerivedImageView CreateView(string id, string kind, int x, int y,
        int regionWidth, int regionHeight, int outputWidth, int outputHeight,
        string contentType, byte[] bytes, AiModelInputCapabilityDto capabilities,
        string sourceSha256, string? inkRevisionSha256)
    {
        if ((long)outputWidth * outputHeight > capabilities.MaxImagePixels)
            throw new NoteDerivedImageAdaptationException("image_view_pixels_exceeded",
                $"派生视图 {id} 为 {outputWidth}×{outputHeight} 像素，超过模型像素预算");
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        long estimatedTokens;
        try
        {
            estimatedTokens = AiModelImageTokenEstimator.Estimate(
                capabilities.ImageTokenEstimatorId!, outputWidth, outputHeight);
        }
        catch (ArgumentException error)
        {
            throw new NoteDerivedImageAdaptationException("image_token_estimator_unsupported",
                "所选模型图片 token 估值器没有对应的可执行版本：" + error.Message);
        }
        return new(id, kind, x, y, regionWidth, regionHeight, outputWidth,
            outputHeight, contentType, bytes.LongLength, sha256,
            capabilities.ImageTokenEstimatorId!, estimatedTokens, sourceSha256,
            inkRevisionSha256, PolicyRevision);
    }

    private static int PixelDimension(double value)
    {
        if (!double.IsFinite(value) || value <= 0 || value > int.MaxValue)
            throw new NoteDerivedImageAdaptationException("ink_vector_invalid",
                "固定笔迹修订画布尺寸无效");
        return (int)Math.Ceiling(value);
    }

    private static byte[] Encode(SKBitmap bitmap, string contentType)
    {
        var format = contentType switch
        {
            "image/png" => SKEncodedImageFormat.Png,
            "image/jpeg" => SKEncodedImageFormat.Jpeg,
            "image/webp" => SKEncodedImageFormat.Webp,
            "image/bmp" => SKEncodedImageFormat.Bmp,
            _ => throw new NoteDerivedImageAdaptationException("image_transcode_unsupported",
                $"服务器无法编码所需的模型图片格式 {contentType}")
        };
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, 100);
        if (encoded is null)
            throw new NoteDerivedImageAdaptationException("image_transcode_failed",
                $"无法将派生图片编码为 {contentType}");
        return encoded.ToArray();
    }

    private static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
