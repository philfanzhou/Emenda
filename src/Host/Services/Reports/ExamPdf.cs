using System.Globalization;
using System.Text;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Host.Learning;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using ImageMagick;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Writer;
using Node = Emenda.Host.Services.Reports.ReportDocument.Node;
using Original = Emenda.Host.Services.Reports.ReportSources.Original;

namespace Emenda.Host.Services.Reports;

internal sealed record PrintEdition(string Label, ReportSources.Snapshot Sources, ReportDocument Document)
{
    internal static PrintEdition Published(ExamPublicationService.Published report) =>
        new($"完整分析版  /  已发布 V{report.Publication.Revision}", report.Sources, report.Document);
}

// Accept only resolved snapshots and an already scoped reader. Never resolve arbitrary paths or URLs from a report.
internal sealed class ExamPdf : IDisposable
{
    internal delegate Task<(byte[] Bytes, string ContentType)> ReadOriginal(Guid id, CancellationToken ct);
    private const int MaxBytes = 128 * 1024 * 1024;
    private const float Mm = 72 / 25.4f, Margin = 8 * Mm, Top = 28 * Mm;
    private static readonly SKColor Ink = new(23, 41, 45), Teal = new(21, 88, 81), Muted = new(65, 91, 89);
    private static readonly SKColor Hairline = new(187, 202, 200);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly List<BookmarkNode> outline = [];
    private readonly List<float> pageWidths = [];
    private readonly SKTypeface face = SKTypeface.FromFamilyName(OperatingSystem.IsWindows() ? "Noto Sans SC" : "Noto Sans CJK SC");
    private readonly SKPaint paint = new() { IsAntialias = true };
    private readonly SKFont font;
    private readonly SKTypeface serif = SKTypeface.FromFamilyName(OperatingSystem.IsWindows() ? "Noto Serif SC" : "Noto Serif CJK SC", SKFontStyle.Bold);
    private readonly SKFont heading;
    private readonly SKTypeface symbols = SKTypeface.FromFamilyName(OperatingSystem.IsWindows() ? "Cambria Math" : "DejaVu Sans");
    private readonly SKFont math;
    private readonly PrintEdition edition;
    private readonly CancellationToken ct;
    private readonly MemoryStream buffer = new();
    private readonly SKDocument pdf;
    private SKCanvas canvas = null!;
    private int number;
    private float width, height, y;
    private float Right => width - Margin;
    private float Bottom => height - 13 * Mm;
    private string? section;
    private bool fullTitleInBody;

    private ExamPdf(PrintEdition edition, CancellationToken ct)
    {
        this.edition = edition;
        this.ct = ct;
        font = new SKFont(face, 11) { Subpixel = true, LinearMetrics = true };
        heading = new SKFont(serif, 18) { Subpixel = true, LinearMetrics = true };
        math = new SKFont(symbols, 11) { Subpixel = true, LinearMetrics = true };
        pdf = SKDocument.CreatePdf(buffer) ?? throw new ExtractionException("renderer_unavailable", 503);
    }

    internal static async Task<byte[]> RenderAsync(PrintEdition edition, ReadOriginal read, Func<int, Task> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var originals = edition.Sources.Originals;
        if (edition.Document.Version != 1 || originals.Length is 0 or > 200 ||
            originals.Where((p, i) => p.Id == Guid.Empty || p.Position != i + 1).Any() ||
            originals.Select(p => p.Id).Distinct().Count() != originals.Length)
            throw new ExtractionException("invalid_pdf_inventory", 409);
        using var writer = new ExamPdf(edition, ct);
        if (!writer.font.ContainsGlyphs("试卷分析")) throw new ExtractionException("pdf_font_unavailable", 503);
        writer.Report();
        foreach (var page in originals)
        {
            ct.ThrowIfCancellationRequested();
            var (bytes, mime) = await read(page.Id, ct);
            if (mime != page.Mime || Payload.HashBytes(bytes) != page.Sha256)
                throw new ExtractionException("export_source_changed", 409);
            writer.Append(page, bytes);
            await progress(page.Position);
        }
        return writer.Finish();
    }

    private void Bookmark(string text)
    {
        var caption = text.ReplaceLineEndings(" ").Trim();
        if (caption.Length > 100) caption = string.Concat(caption.EnumerateRunes().Take(96)) + "…";
        outline.Add(new DocumentBookmarkNode(caption, 0,
            new ExplicitDestination(number, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), []));
    }

