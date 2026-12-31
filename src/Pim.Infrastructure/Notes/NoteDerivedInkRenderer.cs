using System.Text.Json;
using SkiaSharp;

namespace Pim.Infrastructure.Notes;

internal static class NoteDerivedInkRenderer
{
    private const string DefaultStrokeColor = "#263b85";
    private const double DefaultStrokeWidth = 2.5;

    internal static byte[] Render(JsonElement ink, int regionX, int regionY,
        int regionWidth, int regionHeight, int outputWidth, int outputHeight,
        string contentType)
    {
        using var bitmap = new SKBitmap(outputWidth, outputHeight,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            canvas.SetMatrix(new SKMatrix
            {
                ScaleX = outputWidth / (float)regionWidth,
                SkewX = 0,
                TransX = -regionX * outputWidth / (float)regionWidth,
                SkewY = 0,
                ScaleY = outputHeight / (float)regionHeight,
                TransY = -regionY * outputHeight / (float)regionHeight,
                Persp0 = 0,
                Persp1 = 0,
                Persp2 = 1
            });

            var strokes = ink.GetProperty("strokes");
            var styles = ink.TryGetProperty("strokeStyles", out var styleArray)
                ? styleArray
                : default;
            var strokeIndex = 0;
            foreach (var stroke in strokes.EnumerateArray())
            {
                var style = styles.ValueKind == JsonValueKind.Array
                    ? styles[strokeIndex]
                    : default;
                var colorText = OptionalString(stroke, "color") ??
                    OptionalString(style, "color") ?? DefaultStrokeColor;
                var width = OptionalNumber(stroke, "width") ??
                    OptionalNumber(style, "width") ?? DefaultStrokeWidth;
                var pressureEnabled = OptionalBoolean(stroke, "pressureEnabled") ??
                    OptionalBoolean(style, "pressureEnabled") ?? false;
                var points = stroke.GetProperty("points").EnumerateArray().ToArray();
                if (pressureEnabled)
                {
                    for (var pointIndex = 0; pointIndex < points.Length; pointIndex++)
                    {
                        DrawPressurePoint(canvas, points[pointIndex], colorText, width);
                        if (pointIndex > 0)
                            DrawPressureSegment(canvas, points[pointIndex - 1],
                                points[pointIndex], colorText, width);
                    }
                }
                else if (points.Length == 1)
                {
                    DrawPoint(canvas, points[0], colorText, width);
                }
                else
                {
                    for (var pointIndex = 1; pointIndex < points.Length; pointIndex++)
                        DrawSegment(canvas, points[pointIndex - 1], points[pointIndex],
                            colorText, width);
                }
                strokeIndex++;
            }
            canvas.Flush();
        }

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
        using var encoded = image.Encode(format,
            contentType == "image/jpeg" ? 95 : 100);
        if (encoded is null)
            throw new NoteDerivedImageAdaptationException("image_transcode_failed",
                $"无法从固定笔迹向量生成 {contentType} 图片");
        return encoded.ToArray();
    }

    private static void DrawPoint(SKCanvas canvas, JsonElement point,
        string colorText, double baseWidth)
    {
        var pressure = Pressure(point);
        if (pressure <= 0) return;
        using var paint = Paint(colorText, baseWidth * pressure);
        canvas.DrawCircle((float)Number(point, "x"), (float)Number(point, "y"),
            paint.StrokeWidth / 2, paint);
    }

    private static void DrawSegment(SKCanvas canvas, JsonElement start, JsonElement end,
        string colorText, double baseWidth)
    {
        var pressure = (Pressure(start) + Pressure(end)) / 2;
        if (pressure <= 0) return;
        using var paint = Paint(colorText, baseWidth * pressure);
        canvas.DrawLine((float)Number(start, "x"), (float)Number(start, "y"),
            (float)Number(end, "x"), (float)Number(end, "y"), paint);
    }

    private static void DrawPressurePoint(SKCanvas canvas, JsonElement point,
        string colorText, double baseWidth)
    {
        using var paint = new SKPaint
        {
            Color = SKColor.Parse(colorText),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };
        canvas.DrawCircle((float)Number(point, "x"), (float)Number(point, "y"),
            (float)PressureRadius(baseWidth, Pressure(point)), paint);
    }

    private static void DrawPressureSegment(SKCanvas canvas, JsonElement start,
        JsonElement end, string colorText, double baseWidth)
    {
        var startX = Number(start, "x");
        var startY = Number(start, "y");
        var endX = Number(end, "x");
        var endY = Number(end, "y");
        var deltaX = endX - startX;
        var deltaY = endY - startY;
        var distance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
        if (distance <= double.Epsilon) return;
        var normalX = -deltaY / distance;
        var normalY = deltaX / distance;
        var startRadius = PressureRadius(baseWidth, Pressure(start));
        var endRadius = PressureRadius(baseWidth, Pressure(end));
        using var path = new SKPath();
        path.MoveTo((float)(startX + normalX * startRadius),
            (float)(startY + normalY * startRadius));
        path.LineTo((float)(endX + normalX * endRadius),
            (float)(endY + normalY * endRadius));
        path.LineTo((float)(endX - normalX * endRadius),
            (float)(endY - normalY * endRadius));
        path.LineTo((float)(startX - normalX * startRadius),
            (float)(startY - normalY * startRadius));
        path.Close();
        using var paint = new SKPaint
        {
            Color = SKColor.Parse(colorText),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };
        canvas.DrawPath(path, paint);
    }

    private static double PressureRadius(double baseWidth, double pressure) =>
        baseWidth * (0.4 + 1.2 * Math.Clamp(pressure, 0, 1)) / 2;

    private static SKPaint Paint(string colorText, double width) => new()
    {
        Color = SKColor.Parse(colorText),
        Style = SKPaintStyle.Stroke,
        StrokeWidth = (float)Math.Max(width, 0.1),
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
        IsAntialias = true
    };

    private static double Pressure(JsonElement point) =>
        OptionalNumber(point, "pressure") ?? 1;

    private static double Number(JsonElement value, string name) =>
        value.GetProperty(name).GetDouble();

    private static string? OptionalString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static double? OptionalNumber(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var parsed)
            ? parsed
            : null;

    private static bool? OptionalBoolean(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) &&
        property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : null;
}
