using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SkiaSharp;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteExportSectionContent(string Key, string Title, string Markdown,
    bool Partial, int CompletedItems, int TotalItems);
internal sealed record NoteExportImage(string Path, string ContentType, byte[] Bytes);
public sealed record NoteExportFile(byte[] Bytes, string ContentType, string FileName);

internal static class NoteExportRenderer
{
    private const int PngWidth = 1200;
    private const int PngHeight = 1600;
    private const float Margin = 72;
    private const float Bottom = PngHeight - 82;
    private static readonly string CodeFence = new((char)96, 3);
    private static readonly Regex MarkdownImage = new(
        @"!\[[^\]]*\]\(([^\s)]+)(?:\s+[^)]*)?\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MathSpan = new(
        @"\$\$[\s\S]*?\$\$|(?<!\\)\$(?!\$)[^$]*?(?<!\\)\$(?!\$)|\\\([\s\S]*?\\\)|\\\[[\s\S]*?\\\]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static NoteExportRenderer() => QuestPDF.Settings.License = LicenseType.Community;

    internal static NoteExportFile Render(Guid noteId, string title, string format,
        IReadOnlyList<NoteExportSectionContent> sections, IReadOnlyList<NoteExportImage> images)
    {
        var prefix = "note-" + noteId.ToString("N", CultureInfo.InvariantCulture);
        var imageByPath = images.ToDictionary(image => image.Path, StringComparer.Ordinal);
        var blocksBySection = sections.ToDictionary(section => section.Key,
            section => ParseMarkdown(section.Markdown), StringComparer.Ordinal);
        var imagePaths = blocksBySection.Values.SelectMany(blocks => blocks)
            .Where(block => block.ImagePath is not null).Select(block => block.ImagePath!)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (imagePaths.Any(path => !imageByPath.ContainsKey(path)))
            throw new InvalidDataException("所选内容引用的图片资源没有准备完整");
        foreach (var image in imageByPath.Values)
        {
            using var decoded = DecodeImage(image.Bytes);
        }

        if (format == "markdown")
        {
            var markdown = BuildMarkdown(title, sections);
            if (imagePaths.Length == 0)
                return new(Encoding.UTF8.GetBytes(markdown), "text/markdown; charset=utf-8",
                    prefix + "-export.md");

            using var package = new MemoryStream();
            using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(archive, "document.md", Encoding.UTF8.GetBytes(markdown));
                foreach (var path in imagePaths) WriteZipEntry(archive, path, imageByPath[path].Bytes);
            }
            return new(package.ToArray(), "application/zip", prefix + "-markdown.zip");
        }

        if (format == "pdf")
        {
            using var output = new MemoryStream();
            Document.Create(document =>
            {
                foreach (var section in sections)
                {
                    document.Page(page =>
                    {
                        page.Size(PageSizes.A4);
                        page.Margin(42);
                        page.DefaultTextStyle(style => style.FontFamily("Noto Sans CJK SC")
                            .FontSize(11).FontColor(Colors.Grey.Darken4));
                        page.Header().Column(header =>
                        {
                            header.Item().Text(title).FontSize(16).SemiBold();
                            header.Item().Text(section.Title).FontSize(12).FontColor(Colors.Blue.Darken2);
                        });
                        page.Content().PaddingVertical(14).Column(column =>
                        {
                            column.Spacing(8);
                            if (section.Partial)
                                column.Item().Text("转写尚未完整（" + section.CompletedItems + "/" +
                                    section.TotalItems + " 段）").FontColor(Colors.Orange.Darken2).SemiBold();
                            var blocks = blocksBySection[section.Key];
                            for (var index = 0; index < blocks.Count; index++)
                            {
                                var block = blocks[index];
                                if (block.ImagePath is { } imagePath)
                                    column.Item().MaxHeight(520).Image(imageByPath[imagePath].Bytes).FitArea();
                                else if (block.Text.Length > 0)
                                {
                                    if (block.Kind == BlockKind.Heading && index + 1 < blocks.Count &&
                                        blocks[index + 1] is { ImagePath: null, Text.Length: <= 160 } next &&
                                        next.Kind != BlockKind.Heading)
                                    {
                                        column.Item().ShowEntire().Column(pair =>
                                        {
                                            AddPdfText(pair.Item(), block);
                                            AddPdfText(pair.Item(), next);
                                        });
                                        index++;
                                    }
                                    else
                                        AddPdfText(column.Item(), block);
                                }
                            }
                        });
                        page.Footer().AlignCenter().Text(section.Title + " · PIM");
                    });
                }
            }).GeneratePdf(output);
            return new(output.ToArray(), "application/pdf", prefix + "-export.pdf");
        }

        if (format != "png") throw new ArgumentOutOfRangeException(nameof(format));
        var rendered = new List<(string Name, byte[] Bytes)>();
        foreach (var section in sections)
        {
            var pages = RenderSectionPng(title, section, blocksBySection[section.Key], imageByPath);
            for (var index = 0; index < pages.Count; index++)
                rendered.Add((prefix + "-" + section.Key + "-" +
                    (index + 1).ToString("D3", CultureInfo.InvariantCulture) + ".png", pages[index]));
        }
        if (rendered.Count == 1)
            return new(rendered[0].Bytes, "image/png", rendered[0].Name);
        using var imagesZip = new MemoryStream();
        using (var archive = new ZipArchive(imagesZip, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var item in rendered) WriteZipEntry(archive, item.Name, item.Bytes);
        return new(imagesZip.ToArray(), "application/zip", prefix + "-images.zip");
    }

    internal static IReadOnlyList<string> ImageReferences(
        IReadOnlyList<NoteExportSectionContent> sections) =>
        sections.SelectMany(section => ParseMarkdown(section.Markdown))
            .Where(block => block.ImagePath is not null)
            .Select(block => block.ImagePath!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string BuildMarkdown(string title, IReadOnlyList<NoteExportSectionContent> sections)
    {
        var result = new StringBuilder();
        result.Append("# ").AppendLine(title).AppendLine();
        foreach (var section in sections)
        {
            result.Append("## ").AppendLine(section.Title).AppendLine();
            if (section.Partial)
                result.Append("> 转写尚未完整（").Append(section.CompletedItems).Append('/')
                    .Append(section.TotalItems).AppendLine(" 段）").AppendLine();
            result.AppendLine(section.Markdown.Trim()).AppendLine();
        }
        return result.ToString();
    }

    private static List<byte[]> RenderSectionPng(string title, NoteExportSectionContent section,
        IReadOnlyList<ExportBlock> blocks, IReadOnlyDictionary<string, NoteExportImage> images)
    {
        using var typeface = SKTypeface.FromFamilyName("Noto Sans CJK SC") ?? SKTypeface.Default;
        using var bodyPaint = new SKPaint { Typeface = typeface, TextSize = 32, IsAntialias = true, Color = new SKColor(39, 43, 51) };
        using var headingPaint = new SKPaint { Typeface = typeface, TextSize = 43, IsAntialias = true, FakeBoldText = true, Color = new SKColor(31, 57, 93) };
        using var sectionPaint = new SKPaint { Typeface = typeface, TextSize = 29, IsAntialias = true, FakeBoldText = true, Color = new SKColor(43, 86, 134) };
        using var tableHeaderPaint = new SKPaint { Typeface = typeface, TextSize = 32, IsAntialias = true, FakeBoldText = true, Color = new SKColor(31, 57, 93) };
        using var footerPaint = new SKPaint { Typeface = typeface, TextSize = 20, IsAntialias = true, Color = new SKColor(98, 107, 119) };
        var output = new List<byte[]>();
        SKBitmap? bitmap = null;
        SKCanvas? canvas = null;
        var y = 0f;

        void SavePage()
        {
            if (canvas is null || bitmap is null) return;
            var height = Math.Clamp((int)Math.Ceiling(y + 54), 320, PngHeight);
            using var cropped = new SKBitmap(PngWidth, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using (var croppedCanvas = new SKCanvas(cropped))
            {
                croppedCanvas.Clear(SKColors.White);
                croppedCanvas.DrawBitmap(bitmap, new SKRect(0, 0, PngWidth, height),
                    new SKRect(0, 0, PngWidth, height));
                croppedCanvas.DrawText(section.Title + " · " + (output.Count + 1),
                    Margin, height - 24, footerPaint);
            }
            using var image = SKImage.FromBitmap(cropped);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            output.Add(data.ToArray());
            canvas.Dispose();
            bitmap.Dispose();
            canvas = null;
            bitmap = null;
        }

        void BeginPage()
        {
            SavePage();
            bitmap = new SKBitmap(PngWidth, PngHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            canvas.DrawText(title, Margin, 92, sectionPaint);
            canvas.DrawText(section.Title, Margin, 154, headingPaint);
            y = 218;
            if (section.Partial)
            {
                canvas.DrawText("转写尚未完整（" + section.CompletedItems + "/" + section.TotalItems + " 段）",
                    Margin, y, footerPaint);
                y += 42;
            }
        }

        BeginPage();
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (block.Kind == BlockKind.Heading && index + 1 < blocks.Count &&
                blocks[index + 1] is { ImagePath: null, Text.Length: <= 160 } next &&
                next.Kind != BlockKind.Heading)
            {
                var headingLines = Wrap(block.Text, headingPaint, PngWidth - 2 * Margin - 35).Count();
                var nextPaint = next.Kind == BlockKind.Heading ? headingPaint : bodyPaint;
                var nextLines = Wrap(next.Text, nextPaint, PngWidth - 2 * Margin - 35).Count();
                var pairHeight = headingLines * headingPaint.TextSize * 1.45f + 14 +
                    nextLines * nextPaint.TextSize * 1.55f + 8;
                if (pairHeight <= Bottom - 218 && y + pairHeight > Bottom)
                    BeginPage();
            }
            if (block.Kind == BlockKind.TableRow)
            {
                var tableEnd = index;
                while (tableEnd + 1 < blocks.Count &&
                    blocks[tableEnd + 1] is { Kind: BlockKind.TableRow } nextRow &&
                    nextRow.TableId == block.TableId)
                    tableEnd++;

                var tableRows = blocks.Skip(index).Take(tableEnd - index + 1).ToArray();
                var tableHeader = tableRows.FirstOrDefault(row => row.IsTableHeader) ?? tableRows[0];
                const float tableLineHeight = 32 * 1.55f;
                var tableTextWidth = PngWidth - 2 * Margin - 35;
                var headerLines = Wrap(tableHeader.Text, tableHeaderPaint, tableTextWidth).ToArray();
                var headerHeight = headerLines.Length * tableLineHeight + 8;
                var tableAvailablePageHeight = Bottom - 218;
                var canRepeatHeader = headerHeight <= tableAvailablePageHeight;

                void DrawRepeatedHeader()
                {
                    foreach (var headerLine in headerLines)
                    {
                        canvas!.DrawText(headerLine, Margin, y, tableHeaderPaint);
                        y += tableLineHeight;
                    }
                    y += 8;
                }

                foreach (var tableRow in tableRows)
                {
                    var isHeader = ReferenceEquals(tableRow, tableHeader);
                    var tablePaint = isHeader ? tableHeaderPaint : bodyPaint;
                    var tableLines = Wrap(tableRow.Text, tablePaint, tableTextWidth).ToArray();
                    var rowHeight = tableLines.Length * tableLineHeight + 8;
                    var repeatedHeaderHeight = canRepeatHeader && !isHeader ? headerHeight : 0;

                    if (rowHeight <= tableAvailablePageHeight - repeatedHeaderHeight &&
                        y + rowHeight > Bottom)
                    {
                        BeginPage();
                        if (!isHeader && canRepeatHeader) DrawRepeatedHeader();
                    }

                    foreach (var line in tableLines)
                    {
                        if (y + tableLineHeight > Bottom)
                        {
                            BeginPage();
                            if (!isHeader && canRepeatHeader) DrawRepeatedHeader();
                        }
                        canvas!.DrawText(line, Margin, y, tablePaint);
                        y += tableLineHeight;
                    }
                    y += 8;
                }

                index = tableEnd;
                continue;
            }
            if (block.ImagePath is { } imagePath)
            {
                using var decoded = DecodeImage(images[imagePath].Bytes);
                var maxWidth = PngWidth - 2 * Margin;
                var maxHeight = Bottom - 250;
                var scale = Math.Min(maxWidth / decoded.Width, maxHeight / decoded.Height);
                var imageWidth = decoded.Width * scale;
                var imageHeight = decoded.Height * scale;
                if (y + imageHeight + 30 > Bottom) BeginPage();
                var left = (PngWidth - imageWidth) / 2;
                canvas!.DrawBitmap(decoded,
                    new SKRect(left, y, left + imageWidth, y + imageHeight));
                y += imageHeight + 28;
                continue;
            }

            var paint = block.Kind == BlockKind.Heading ? headingPaint : bodyPaint;
            var lineHeight = paint.TextSize * (block.Kind == BlockKind.Heading ? 1.45f : 1.55f);
            var lines = Wrap(block.Text, paint, PngWidth - 2 * Margin - 35).ToArray();
            var blockHeight = lines.Length * lineHeight +
                (block.Kind == BlockKind.Heading ? 14 : 8);
            var availablePageHeight = Bottom - 218;
            if (blockHeight <= availablePageHeight && y + blockHeight > Bottom)
                BeginPage();

            foreach (var line in lines)
            {
                if (y + lineHeight > Bottom) BeginPage();
                var prefix = block.Kind == BlockKind.List ? "• " : block.Kind == BlockKind.Quote ? "│ " : "";
                canvas!.DrawText(prefix + line, Margin, y, paint);
                y += lineHeight;
            }
            y += block.Kind == BlockKind.Heading ? 14 : 8;
        }
        SavePage();
        return output;
    }

    private static SKBitmap DecodeImage(byte[] bytes)
    {
        try
        {
            return SKBitmap.Decode(bytes)
                ?? throw new InvalidDataException("所选内容引用的图片资源无法解码");
        }
        catch (ArgumentNullException error) when (error.ParamName == "codec")
        {
            throw new InvalidDataException("所选内容引用的图片资源无法解码", error);
        }
    }

    private static void AddPdfText(IContainer container, ExportBlock block)
    {
        if (block.Kind == BlockKind.TableRow && block.Text.Length <= 800)
            container = container.ShowEntire();
        var text = container.Text(block.Text);
        if (block.Kind == BlockKind.Heading)
            text.FontSize(block.Level == 1 ? 16 : 13).SemiBold().FontColor(Colors.Blue.Darken3);
        else if (block.Kind == BlockKind.Quote)
            text.Italic().FontColor(Colors.Grey.Darken2);
        else if (block.Kind == BlockKind.Code)
            text.FontFamily("Courier New").FontSize(9);
        else if (block.Kind == BlockKind.TableRow)
            text.FontSize(9).FontColor(Colors.Grey.Darken3);
    }

    private static IEnumerable<string> Wrap(string text, SKPaint paint, float maxWidth)
    {
        if (text.Length == 0) return [""];
        var lines = new List<string>();
        var current = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (current.Length > 0 && paint.MeasureText(current.ToString() + element) > maxWidth)
            {
                lines.Add(current.ToString());
                current.Clear();
            }
            current.Append(element);
        }
        if (current.Length > 0) lines.Add(current.ToString());
        return lines;
    }

    private static IReadOnlyList<ExportBlock> ParseMarkdown(string markdown)
    {
        var blocks = new List<ExportBlock>();
        var inCode = false;
        var nextTableId = 0;
        var tableId = 0;
        var tableHasHeader = false;
        foreach (var rawLine in markdown.Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.TrimStart().StartsWith(CodeFence, StringComparison.Ordinal))
            {
                inCode = !inCode;
                tableId = 0;
                tableHasHeader = false;
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                tableId = 0;
                tableHasHeader = false;
                continue;
            }
            if (inCode)
            {
                tableId = 0;
                tableHasHeader = false;
                blocks.Add(new(BlockKind.Code, line, 0));
                continue;
            }
            var heading = Regex.Match(line, "^\\s*(#{1,6})\\s+(.+)$");
            if (heading.Success)
            {
                tableId = 0;
                tableHasHeader = false;
                blocks.Add(new(BlockKind.Heading, StripInlineMarkdown(heading.Groups[2].Value), heading.Groups[1].Length));
                continue;
            }
            var imageMatches = MarkdownImage.Matches(line);
            if (imageMatches.Count > 0)
            {
                tableId = 0;
                tableHasHeader = false;
                var cursor = 0;
                foreach (Match image in imageMatches)
                {
                    var before = line[cursor..image.Index];
                    if (!string.IsNullOrWhiteSpace(before))
                        blocks.Add(new(BlockKind.Paragraph, StripInlineMarkdown(before), 0));
                    blocks.Add(new(BlockKind.Image, "", 0, image.Groups[1].Value));
                    cursor = image.Index + image.Length;
                }
                var after = line[cursor..];
                if (!string.IsNullOrWhiteSpace(after))
                    blocks.Add(new(BlockKind.Paragraph, StripInlineMarkdown(after), 0));
                continue;
            }
            if (line.TrimStart().StartsWith('|') && line.TrimEnd().EndsWith('|'))
            {
                if (tableId == 0) tableId = ++nextTableId;
                if (Regex.IsMatch(line.Trim(), @"^\|?\s*:?-{3,}:?\s*(?:\|\s*:?-{3,}:?\s*)+\|?$"))
                    continue;

                line = string.Join("  │  ", line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()));
                blocks.Add(new(BlockKind.TableRow, StripInlineMarkdown(line), 0, null, tableId,
                    IsTableHeader: !tableHasHeader));
                tableHasHeader = true;
                continue;
            }

            tableId = 0;
            tableHasHeader = false;
            var kind = BlockKind.Paragraph;
            var list = Regex.Match(line, "^\\s*(?:[-*+]\\s+|[0-9]+[.)]\\s+)(.*)$");
            if (list.Success)
            {
                kind = BlockKind.List;
                line = list.Groups[1].Value;
            }
            else if (line.StartsWith('>'))
            {
                kind = BlockKind.Quote;
                line = line.TrimStart('>', ' ');
            }
            blocks.Add(new(kind, StripInlineMarkdown(line), 0));
        }
        return blocks;
    }

    internal static string StripInlineMarkdown(string value)
    {
        var mathSpans = new List<string>();
        value = MathSpan.Replace(value, match =>
        {
            var marker = $"\uE000{mathSpans.Count}\uE001";
            mathSpans.Add(match.Value);
            return marker;
        });
        value = Regex.Replace(value, "\\[([^\\]]+)\\]\\(([^)]+)\\)", "$1");
        value = Regex.Replace(value, "(\\*\\*|__|~~|\\*|_)(.*?)\\1", "$2");
        for (var index = 0; index < mathSpans.Count; index++)
            value = value.Replace($"\uE000{index}\uE001", mathSpans[index], StringComparison.Ordinal);
        return value.Trim();
    }

    private static void WriteZipEntry(ZipArchive archive, string path, byte[] content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var target = entry.Open();
        target.Write(content);
    }

    private enum BlockKind { Paragraph, Heading, List, Quote, Code, TableRow, Image }
    private sealed record ExportBlock(BlockKind Kind, string Text, int Level, string? ImagePath = null,
        int TableId = 0, bool IsTableHeader = false);
}