    private byte[] Finish()
    {
        ct.ThrowIfCancellationRequested();
        pdf.EndPage();
        pdf.Close();
        if (buffer.Length > MaxBytes) throw new ExtractionException("pdf_too_large", 422);
        buffer.Position = 0;
        using var rendered = PdfDocument.Open(buffer);
        if (rendered.NumberOfPages != number) throw new ExtractionException("incomplete_pdf", 503);
        using var builder = new PdfDocumentBuilder { Bookmarks = new Bookmarks(outline) };
        var pagination = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (int p = 1; p <= number; p++)
        {
            ct.ThrowIfCancellationRequested();
            var page = builder.AddPage(rendered, p);
            var count = $"{p} / {number}";
            var length = page.MeasureText(count, 8.5, new(0, 0), pagination).Last().EndBaseLine.X;
            page.SetTextAndFillColor(65, 91, 89);
            page.AddText(count, 8.5, new(pageWidths[p - 1] - Margin - length, 19), pagination);
        }
        var result = builder.Build();
        if (result.Length > MaxBytes) throw new ExtractionException("pdf_too_large", 422);
        using var check = PdfDocument.Open(result);
        if (check.NumberOfPages != number || !check.TryGetBookmarks(out var bookmarks) ||
            bookmarks.Roots.Count != outline.Count || !check.GetPage(1).Text.Contains("试卷分析", StringComparison.Ordinal))
            throw new ExtractionException("incomplete_pdf", 503);
        return result;
    }

    private void Page(bool wide = false)
    {
        ct.ThrowIfCancellationRequested();
        if (number >= 400 || buffer.Length > MaxBytes) throw new ExtractionException("pdf_too_large", 422);
        if (number++ > 0) pdf.EndPage();
        (width, height) = wide ? (841.89f, 595.28f) : (595.28f, 841.89f);
        pageWidths.Add(width);
        canvas = pdf.BeginPage(width, height);
        canvas.Clear(SKColors.White);
        Brand();
        var subject = ResultSummary.SubjectName(edition.Sources.Subject);
        var kind = section == null ? "试卷分析" : "原卷与批注";
        Text(subject.Length == 0 ? kind : $"{subject}　·　{kind}", Right, 29, 9.5f, Muted, SKTextAlign.Right);
        Rect(Margin, 14 * Mm, Right - Margin, .7f, new(64, 115, 108));
        var meta = section ?? edition.Sources.Date?.ToString("yyyy 年 MM 月 dd 日", CultureInfo.InvariantCulture) ?? "";
        Text(meta, Right, 63, 9.5f, Muted, SKTextAlign.Right);
        var space = Right - Margin - font.MeasureText(meta) - 12;
        var title = edition.Sources.Title?.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
        if (string.IsNullOrEmpty(title)) title = "未命名试卷";
        heading.Size = 18;
        if (!heading.ContainsGlyphs(title) || heading.MeasureText(title) * 11 / 18 > space)
        {
            fullTitleInBody = true;
            title = kind;
        }
        heading.Size = Math.Min(18, 18 * space / heading.MeasureText(title));
        Display(title, Margin, 60 + heading.Size * .36f, Ink);
        Rect(Margin, height - 11.6f * Mm, Right - Margin, .45f, Hairline);
        Text(edition.Label, Margin, height - 19, 8.5f, Muted);
        y = Top;
    }

    private void Display(string text, float x, float baseline, SKColor color)
    {
        paint.Color = color;
        if (heading.ContainsGlyphs(text)) Draw(text, x, baseline, heading);
        else Text(text, x, baseline, heading.Size, color);
    }

