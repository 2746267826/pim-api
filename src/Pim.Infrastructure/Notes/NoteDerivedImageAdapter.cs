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
    internal const string PolicyRevision = "note-image-adaptation-v3";
    private const int TileOverlapDenominator = 5;
    private const int InkRenderScale = 2;
    private const int JpegQuality = 95;

    internal static NoteDerivedImageAdaptation Build(
        string sourceKind,
        string sourceContentType,
        byte[] sourceBytes,
        string? inkJson,
        AiModelInputCapabilityDto capabilities)
    {
        if (capabilities.Status != "documented" ||
            capabilities.MaxImagePixels is not > 0 ||
            capabilities.ImageMediaTypes.Count == 0 ||
            string.IsNullOrWhiteSpace(capabilities.ImageTokenEstimatorId))
            throw new NoteDerivedImageAdaptationException("model_image_budget_unknown",
                "所选模型没有可执行且可核验的图片格式、像素或 token 估值能力");

        if (sourceKind == "InkPreview")
        {
            var ink = ParseInk(inkJson);
            if (ink is null)
                throw new NoteDerivedImageAdaptationException("ink_vector_missing",
                    "手写预览没有绑定到固定 note.json 中的同一笔迹修订");
            var width = PixelDimension(ink.Value.GetProperty("width").GetDouble());
            var height = PixelDimension(ink.Value.GetProperty("height").GetDouble());
            try
            {
                using var preview = Decode(sourceBytes, out var previewOrigin);
                if (preview.Width != width || preview.Height != height ||
                    previewOrigin is not (SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default))
                    throw new NoteDerivedImageAdaptationException("ink_preview_vector_mismatch",
                        $"手写预览为 {preview.Width}×{preview.Height} 像素，固定笔迹修订画布为 {width}×{height}，无法核对画布身份");
                return BuildViews(sourceKind, sourceContentType, sourceBytes, inkJson, ink, null,
                    width, height, SKEncodedOrigin.TopLeft, capabilities);
            }
            catch (NoteDerivedImageAdaptationException) { throw; }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or
                InvalidOperationException or ArgumentException or FormatException or
                OverflowException or IndexOutOfRangeException)
            {
                throw new NoteDerivedImageAdaptationException("ink_render_failed",
                    "固定笔迹修订无法生成模型图片：" + error.Message);
            }
        }

        if (sourceKind != "Photo")
            throw new NoteDerivedImageAdaptationException("image_kind_invalid",
                $"无法适配图片材料类型 {sourceKind}");

        try
        {
            using var decoded = Decode(sourceBytes, out var origin);
            using var oriented = NormalizeOrientation(decoded, origin);
            if ((long)oriented.Width * oriented.Height >
                NoteDerivedLimits.MaxDecodedImagePixels)
                throw new NoteDerivedImageAdaptationException("image_decode_resource_limit",
                    $"来源图片为 {oriented.Width}×{oriented.Height} 像素，超过服务端解码资源 ceiling " +
                    $"{NoteDerivedLimits.MaxDecodedImagePixels} 像素");
            return BuildViews(sourceKind, sourceContentType, sourceBytes, null, null,
                oriented, oriented.Width, oriented.Height, origin, capabilities);
        }
        catch (NoteDerivedImageAdaptationException) { throw; }
        catch (Exception error) when (error is IOException or InvalidOperationException or
            ArgumentException or OverflowException)
        {
            throw new NoteDerivedImageAdaptationException("image_processing_failed",
                "照片解码或适配失败：" + error.Message);
        }
    }

    private static NoteDerivedImageAdaptation BuildViews(string sourceKind,
        string sourceContentType, byte[] sourceBytes, string? inkJson, JsonElement? ink,
        SKBitmap? oriented, int sourceWidth, int sourceHeight, SKEncodedOrigin origin,
        AiModelInputCapabilityDto capabilities)
    {
        var maxPixels = capabilities.MaxImagePixels!.Value;
        var inkSource = inkJson is not null;
        var isOversized = (long)sourceWidth * sourceHeight > maxPixels;
        var needsDerivedPixels = inkSource || origin != SKEncodedOrigin.TopLeft || isOversized;
        var outputContentType = SelectOutputContentType(sourceContentType,
            capabilities.ImageMediaTypes, allowSource: !needsDerivedPixels);
        var sourceSha256 = Digest(sourceBytes);
        var inkRevisionSha256 = inkJson is null ? null :
            Digest(Encoding.UTF8.GetBytes(inkJson));
        var views = new List<NoteDerivedAdaptedImageView>();

        if (!isOversized)
        {
            var scale = inkSource
                ? Math.Min(InkRenderScale, Math.Sqrt(maxPixels /
                    ((double)sourceWidth * sourceHeight)))
                : 1d;
            var outputWidth = Math.Max(1, (int)Math.Floor(sourceWidth * scale));
            var outputHeight = Math.Max(1, (int)Math.Floor(sourceHeight * scale));
            var viewBytes = !inkSource && sourceContentType == outputContentType &&
                origin == SKEncodedOrigin.TopLeft
                ? sourceBytes
                : RenderView(oriented, inkJson, ink, 0, 0, sourceWidth, sourceHeight,
                    outputWidth, outputHeight, outputContentType);
            views.Add(new(CreateView("whole", "whole", 0, 0, sourceWidth, sourceHeight,
                outputWidth, outputHeight, outputContentType, viewBytes, capabilities,
                sourceSha256, inkRevisionSha256), viewBytes));
        }
        else
        {
            var overviewSize = FitWithinPixels(sourceWidth, sourceHeight, maxPixels);
            var overviewBytes = RenderView(oriented, inkJson, ink, 0, 0, sourceWidth,
                sourceHeight, overviewSize.Width, overviewSize.Height, outputContentType);
            views.Add(new(CreateView("overview", "overview", 0, 0, sourceWidth,
                sourceHeight, overviewSize.Width, overviewSize.Height, outputContentType,
                overviewBytes, capabilities, sourceSha256, inkRevisionSha256), overviewBytes));

            var tileSize = TileSize(sourceWidth, sourceHeight, maxPixels);
            var overlapX = Math.Max(1, tileSize.Width / TileOverlapDenominator);
            var overlapY = Math.Max(1, tileSize.Height / TileOverlapDenominator);
            var xStarts = TileStarts(sourceWidth, tileSize.Width, overlapX);
            var yStarts = TileStarts(sourceHeight, tileSize.Height, overlapY);
            var tileIndex = 0;
            foreach (var y in yStarts)
            foreach (var x in xStarts)
            {
                var width = Math.Min(tileSize.Width, sourceWidth - x);
                var height = Math.Min(tileSize.Height, sourceHeight - y);
                var tileBytes = RenderView(oriented, inkJson, ink, x, y, width,
                    height, width, height, outputContentType);
                views.Add(new(CreateView($"tile-{++tileIndex:D4}", "tile", x, y, width,
                    height, width, height, outputContentType, tileBytes, capabilities,
                    sourceSha256, inkRevisionSha256), tileBytes));
            }
        }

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
            (long)width * height > NoteDerivedLimits.MaxDecodedImagePixels)
            throw new NoteDerivedImageAdaptationException("image_decode_resource_limit",
                $"编码图片尺寸 {width}×{height} 超过服务端解码资源 ceiling " +
                $"{NoteDerivedLimits.MaxDecodedImagePixels} 像素");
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
        IReadOnlyList<string> accepted, bool allowSource)
    {
        if (accepted.Contains(source, StringComparer.Ordinal) &&
            (allowSource || source is "image/png" or "image/jpeg" or "image/webp" or "image/bmp"))
            return source;
        foreach (var mediaType in new[] { "image/png", "image/jpeg", "image/webp", "image/bmp" })
            if (accepted.Contains(mediaType, StringComparer.Ordinal)) return mediaType;
        throw new NoteDerivedImageAdaptationException("image_transcode_unsupported",
            $"所选模型没有服务器可生成的兼容图片格式，来源格式为 {source}");
    }

    private static (int Width, int Height) FitWithinPixels(int width, int height, long maxPixels)
    {
        var scale = Math.Sqrt(maxPixels / ((double)width * height));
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

    private static byte[] RenderView(SKBitmap? source, string? inkJson,
        JsonElement? ink, int x, int y, int width, int height, int outputWidth,
        int outputHeight, string contentType)
    {
        if (inkJson is not null && ink is { } document)
            return NoteDerivedInkRenderer.Render(document, x, y, width, height,
                outputWidth, outputHeight, contentType);
        if (source is null)
            throw new NoteDerivedImageAdaptationException("image_source_missing",
                "照片解码后缺少方向归一化像素，无法生成模型视图");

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
        using var encoded = image.Encode(format, contentType == "image/jpeg" ? JpegQuality : 100);
        if (encoded is null)
            throw new NoteDerivedImageAdaptationException("image_transcode_failed",
                $"无法将派生图片编码为 {contentType}");
        return encoded.ToArray();
    }

    private static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
