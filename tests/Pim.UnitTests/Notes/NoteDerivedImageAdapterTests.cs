using System.Buffers.Binary;
using System.Text.Json;
using Pim.Infrastructure.Notes;
using SkiaSharp;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedImageAdapterTests
{
    [Fact]
    public void EncodedSourceAboveTheBase64LimitUsesBoundedOverlappingViews()
    {
        const int sourceWidth = 80;
        const int sourceHeight = 60;
        const long maxBase64PayloadBytes = 8_000;
        var source = CreateDetailedPng(sourceWidth, sourceHeight);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxImagePixels = 1_000_000,
            MaxBase64ImagePayloadBytes = maxBase64PayloadBytes
        };

        Assert.True(Base64PayloadByteCount(source.LongLength) > maxBase64PayloadBytes);

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/png",
            source, null, capabilities);

        Assert.Equal(sourceWidth, adaptation.WidthPixels);
        Assert.Equal(sourceHeight, adaptation.HeightPixels);
        Assert.Equal("overview", adaptation.Views[0].View.Kind);
        var tiles = adaptation.Views.Where(view => view.View.Kind == "tile").ToArray();
        Assert.True(tiles.Length > 1);
        Assert.Equal(Enumerable.Range(1, tiles.Length)
            .Select(index => $"tile-{index:D4}"),
            tiles.Select(tile => tile.View.ViewId));
        Assert.All(adaptation.Views, view =>
            Assert.True(Base64PayloadByteCount(view.Bytes.LongLength) <= maxBase64PayloadBytes));

        var covered = new bool[sourceHeight, sourceWidth];
        foreach (var tile in tiles)
        {
            var receipt = tile.View;
            for (var y = receipt.RegionY; y < receipt.RegionY + receipt.RegionHeight; y++)
            for (var x = receipt.RegionX; x < receipt.RegionX + receipt.RegionWidth; x++)
                covered[y, x] = true;
        }
        Assert.All(covered.Cast<bool>(), Assert.True);
        Assert.All(tiles, tile => Assert.Contains(tiles, other =>
            other != tile && RegionsOverlap(tile.View, other.View)));
    }

    [Fact]
    public void InkAdaptationRerendersFromTheFrozenVectorAndBindsPreviewIdentity()
    {
        const string frozenInk = """
            {"width":32,"height":24,"strokes":[{"color":"#202020","width":2,"pressureEnabled":false,"points":[{"x":4,"y":12,"pressure":1},{"x":28,"y":12,"pressure":1}]}]}
            """;
        using var document = JsonDocument.Parse(frozenInk);
        var preview = NoteDerivedInkRenderer.Render(document.RootElement,
            0, 0, 32, 24, 32, 24, "image/png");
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxImagePixels = 400
        };

        var adaptation = NoteDerivedImageAdapter.Build("InkPreview", "image/png",
            preview, frozenInk, capabilities);

        Assert.Equal(32, adaptation.WidthPixels);
        Assert.Equal(24, adaptation.HeightPixels);
        Assert.Contains(adaptation.Views, view => view.View.Kind == "overview");
        Assert.Contains(adaptation.Views, view => view.View.Kind == "tile");
        Assert.All(adaptation.Views, view =>
        {
            Assert.True((long)view.View.WidthPixels * view.View.HeightPixels <=
                capabilities.MaxImagePixels!.Value);
            Assert.True(Base64PayloadByteCount(view.Bytes.LongLength) <=
                capabilities.MaxBase64ImagePayloadBytes!.Value);
            Assert.Equal(NoteDerivedFixture.Digest(preview), view.View.SourceSha256);
            Assert.Equal(NoteMaterialManifestValidator.Hash(frozenInk),
                view.View.InkRevisionSha256);
            Assert.Equal(NoteDerivedImageAdapter.PolicyRevision,
                view.View.AdapterPolicyRevision);
            Assert.Equal(NoteDerivedInkRenderer.Render(document.RootElement,
                view.View.RegionX, view.View.RegionY, view.View.RegionWidth,
                view.View.RegionHeight, view.View.WidthPixels,
                view.View.HeightPixels, view.View.ContentType), view.Bytes);
        });
    }

    [Fact]
    public void ScaledInkPreviewIsAcceptedAndTheFrozenVectorIsRerenderedAtCanvasSize()
    {
        const string frozenInk = """
            {"width":640,"height":360,"strokes":[]}
            """;
        using var document = JsonDocument.Parse(frozenInk);
        var preview = NoteDerivedInkRenderer.Render(document.RootElement,
            0, 0, 640, 360, 320, 180, "image/png");

        var adaptation = NoteDerivedImageAdapter.Build("InkPreview", "image/png",
            preview, frozenInk, NoteDerivedFixture.SyntheticCapabilities);

        var view = Assert.Single(adaptation.Views);
        Assert.Equal(640, adaptation.WidthPixels);
        Assert.Equal(360, adaptation.HeightPixels);
        Assert.Equal(640, view.View.WidthPixels);
        Assert.Equal(360, view.View.HeightPixels);
        Assert.Equal(NoteDerivedFixture.Digest(preview), view.View.SourceSha256);
        Assert.Equal(NoteMaterialManifestValidator.Hash(frozenInk),
            view.View.InkRevisionSha256);
        Assert.Equal(NoteDerivedInkRenderer.Render(document.RootElement,
            0, 0, 640, 360, 640, 360, "image/png"), view.Bytes);
        Assert.NotEqual(NoteDerivedFixture.Digest(preview), view.View.Sha256);
    }

    [Fact]
    public void InkCanvasAboveTheServerRenderingCeilingIsReportedBeforeRendering()
    {
        const string frozenInk = """
            {"width":5000,"height":5000,"strokes":[]}
            """;
        var preview = NoteDerivedFixture.CreateRgbaPng(5, 5, 255, 255, 255, 255);

        var error = Assert.Throws<NoteDerivedImageAdaptationException>(() =>
            NoteDerivedImageAdapter.Build("InkPreview", "image/png",
                preview, frozenInk, NoteDerivedFixture.SyntheticCapabilities));

        Assert.Equal("ink_render_resource_limit", error.Code);
    }

    [Fact]
    public void WebpPhotoIsTranscodedWhenTheSelectedProfileAcceptsPngOnly()
    {
        var source = CreateWebp();
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/png"]
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/webp",
            source, null, capabilities);

        var view = Assert.Single(adaptation.Views);
        Assert.Equal("image/png", view.View.ContentType);
        Assert.NotEqual(NoteDerivedFixture.Digest(source), view.View.Sha256);
        Assert.Equal(NoteDerivedFixture.Digest(source), view.View.SourceSha256);
        using var decoded = SKBitmap.Decode(view.Bytes) ??
            throw new InvalidDataException("The transcoded image did not decode");
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
    }

    [Fact]
    public void PixelOversizedPngCanBeAdaptedToJpegWhenPngAndBmpAreUnsupported()
    {
        var source = CreateDetailedPng(120, 80);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/jpeg", "image/webp"],
            MaxImagePixels = 4_000
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/png",
            source, null, capabilities);

        Assert.Equal(120, adaptation.WidthPixels);
        Assert.Equal(80, adaptation.HeightPixels);
        Assert.Contains(adaptation.Views, view => view.View.Kind == "overview");
        Assert.Contains(adaptation.Views, view => view.View.Kind == "tile");
        Assert.All(adaptation.Views, view =>
        {
            Assert.Equal("image/jpeg", view.View.ContentType);
            Assert.NotEqual(NoteDerivedFixture.Digest(source), view.View.Sha256);
            Assert.Equal(NoteDerivedFixture.Digest(source), view.View.SourceSha256);
            Assert.True((long)view.View.WidthPixels * view.View.HeightPixels <=
                capabilities.MaxImagePixels!.Value);
            using var decoded = SKBitmap.Decode(view.Bytes) ??
                throw new InvalidDataException("The JPEG-derived image did not decode");
            Assert.Equal(view.View.WidthPixels, decoded.Width);
            Assert.Equal(view.View.HeightPixels, decoded.Height);
        });
    }

    [Fact]
    public void PixelAdaptationKeepsAnAcceptedWebpFormatForOverviewAndTiles()
    {
        var source = CreateWebp(1500, 1000);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/png", "image/webp"],
            MaxImagePixels = 1_000_000
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/webp",
            source, null, capabilities);

        Assert.Equal(new[] { "overview", "tile", "tile" },
            adaptation.Views.Select(view => view.View.Kind));
        Assert.All(adaptation.Views, view => Assert.Equal("image/webp",
            view.View.ContentType));
    }

    [Fact]
    public void JpegSourceCanBeAdaptedToWebpOnlyProfileForOrientationAndPixelBudget()
    {
        var source = CreateJpegWithRightTopOrientation();
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/webp"],
            MaxImagePixels = 5_000
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/jpeg",
            source, null, capabilities);

        Assert.Equal(150, adaptation.WidthPixels);
        Assert.Equal(100, adaptation.HeightPixels);
        Assert.Equal("RightTop", adaptation.EncodedOrigin);
        Assert.Contains(adaptation.Views, view => view.View.Kind == "overview");
        Assert.Contains(adaptation.Views, view => view.View.Kind == "tile");
        Assert.All(adaptation.Views, view =>
        {
            Assert.Equal("image/webp", view.View.ContentType);
            Assert.NotEqual(NoteDerivedFixture.Digest(source), view.View.Sha256);
            Assert.Equal(NoteDerivedFixture.Digest(source), view.View.SourceSha256);
            Assert.True((long)view.View.WidthPixels * view.View.HeightPixels <=
                capabilities.MaxImagePixels!.Value);
            Assert.True(Base64PayloadByteCount(view.Bytes.LongLength) <=
                capabilities.MaxBase64ImagePayloadBytes!.Value);
            using var decoded = SKBitmap.Decode(view.Bytes) ??
                throw new InvalidDataException("The WebP-derived image did not decode");
            Assert.Equal(view.View.WidthPixels, decoded.Width);
            Assert.Equal(view.View.HeightPixels, decoded.Height);
        });
    }

    [Fact]
    public void OrientedPhotoCanBeAdaptedWhenTheModelOnlyAcceptsJpeg()
    {
        var source = CreateJpegWithRightTopOrientation();
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/jpeg"],
            MaxImagePixels = 5_000
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/jpeg",
            source, null, capabilities);

        Assert.Contains(adaptation.Views, view => view.View.Kind == "overview");
        Assert.Contains(adaptation.Views, view => view.View.Kind == "tile");
        Assert.All(adaptation.Views, view =>
        {
            Assert.Equal("image/jpeg", view.View.ContentType);
            Assert.True(Base64PayloadByteCount(view.Bytes.LongLength) <=
                capabilities.MaxBase64ImagePayloadBytes!.Value);
            using var decoded = SKBitmap.Decode(view.Bytes) ??
                throw new InvalidDataException("The JPEG-derived image did not decode");
            Assert.Equal(view.View.WidthPixels, decoded.Width);
            Assert.Equal(view.View.HeightPixels, decoded.Height);
        });
    }

    [Fact]
    public void InkCanBeRerenderedWhenTheModelOnlyAcceptsJpeg()
    {
        const string frozenInk = """
            {"width":64,"height":32,"strokes":[{"color":"#202020","width":2,"pressureEnabled":false,"points":[{"x":4,"y":12,"pressure":1},{"x":60,"y":12,"pressure":1}]}]}
            """;
        using var document = JsonDocument.Parse(frozenInk);
        var preview = NoteDerivedInkRenderer.Render(document.RootElement,
            0, 0, 64, 32, 64, 32, "image/png");
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/jpeg"],
            MaxImagePixels = 1_000
        };

        var adaptation = NoteDerivedImageAdapter.Build("InkPreview", "image/png",
            preview, frozenInk, capabilities);

        Assert.All(adaptation.Views, view => Assert.Equal("image/jpeg",
            view.View.ContentType));
    }

    [Fact]
    public void ExifOrientationRotatesTheModelViewAndPreservesItsSourceIdentity()
    {
        var source = CreateJpegWithRightTopOrientation();
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ImageMediaTypes = ["image/png"]
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/jpeg",
            source, null, capabilities);

        Assert.Equal(150, adaptation.WidthPixels);
        Assert.Equal(100, adaptation.HeightPixels);
        Assert.Equal("RightTop", adaptation.EncodedOrigin);
        var view = Assert.Single(adaptation.Views);
        Assert.Equal(NoteDerivedFixture.Digest(source), view.View.SourceSha256);
        Assert.Equal("image/png", view.View.ContentType);
        using var decoded = SKBitmap.Decode(view.Bytes) ??
            throw new InvalidDataException("The oriented image did not decode");
        Assert.Equal(150, decoded.Width);
        Assert.Equal(100, decoded.Height);
        Assert.True(decoded.GetPixel(25, 50).Blue > decoded.GetPixel(25, 50).Red);
        Assert.True(decoded.GetPixel(125, 50).Red > decoded.GetPixel(125, 50).Blue);
    }

    [Fact]
    public void OversizedPhotoGetsOverviewAndOverlappingTilesWithinModelPixelBudget()
    {
        var source = NoteDerivedFixture.CreateRgbaPng(1500, 1000, 40, 80, 120, 255);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxImagePixels = 1_000_000
        };

        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/png",
            source, null, capabilities);

        Assert.Equal(1500, adaptation.WidthPixels);
        Assert.Equal(1000, adaptation.HeightPixels);
        Assert.Equal(new[] { "overview", "tile", "tile" },
            adaptation.Views.Select(view => view.View.Kind));
        Assert.All(adaptation.Views, view =>
            Assert.True((long)view.View.WidthPixels * view.View.HeightPixels <=
                capabilities.MaxImagePixels));
        var tiles = adaptation.Views.Where(view => view.View.Kind == "tile").ToArray();
        Assert.Equal(0, tiles[0].View.RegionX);
        Assert.Equal(500, tiles[1].View.RegionX);
        Assert.True(tiles[0].View.RegionX + tiles[0].View.RegionWidth >
            tiles[1].View.RegionX);
        Assert.All(adaptation.Views, view =>
            Assert.Equal(NoteDerivedFixture.Digest(source), view.View.SourceSha256));
    }

    [Fact]
    public void TileGridAboveThePimEvidenceResourceCeilingIsRejectedBeforeRenderingAllTiles()
    {
        var source = NoteDerivedFixture.CreateRgbaPng(40, 40, 40, 80, 120, 255);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxImagePixels = 1
        };

        var error = Assert.Throws<NoteDerivedImageAdaptationException>(() =>
            NoteDerivedImageAdapter.Build("Photo", "image/png",
                source, null, capabilities));

        Assert.Equal("image_adaptation_resource_limit", error.Code);
        Assert.Contains("PIM 单次派生计划", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DisabledPressureRendersTheSamePixelsForDifferentPointPressureValues()
    {
        const string lowPressure = """
            {"width":100,"height":100,"strokes":[{"width":12,"pressureEnabled":false,"points":[{"x":15,"y":50,"pressure":0.1},{"x":85,"y":50,"pressure":0.2}]},{"width":12,"pressureEnabled":false,"points":[{"x":50,"y":20,"pressure":0.1}]}]}
            """;
        const string highPressure = """
            {"width":100,"height":100,"strokes":[{"width":12,"pressureEnabled":false,"points":[{"x":15,"y":50,"pressure":0.8},{"x":85,"y":50,"pressure":0.9}]},{"width":12,"pressureEnabled":false,"points":[{"x":50,"y":20,"pressure":0.9}]}]}
            """;

        using var lowDocument = JsonDocument.Parse(lowPressure);
        using var highDocument = JsonDocument.Parse(highPressure);
        var lowPreview = NoteDerivedInkRenderer.Render(lowDocument.RootElement,
            0, 0, 100, 100, 100, 100, "image/png");
        var highPreview = NoteDerivedInkRenderer.Render(highDocument.RootElement,
            0, 0, 100, 100, 100, 100, "image/png");

        Assert.Equal(lowPreview, highPreview);
    }

    private static byte[] CreateWebp(int width = 2, int height = 2)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(new SKColor(41, 127, 209));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Webp, 100);
        return encoded?.ToArray() ??
            throw new InvalidOperationException("The WebP fixture could not be encoded");
    }

    private static byte[] CreateDetailedPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        var state = 0x51A7C39D;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            state = unchecked(state * 1_664_525 + 1_013_904_223);
            bitmap.SetPixel(x, y, new SKColor(
                (byte)(state >> 24), (byte)(state >> 16), (byte)(state >> 8), 255));
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray() ??
            throw new InvalidOperationException("The detailed PNG fixture could not be encoded");
    }

    private static long Base64PayloadByteCount(long bytes) => ((bytes + 2) / 3) * 4;

    private static bool RegionsOverlap(NoteDerivedImageView left, NoteDerivedImageView right) =>
        Math.Min(left.RegionX + left.RegionWidth, right.RegionX + right.RegionWidth) >
            Math.Max(left.RegionX, right.RegionX) &&
        Math.Min(left.RegionY + left.RegionHeight, right.RegionY + right.RegionHeight) >
            Math.Max(left.RegionY, right.RegionY);

    private static byte[] CreateJpegWithRightTopOrientation()
    {
        const int width = 100;
        const int height = 150;
        using var bitmap = new SKBitmap(width, height);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            bitmap.SetPixel(x, y, y < height / 2 ? SKColors.Red : SKColors.Blue);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 100);
        var jpeg = encoded?.ToArray() ??
            throw new InvalidOperationException("The JPEG fixture could not be encoded");

        var payload = new byte[32];
        "Exif\0\0"u8.CopyTo(payload);
        var tiff = payload.AsSpan(6);
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff[2..], 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff[4..], 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff[8..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff[10..], 0x0112);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff[12..], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff[14..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff[18..], 6);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff[22..], 0);

        var segment = new byte[payload.Length + 4];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2),
            checked((ushort)(payload.Length + 2)));
        payload.CopyTo(segment.AsSpan(4));

        var result = new byte[jpeg.Length + segment.Length];
        jpeg.AsSpan(0, 2).CopyTo(result);
        segment.CopyTo(result.AsSpan(2));
        jpeg.AsSpan(2).CopyTo(result.AsSpan(2 + segment.Length));
        return result;
    }
}