    private void Brand()
    {
        using var book = SKPath.ParseSvgPathData("M1 4Q9 3 16 9Q23 3 31 4V22Q23 21 16 26Q9 21 1 22Z");
        using var lines = SKPath.ParseSvgPathData("M16 10V26M5 10L12 12M5 15L12 17M20 12L27 10M20 17L27 15");
        canvas.Save();
        canvas.Translate(Margin, 6.3f * Mm);
        canvas.Scale(.2f * Mm);
        paint.Color = new(23, 90, 87);
        canvas.DrawPath(book, paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = 1.6f;
        paint.Color = SKColors.White;
        canvas.DrawPath(lines, paint);
        paint.Style = SKPaintStyle.Fill;
        canvas.Restore();
        heading.Size = 11.5f;
        const string brand = "若愚智库";
        for (int i = 0; i < brand.Length; i++)
            Display(brand[i].ToString(), Margin + 8.4f * Mm + i * 12.75f, 30, Teal);
    }

    private void Rect(float x, float top, float w, float h, SKColor color)
    {
        paint.Color = color;
        canvas.DrawRect(x, top, w, h, paint);
    }

    private void Text(string value, float x, float baseline, float size, SKColor color, SKTextAlign align = SKTextAlign.Left)
    {
        font.Size = math.Size = size;
        paint.Color = color;
        if (font.ContainsGlyphs(value))
        {
            Draw(value, align == SKTextAlign.Right ? x - font.MeasureText(value) : x, baseline, font);
            return;
        }
        SKFont current = font;
        var segment = new StringBuilder();
        void Flush()
        {
            if (segment.Length == 0) return;
            var run = segment.ToString();
            Draw(run, x, baseline, current);
            x += current.MeasureText(run);
            segment.Clear();
        }
        foreach (var rune in value.EnumerateRunes())
        {
            var glyph = rune.ToString();
            var run = SelectFont(glyph);
            if (run != current) Flush();
            current = run;
            segment.Append(glyph);
        }
        Flush();
    }

    // Give Skia the original UTF-8 clusters too. Some Chinese characters
    // share glyphs with radicals and cannot be recovered from glyph IDs alone.
    private void Draw(string text, float x, float baseline, SKFont run)
    {
        if (text.Length == 0) return;
        using var builder = new SKTextBlobBuilder();
        var glyphs = run.GetGlyphs(text);
        var utf8 = Encoding.UTF8.GetBytes(text);
        var block = builder.AllocateTextRun(run, glyphs.Length, 0, 0, utf8.Length);
        block.SetGlyphs(glyphs);
        block.SetText(utf8);
        int i = 0;
        uint offset = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            block.Clusters[i++] = offset;
            offset += (uint)rune.Utf8SequenceLength;
        }
        using var blob = builder.Build();
        canvas.DrawText(blob, x, baseline, paint);
    }

    private SKFont SelectFont(string glyph) => font.ContainsGlyphs(glyph) ? font :
        math.ContainsGlyphs(glyph) ? math : throw new ExtractionException("pdf_missing_glyph", 422);

