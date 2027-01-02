using System.Text.Json;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Outline;

namespace Emenda.Service.Tests;

public sealed class ExamPdfTests
{
    [Fact]
    public void ScriptPreservesScopeAndRejectsRepeatedOperators()
    {
        Assert.Equal("(x+y)²", PrintMath.Format("{x+y}^2"));
        Assert.Equal("(2)/(3)", PrintMath.Format(@"\frac{2}{3}"));
        Assert.Throws<ExtractionException>(() => PrintMath.Format("x^ ^ 2"));
    }

    internal static (PrintEdition Edition, Dictionary<Guid, byte[]> Files) Paper(int pages, int marks, int subject)
    {
        var files = new Dictionary<Guid, byte[]>();
        var originals = new List<ReportSources.Original>();
        bool chemistry = subject == 5;
        var scope = new ReportEvidence.Scope("test", "fixture", subject, Guid.NewGuid());
        var score = chemistry ? new ReportEvidence.Score(58, 100, 36, 45, 22, 55) : new ReportEvidence.Score(101, 118, 88, 100, 13, 18);
        string answer = chemistry ? "Ca²⁺ + CO₃²⁻ → CaCO₃" : "0.3 A";
        for (int i = 0; i < pages; i++)
        {
            var id = Guid.NewGuid();
            int orientation = new[] { 1, 6, 3, 8 }[i % 4];
            var bytes = files[id] = ExamArchiveTests.Original(orientation);
            var count = marks / pages + (i < marks % pages ? 1 : 0);
            var overlay = Enumerable.Range(0, count).Select(n =>
            {
                var mark = new Dictionary<string, object>
                {
                    ["batchId"] = "fixture", ["id"] = $"m{n}", ["width"] = .004, ["color"] = "#ff0000",
                    ["type"] = "check", ["size"] = .028, ["x"] = .85, ["y"] = .08 + n * .06
                };
                if (n == 0) return (object)new { id = "m0", batchId = "fixture", color = "#ff0000", type = "pen", width = .003,
                    points = new[] { new { x = .12, y = .21 }, new { x = .72, y = .21 } } };
                if (n == 1) return new { id = "m1", batchId = "fixture", color = "#ff0000", type = "text", width = .003,
                    fontSize = .025, x = .12, y = .14, text = answer };
                return mark;
            });
            var doc = JsonSerializer.SerializeToElement(new { version = 1, marks = overlay });
            originals.Add(new(id, Payload.HashBytes(bytes), "image/png", i + 1, orientation >= 5 ? 240 : 140,
                orientation >= 5 ? 140 : 240, orientation, Guid.NewGuid(), doc));
        }
        string reason = chemistry ? "原答案将沉淀拆成离子。先标物态，再核对两边的原子数与总电荷。"
            : "漏看闭合开关短接的支路。沿导线描出通路，用电流乘以有效电阻验算电压。";
        var corrections = Enumerable.Range(1, chemistry ? 7 : 10).Select(i => new ReportSources.Correction(Guid.NewGuid(),
            $"第 {i} 题  /  原卷 {i}", answer, reason, $"v{i}")).ToArray();
        var source = new ReportSources.Snapshot(chemistry ? "化学  /  结课测评" : "物理  /  结课测评", null,
            subject, score, Guid.NewGuid(), originals.ToArray(), corrections, corrections.Length, 0, "v1");
        var formula = chemistry ? @"$Ca^{2+}+CO_3^{2-}\rightarrow CaCO_3$" : @"$I=\frac{6}{20}=0.3\mathrm{A}$";
        var body = $$"""
            # 整卷评语

            {{reason}}

            ## 验算方法

            {{formula}}

            ::annotated-page{page=1}

            ## 逐题分析

            ::mistake-list
            """;
        if (chemistry) body += "\n\n原卷 9、10 为答题卡。";
        return (new PrintEdition("完整分析版  /  已发布 V2", source, source.Resolve(body, scope)), files);
    }

