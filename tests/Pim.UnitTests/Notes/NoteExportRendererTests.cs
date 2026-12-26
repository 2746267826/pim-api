using System.IO.Compression;
using System.Text;
using Pim.Infrastructure.Notes;
using SkiaSharp;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteExportRendererTests
{
    private static readonly Guid NoteId = Guid.Parse("b91e7d46-170b-4074-8970-4af663a3c149");
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8oKHBwMDAxMDAwMDAAAAP8gFEwVJxKAAAAABJRU5ErkJggg==");

    [Fact]
    public void MarkdownWithoutImagesReturnsCompleteMarkdownFile()
    {
        const string body = "# 本周总结\n\n保留完整段落和表格结构。";
        var file = NoteExportRenderer.Render(NoteId, "研究记录",
            "markdown", [Section("summary", "总结", body)], []);

        Assert.Equal("text/markdown; charset=utf-8", file.ContentType);
        Assert.Equal("note-b91e7d46170b407489704af663a3c149-export.md", file.FileName);
        var markdown = Encoding.UTF8.GetString(file.Bytes);
        Assert.Contains("# 研究记录", markdown);
        Assert.Contains("## 总结", markdown);
        Assert.Contains(body, markdown);
    }

    [Fact]
    public void MarkdownWithImagesReturnsRelativeResourceZipWithDeduplicatedAsset()
    {
        const string path = "assets/current-photo.png";
        var body = $"照片前文\n\n![课堂照片]({path})\n\n再次引用 ![同一照片]({path})";
        var file = NoteExportRenderer.Render(NoteId, "研究记录",
            "markdown", [Section("original", "原始笔记", body)],
            [new(path, "image/png", Png)]);

        Assert.Equal("application/zip", file.ContentType);
        Assert.Equal("note-b91e7d46170b407489704af663a3c149-markdown.zip", file.FileName);
        using var archive = OpenZip(file.Bytes);
        Assert.Equal(new[] { "assets/current-photo.png", "document.md" },
            archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        Assert.Equal(Png, ReadEntry(archive, path));
        var markdown = Encoding.UTF8.GetString(ReadEntry(archive, "document.md"));
        Assert.Equal(2, markdown.Split(path, StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void MarkdownImageSyntaxInsideCodeFenceIsNotTreatedAsAnImageResource()
    {
        var fence = new string((char)96, 3);
        var body = "示例：\n\n" + fence + "markdown\n" +
            "![这只是代码](assets/not-an-image.png)\n" + fence;
        var sections = new[] { Section("summary", "总结", body) };

        Assert.Empty(NoteExportRenderer.ImageReferences(sections));
        var file = NoteExportRenderer.Render(NoteId, "研究记录", "markdown", sections, []);
        Assert.Equal("text/markdown; charset=utf-8", file.ContentType);
        Assert.Contains("![这只是代码](assets/not-an-image.png)",
            Encoding.UTF8.GetString(file.Bytes));
    }

    [Fact]
    public void InlineMarkdownRemovalPreservesMathSubscriptsAndFormatsPlainEmphasis()
    {
        const string source = "公式 $x_i + y_j$ 与 _重点_，以及 \\(a_b\\) 保持可读。";

        var result = NoteExportRenderer.StripInlineMarkdown(source);

        Assert.Equal("公式 $x_i + y_j$ 与 重点，以及 \\(a_b\\) 保持可读。", result);
    }

    [Fact]
    public void VeryLongMarkdownTableRowRemainsEligibleForPageBreaking()
    {
        var source = "| " + string.Concat(Enumerable.Repeat("长单元格内容", 120)) + " |";
        var file = NoteExportRenderer.Render(NoteId, "研究记录", "pdf",
            [Section("overview", "概览", source)], []);

        Assert.Equal("application/pdf", file.ContentType);
        Assert.True(file.Bytes.Length > 1_000);
    }

    [Fact]
    public void OneShortPngReturnsSingleCroppedImage()
    {
        var file = NoteExportRenderer.Render(NoteId, "研究记录",
            "png", [Section("summary", "总结", "短内容")], []);

        Assert.Equal("image/png", file.ContentType);
        Assert.Equal("note-b91e7d46170b407489704af663a3c149-summary-001.png", file.FileName);
        using var image = SKBitmap.Decode(file.Bytes);
        Assert.NotNull(image);
        Assert.Equal(1200, image.Width);
        Assert.InRange(image.Height, 320, 600);
    }

    [Fact]
    public void MultipleLongPngSectionsReturnOrderedZipPagesWithNoteAndSectionNames()
    {
        var longBody = string.Join("\n\n", Enumerable.Range(1, 100)
            .Select(index => $"第 {index} 段：" + string.Concat(Enumerable.Repeat("长内容完整保留。", 10))));
        var file = NoteExportRenderer.Render(NoteId, "研究记录", "png",
            [Section("summary", "总结", longBody), Section("overview", "概览", "短内容")], []);

        Assert.Equal("application/zip", file.ContentType);
        using var archive = OpenZip(file.Bytes);
        var names = archive.Entries.Select(entry => entry.FullName).ToArray();
        Assert.True(names.Length > 2);
        Assert.Contains("note-b91e7d46170b407489704af663a3c149-summary-001.png", names);
        Assert.Contains("note-b91e7d46170b407489704af663a3c149-overview-001.png", names);
        var firstOverview = Array.FindIndex(names, name => name.Contains("-overview-", StringComparison.Ordinal));
        var lastSummary = Array.FindLastIndex(names, name => name.Contains("-summary-", StringComparison.Ordinal));
        Assert.True(firstOverview > lastSummary);
        foreach (var sectionName in new[] { "summary", "overview" })
        {
            var sectionPages = names.Where(name => name.Contains("-" + sectionName + "-",
                    StringComparison.Ordinal))
                .Select(name => int.Parse(name[(name.LastIndexOf('-') + 1)..^4],
                    System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(Enumerable.Range(1, sectionPages.Length), sectionPages);
        }
        foreach (var entry in archive.Entries)
        {
            using var image = SKBitmap.Decode(ReadEntry(archive, entry.FullName));
            Assert.NotNull(image);
            Assert.InRange(image.Height, 320, 1600);
        }
    }

    [Fact]
    public void LongPngTableRepeatsItsHeaderOnContinuationPages()
    {
        var rows = Enumerable.Range(1, 80)
            .Select(index => $"| 指标 {index} | 该行内容保持完整 | ");
        var markdown = string.Join("\n", new[] { "| 指标 | 说明 |", "| --- | --- |" }.Concat(rows));
        var file = NoteExportRenderer.Render(NoteId, "研究记录", "png",
            [Section("overview", "概览", markdown)], []);

        Assert.Equal("application/zip", file.ContentType);
        using var archive = OpenZip(file.Bytes);
        Assert.True(archive.Entries.Count >= 2);
        var firstBytes = ReadEntry(archive, archive.Entries[0].FullName);
        var continuationBytes = ReadEntry(archive, archive.Entries[1].FullName);
        using var firstPage = SKBitmap.Decode(firstBytes)
            ?? throw new InvalidDataException("First PNG page could not be decoded");
        using var continuationPage = SKBitmap.Decode(continuationBytes)
            ?? throw new InvalidDataException("Continuation PNG page could not be decoded");

        var firstHeaderBand = Enumerable.Range(190, 45)
            .SelectMany(y => Enumerable.Range(64, firstPage.Width - 128)
                .Select(x => firstPage.GetPixel(x, y)))
            .ToArray();
        var continuationHeaderBand = Enumerable.Range(190, 45)
            .SelectMany(y => Enumerable.Range(64, continuationPage.Width - 128)
                .Select(x => continuationPage.GetPixel(x, y)))
            .ToArray();

        Assert.Equal(firstPage.Width, continuationPage.Width);
        Assert.Equal(firstHeaderBand, continuationHeaderBand);
    }

    [Fact]
    public void PdfReturnsOneDirectPdfForSelectedSections()
    {
        var file = NoteExportRenderer.Render(NoteId, "研究记录", "pdf",
            [Section("summary", "总结", "总结内容"), Section("overview", "概览", "概览内容")], []);

        Assert.Equal("application/pdf", file.ContentType);
        Assert.Equal("note-b91e7d46170b407489704af663a3c149-export.pdf", file.FileName);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(file.Bytes, 0, 5));
        Assert.True(file.Bytes.Length > 1_000);
    }

    [Fact]
    public void InvalidImageBytesFailEvenWhenMarkdownIsTheRequestedFormat()
    {
        const string path = "assets/current-photo.png";
        var body = $"![课堂照片]({path})";

        Assert.Throws<InvalidDataException>(() => NoteExportRenderer.Render(NoteId, "研究记录",
            "markdown", [Section("original", "原始笔记", body)],
            [new(path, "image/png", Encoding.UTF8.GetBytes("not an image"))]));
    }

    [Fact]
    public void PartialTranscriptKeepsTimeRangesSpeakerTextAndPendingSegmentState()
    {
        var first = new Pim.Core.Notes.NoteAsrSegmentDto(0, Guid.NewGuid(), 1, 0, 0,
            "recordings/first.wav", "first-hash", 0, 0, 0, 16_000, "Succeeded",
            "教师：先保留原文。", []);
        var second = new Pim.Core.Notes.NoteAsrSegmentDto(1, Guid.NewGuid(), 1, 1, 0,
            "recordings/second.wav", "second-hash", 0, 0, 16_000, 32_000, "Queued",
            null, []);

        var markdown = NoteExportService.BuildTranscript([first, second], 16_000);
        var file = NoteExportRenderer.Render(NoteId, "研究记录", "markdown",
            [Section("transcript", "转写", markdown, partial: true)], []);

        var result = Encoding.UTF8.GetString(file.Bytes);
        Assert.Contains("转写尚未完整（1/2 段）", result);
        Assert.Contains("### 00:00–00:01", result);
        Assert.Contains("教师：先保留原文。", result);
        Assert.Contains("### 00:01–00:03", result);
        Assert.Contains("转写未完成（Queued）", result);
    }

    [Fact]
    public void TranscriptTimeRangeCoversAllSourceSpansWhenTheirTimelineHasGaps()
    {
        var first = new Pim.Core.Notes.NoteAsrSourceSpanDto(1, 0, 0,
            "recordings/first.wav", "first-hash", "wav", 0, 0, 0, 16_000, 8_000);
        var second = new Pim.Core.Notes.NoteAsrSourceSpanDto(2, 0, 1,
            "recordings/second.wav", "second-hash", "wav", 0, 0, 0, 48_000, 8_000);
        var segment = new Pim.Core.Notes.NoteAsrSegmentDto(0, Guid.NewGuid(), 1, 0,
            0, "recordings/first.wav", "first-hash", 0, 0, 16_000, 16_000,
            "Succeeded", "合并的转写内容。", [], SourceSpans: [first, second]);

        var markdown = NoteExportService.BuildTranscript([segment], 16_000);

        Assert.Contains("### 00:01–00:03", markdown);
        Assert.Contains("合并的转写内容。", markdown);
    }

    private static Pim.Infrastructure.Notes.NoteExportSectionContent Section(
        string key, string title, string markdown, bool partial = false) =>
        new(key, title, markdown, partial, partial ? 1 : 0, partial ? 2 : 0);

    private static ZipArchive OpenZip(byte[] bytes) =>
        new(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);

    private static byte[] ReadEntry(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)!.Open();
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }
}