    private IEnumerable<string> Wrap(string input, float size, float space)
    {
        font.Size = size;
        var line = new StringBuilder();
        float used = 0;
        foreach (var rune in input.ReplaceLineEndings("\n").EnumerateRunes())
        {
            var s = rune.Value == 9 ? "    " : rune.ToString();
            font.Size = math.Size = size;
            if (rune.Value == 10)
            {
                yield return line.ToString();
                line.Clear();
                used = 0;
                continue;
            }
            float advance = SelectFont(s).MeasureText(s);
            if (used + advance > space - 1 && line.Length != 0)
            {
                // Keep closing punctuation with the preceding character, including surrogate pairs.
                var carry = "";
                if ("，。！？：；、）》】”’".Contains(s, StringComparison.Ordinal))
                {
                    var last = line.Length - (char.IsLowSurrogate(line[^1]) ? 2 : 1);
                    if (last > 0 && space >= 2 * size + 1)
                    {
                        carry = line.ToString(last, line.Length - last);
                        line.Length = last;
                    }
                }
                yield return line.ToString();
                line.Clear().Append(carry);
                font.Size = math.Size = size;
                used = carry.Length == 0 ? 0 : SelectFont(carry).MeasureText(carry);
            }
            used += advance;
            line.Append(s);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    private void Ensure(float space)
    {
        ct.ThrowIfCancellationRequested();
        if (y + space > Bottom) Page();
    }

    private void Paragraph(string text, float size = 11, SKColor? color = null, float indent = 0, float after = 7, bool title = false)
    {
        float step = size * 1.65f;
        foreach (var line in Wrap(text, size, Right - Margin - indent))
        {
            Ensure(step);
            heading.Size = size;
            if (title && heading.MeasureText(line) <= Right - Margin - indent)
                Display(line, Margin + indent, y + size, color ?? Ink);
            else Text(line, Margin + indent, y + size, size, color ?? Ink);
            y += step;
        }
        y += after;
    }

    private static string Amount(decimal? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "待核";
    private static string Score(decimal? a, decimal? b) => $"{Amount(a)}/{Amount(b)}";
    private void Report()
    {
        Page();
        Bookmark("试卷分析");
        var s = edition.Sources;
        if (fullTitleInBody) Paragraph(s.Title!, 14, Ink);
        var score = s.Score;
        var total = Score(score.Earned, score.Maximum);
        var split = score.A != null || score.B != null || score.MaxA != null || score.MaxB != null
            ? $"     A  {Score(score.A, score.MaxA)}     B  {Score(score.B, score.MaxB)}" : "";
        Ensure(50);
        Rect(Margin, y, Right - Margin, 40, new(239, 246, 244));
        Rect(Margin, y, 2, 40, Teal);
        heading.Size = 17;
        Display(total, Margin + 12, y + 26, Teal);
        Text(split.Trim(), Margin + 24 + heading.MeasureText(total), y + 24, 10, Muted);
        Text($"原卷  {s.Originals.Length} 页     错题  {s.Corrections.Length} 道", Right - 12, y + 24, 10, Muted, SKTextAlign.Right);
        y += 51;
        foreach (var block in edition.Document.Blocks) Block(block);
    }

    private string Inline(Node node)
    {
        var content = string.Concat((node.Children ?? []).Select(Inline));
        return node.Kind switch
        {
            "text" or "code" or "code-block" => node.Text ?? "",
            "break" => "\n", "space" => " ",
            "checkbox" => JsonSerializer.SerializeToElement(node.Value).GetBoolean() ? "[x] " : "[ ] ",
            "math" or "display-math" => PrintMath.Format(node.Text!),
            "image" => $"{content}（见原卷 {edition.Sources.Originals.Single(p => p.Id == Guid.Parse(node.Target!)).Position}）",
            _ => content
        };
    }

    private void Block(Node node)
    {
        ct.ThrowIfCancellationRequested();
        var children = node.Children ?? [];
        switch (node.Kind)
        {
            case "heading":
                var heading = Inline(node);
                var size = node.Level is 1 ? 17 : 14;
                Ensure(Math.Min(680, Wrap(heading, size, Right - Margin).Count() * size * 1.65f + 62));
                Bookmark(heading);
                y += 5;
                Paragraph(heading, size, Teal, title: true);
                break;
            case "rule":
                Ensure(10);
                Rect(Margin, y, Right - Margin, 1, Teal);
                y += 10;
                break;
            case "page-break":
                if (y > Top) y = Bottom;
                break;
            case "callout":
                var label = node.Target switch { "answer" => "参考答案", "suggestion" => "提分建议",
                    "mistake-reason" => "错因分析", _ => "重点" };
                Ensure(50);
                Paragraph(label, 11, Teal, after: 2);
                foreach (var c in children) Block(c);
                break;
            case "table": Table(children); break;
            case "quote":
            case "list":
            case "ordered-list":
            case "item":
                for (int i = 0; i < children.Length; i++)
                {
                    var child = children[i];
                    if (child.Kind == "item" && child.Children is [var first, ..] && first.Kind == "paragraph")
                    {
                        Paragraph((node.Kind == "ordered-list" ? $"{i + 1}.  " : "•  ") + Inline(first), indent: 9);
                        foreach (var rest in child.Children.Skip(1)) Block(rest);
                    }
                    else Block(child);
                }
                break;
            case "exam-score":
                Paragraph("成绩  " + Score(edition.Sources.Score.Earned, edition.Sources.Score.Maximum), color: Teal);
                break;
            case "exam-info":
                Paragraph($"{edition.Sources.Title}    {edition.Sources.Date:yyyy-MM-dd}    学科编号 {edition.Sources.Subject}");
                break;
            case "score-breakdown":
                var score = edition.Sources.Score;
                Paragraph($"A  {Score(score.A, score.MaxA)}      B  {Score(score.B, score.MaxB)}");
                break;
            case "exam-page" or "annotated-page":
                var page = edition.Sources.Originals.Single(p => p.Id == Guid.Parse(node.Target!));
                Paragraph($"见卷后附页   /   原卷 {page.Position:D2}", 10, Teal);
                break;
            case "mistake":
                Correction(edition.Sources.Corrections.Single(c => c.Id == Guid.Parse(node.Target!)));
                break;
            case "mistake-list":
                foreach (var item in edition.Sources.Corrections) Correction(item);
                break;
            case "paragraph" or "display-math" or "code-block":
                Paragraph(Inline(node));
                break;
            default: throw new ExtractionException("unsupported_print_node", 422);
        }
    }

    private void Correction(ReportSources.Correction item)
    {
        Ensure(58);
        Paragraph(item.Question, 12, Teal);
        if (!string.IsNullOrWhiteSpace(item.Answer)) Paragraph($"参考答案    {item.Answer}", indent: 10);
        if (!string.IsNullOrWhiteSpace(item.Explanation)) Paragraph(item.Explanation, indent: 10);
    }

    private void Table(Node[] rows)
    {
        int columns = rows.Max(r => r.Children!.Length);
        if (columns is < 1 or > 20) throw new ExtractionException("print_table_width", 422);
        float cell = (Right - Margin) / columns;
        string[][] Lines(Node row) => row.Children!.Select(c => Wrap(Inline(c), 10, cell - 12).ToArray()).ToArray();
        var header = Lines(rows[0]);
        int Count(string[][] lines) => Math.Max(1, lines.Max(c => c.Length));
        int title = Count(header);
        if (title > 38) throw new ExtractionException("print_table_header", 422);
        void Row(string[][] lines, int start, int take, bool head)
        {
            var h = take * 16 + 10;
            if (head) Rect(Margin, y, Right - Margin, h, new(239, 246, 244));
            Rect(Margin, y + h, Right - Margin, .45f, Hairline);
            for (int col = 0; col < lines.Length; col++)
                for (int i = start; i < Math.Min(start + take, lines[col].Length); i++)
                    Text(lines[col][i], Margin + col * cell + 6, y + 15 + 16 * (i - start), 10, head ? Teal : Ink);
            y += h + 1;
        }
        Ensure(title * 16 + 40);
        Row(header, 0, title, true);
        foreach (var row in rows.Skip(1))
        {
            var lines = Lines(row);
            int start = 0, count = Count(lines);
            while (start < count)
            {
                if (Bottom - y < 27) { Page(); Row(header, 0, title, true); }
                int take = Math.Min(count - start, (int)((Bottom - y - 11) / 16));
                Row(lines, start, take, false);
                start += take;
            }
        }
        y += 10;
    }

    private void Append(Original page, byte[] bytes)
    {
        var info = QuestionImage.Inspect(bytes, page.Mime);
        if (info.DisplayWidth != page.Width || info.DisplayHeight != page.Height || (info.Orientation ?? 1) != (page.Orientation ?? 1))
            throw new ExtractionException("export_source_changed", 409);
        using var image = new MagickImage(bytes, new MagickReadSettings { FrameCount = 1 });
        image.AutoOrient();
        image.Strip();
        using var bitmap = SKBitmap.Decode(image.ToByteArray(MagickFormat.Png));
        if (bitmap == null || bitmap.Width != page.Width || bitmap.Height != page.Height)
            throw new ExtractionException("orientation_mismatch", 409);
        section = $"原卷 {page.Position:D2}   /   {edition.Sources.Originals.Length:D2}";
        Page(page.Width > page.Height);
        Bookmark($"原卷 {page.Position:D2}");
        var marks = page.Annotations?.GetProperty("marks").EnumerateArray().ToArray() ?? [];
        var notes = marks.Where(m => m.GetProperty("type").ValueEquals("text"))
            .Select(m => m.GetProperty("text").GetString()!).ToArray();
        // Reserve up to four short lines. Longer summaries flow onto a labeled continuation.
        int lines = notes.SelectMany(note => Wrap(note, 10, Right - Margin)).Take(4).Count();
        float summary = 29 + lines * 18.5f;
        float scale = Math.Min((Right - Margin) / page.Width, (Bottom - y - summary) / page.Height);
        float w = page.Width * scale, h = page.Height * scale;
        canvas.Save();
        canvas.Translate((width - w) / 2, y);
        canvas.ClipRect(SKRect.Create(w, h));
        canvas.DrawBitmap(bitmap, SKRect.Create(w, h), new SKSamplingOptions(SKFilterMode.Linear));
        if (page.Annotations is { } document)
        {
            if (!ExtractionEndpoints.ValidAnnotation(document)) throw new ExtractionException("invalid_annotation");
            ExamOverlay.Draw(canvas, w, h, document, (s, x, baseline, size, color) => Text(s, x, baseline, size, color));
        }
        canvas.Restore();
        y += h + 10;
        section = $"原卷 {page.Position:D2}   /   批注续页";
        Paragraph($"原卷 {page.Position:D2}    ·    批注 {marks.Length} 处", 10, Teal, after: 1);
        foreach (var note in notes) Paragraph(note, 10, Ink, after: 2);
    }

    public void Dispose()
    {
        pdf.Dispose();
        buffer.Dispose();
        font.Dispose();
        heading.Dispose();
        serif.Dispose();
        math.Dispose();
        symbols.Dispose();
        paint.Dispose();
        face.Dispose();
    }
}