    [Theory]
    [InlineData(14, 169, 4, "101/118", "0.3 A")]
    [InlineData(10, 120, 5, "58/100", "Ca²⁺ + CO₃²⁻ → CaCO₃")]
    public async Task SearchableSnapshotThenUprightOriginals(int pages, int marks, int subject, string total, string answer)
    {
        var (edition, files) = Paper(pages, marks, subject);
        var ordered = new List<Guid>();
        var bytes = await ExamPdf.RenderAsync(edition, (id, _) =>
        {
            ordered.Add(id);
            return Task.FromResult((files[id], "image/png"));
        }, _ => Task.CompletedTask, default);
        Assert.Equal(edition.Sources.Originals.Select(p => p.Id), ordered);
        var directory = Environment.GetEnvironmentVariable("EMENDA_SYNTHETIC_PDF");
        if (directory != null) await File.WriteAllBytesAsync(Path.Combine(directory, $"exam-{subject}.pdf"), bytes);
        using var doc = PdfDocument.Open(bytes);
        Assert.True(doc.TryGetBookmarks(out var bookmarks));
        Assert.Contains(bookmarks.Roots, b => b.Title == "整卷评语");
        var photos = bookmarks.Roots.OfType<DocumentBookmarkNode>().Where(b => b.Title.StartsWith("原卷 ")).ToArray();
        Assert.Equal(pages, photos.Length);
        var first = doc.GetPage(1);
        Assert.Contains(subject == 5 ? "化学" : "物理", first.Text);
        Assert.Contains("试卷分析", first.Text);
        Assert.All(doc.GetPages(), p =>
        {
            Assert.Contains("若愚智库", p.Text);
            Assert.Contains(edition.Label, p.Text);
            Assert.Contains($"{p.Number} / {doc.NumberOfPages}", p.Text);
        });
        Assert.Contains(total, first.Text);
        Assert.Contains("整卷评语", first.Text);
        int red = 0;
        for (int i = 0; i < pages; i++)
        {
            var page = doc.GetPage(photos[i].PageNumber);
            Assert.Equal(i % 2 == 1, page.Width > page.Height);
            Assert.Equal(1, page.NumberOfImages);
            Assert.Contains("原卷与批注", page.Text);
            Assert.Contains($"原卷 {i + 1:D2}", page.Text);
            Assert.Contains(answer.Replace(" ", ""), page.Text.Replace(" ", ""));
            Assert.Contains(page.Letters, l => l.Color?.ToRGBValues() == (1, 0, 0));
            red += page.Paths.Count(p => p.IsStroked && p.StrokeColor?.ToRGBValues() == (1, 0, 0));
            Assert.Contains($"批注 {edition.Sources.Originals[i].Annotations!.Value.GetProperty("marks").GetArrayLength()} 处", page.Text);
        }
        // Each check uses two red strokes. The remaining marks per page are one pen and one text.
        Assert.Equal(pages + 2 * (marks - 2 * pages), red);
    }

    [Fact]
    public async Task WrapsCorrectionsAndRepeatsTableHeaders()
    {
        var (edition, files) = Paper(1, 4, 4);
        var body = "# 订正\n\n|题号|思路|\n|---|---|\n|1|" + new string('验', 4500) + "|\n\n$$" +
            string.Concat(Enumerable.Repeat(@"\frac{2}{3}+", 120)) + "1$$";
        var document = edition.Sources.Resolve(body, new("test", "fixture", 4, Guid.NewGuid()));
        var bytes = await ExamPdf.RenderAsync(edition with { Document = document },
            (id, _) => Task.FromResult((files[id], "image/png")), _ => Task.CompletedTask, default);
        using var doc = PdfDocument.Open(bytes);
        Assert.True(doc.GetPages().Count(p => p.Text.Contains("题号")) > 2);
        Assert.Equal(4500, doc.GetPages().Sum(p => p.Text.Count(c => c == '验')));
        Assert.All(doc.GetPages(), p => Assert.All(p.Letters, c => Assert.InRange(c.Location.X, 22, p.Width - 22)));
    }

    [Fact]
    public async Task LongTitleAndShortCommentsFitWithoutLosingTheExamDateOrOriginal()
    {
        var (edition, files) = Paper(1, 2, 4);
        var source = edition.Sources with { Title = new string('测', 65), Date = new(2026, 12, 18) };
        var comments = Enumerable.Range(1, 4).Select(i => new { id = $"t{i}", type = "text", batchId = "a",
            color = "#2378ae", width = .002, fontSize = .01, x = .05, y = i * .1, text = $"短评 {i}" });
        source.Originals[0] = source.Originals[0] with
        {
            Annotations = JsonSerializer.SerializeToElement(new { version = 1, marks = comments })
        };
        var body = new string('字', 49) + "。";
        var document = source.Resolve(body, new("test", "fixture", 4, Guid.NewGuid()));
        var bytes = await ExamPdf.RenderAsync(edition with { Sources = source, Document = document },
            (id, _) => Task.FromResult((files[id], "image/png")), _ => Task.CompletedTask, default);
        using var doc = PdfDocument.Open(bytes);
        Assert.Equal(2, doc.NumberOfPages);
        var first = doc.GetPage(1);
        Assert.Contains("2026 年 12 月 18 日", first.Text.Normalize(System.Text.NormalizationForm.FormKC));
        Assert.Equal(65, first.Text.Count(c => c == '测'));
        Assert.True(first.Letters.Single(c => c.Value == "。").Location.X > 30);
        Assert.Contains("短评 4", doc.GetPage(2).Text);
    }

    [Fact]
    public async Task LongSummaryContinuesWithoutAnotherOriginal()
    {
        var (edition, files) = Paper(1, 3, 4);
        var page = edition.Sources.Originals[0];
        var notes = Enumerable.Range(1, 50).Select(i => new { id = $"t{i}", type = "text", batchId = "a",
            color = "#2378ae", width = .002, fontSize = .01, x = .05, y = i * .018, text = $"验算 {i}" });
        edition.Sources.Originals[0] = page with { Annotations = JsonSerializer.SerializeToElement(new { version = 1, marks = notes }) };
        var bytes = await ExamPdf.RenderAsync(edition, (id, _) => Task.FromResult((files[id], "image/png")),
            _ => Task.CompletedTask, default);
        var pdf = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.Contains("/ToUnicode", pdf);
        Assert.True(pdf.Contains("/FontFile") || (pdf.Contains("/Type3") && pdf.Contains("/CharProcs")));
        using var doc = PdfDocument.Open(bytes);
        Assert.Equal(1, doc.GetPages().Sum(p => p.NumberOfImages));
        // PdfPig reads glyphs. For shared Chinese radicals Skia supplies the original character via ActualText.
        var last = doc.GetPage(doc.NumberOfPages);
        Assert.Contains("批注续", last.Text);
        if (!last.Text.Contains("续页"))
            Assert.Contains(last.GetMarkedContents(), op => op.ActualText == "页");
        Assert.Contains("验算 50", doc.GetPage(doc.NumberOfPages).Text);
    }

    [Fact]
    public async Task RejectsChangedOrMissingLastImageAndCancellation()
    {
        var (edition, files) = Paper(2, 4, 4);
        var last = edition.Sources.Originals.Last().Id;
        Task<byte[]> Render(CancellationToken ct) => ExamPdf.RenderAsync(edition,
            (id, _) => Task.FromResult((files[id], "image/png")), _ => Task.CompletedTask, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Render(new CancellationToken(true)));
        files[last] = [];
        await Assert.ThrowsAsync<ExtractionException>(() => Render(default));
        files.Remove(last);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Render(default));
    }
}
