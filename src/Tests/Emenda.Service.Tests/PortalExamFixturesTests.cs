using System.Text.Json;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using UglyToad.PdfPig;

namespace Emenda.Service.Tests;

// Portable synthetic evidence for the portal acceptance suite. Never accept external source records.
public sealed class PortalExamFixturesTests
{
    [Theory]
    [InlineData("physics", 4, 14, 169, 10)]
    [InlineData("chemistry", 5, 10, 120, 7)]
    [InlineData("long", 4, 60, 180, 0)]
    public async Task RenderMatchingPublicationAndDownload(string key, int subject, int pages, int marks, int count)
    {
        var (seed, files) = ExamPdfTests.Paper(pages, marks, subject);
        var source = seed.Sources;
        if (key == "long")
            source = source with { Title = "物理长卷", Score = new(null, 118, 88, 100, null, 18), Corrections = [], ReviewedCount = 20 };
        Assert.Equal(count, source.Corrections.Length);
        Assert.Equal(marks, source.Originals.Sum(p => p.Annotations!.Value.GetProperty("marks").GetArrayLength()));
        var exam = Guid.NewGuid();
        var scope = new ReportEvidence.Scope("fixture", "synthetic", subject, exam);
        var body = key switch
        {
            "physics" => """
                # 物理复盘

                分卷合计 88/100 + 13/18 = 101/118。能写出欧姆定律，下一步先描出开关闭合后的通路。

                ## 规范审题与验算

                第 1 题圈出开关状态，第 2 题检查单位，第 3 题代回原式。若三项都做到，预计可挽回 2 + 2 + 1 = 5 分。实际成绩不变。

                $I=\frac{6}{20}=0.3\mathrm{A}$
                """,
            "chemistry" => """
                # 化学复盘

                分卷合计 36/45 + 22/55 = 58/100。原卷第 9、10 页为答题卡。

                ## 规范审题与验算

                两道大题合计失去 22 分，需要复习沉淀与配平。另两道选择题若核对物态和分母，预计可挽回 6 分。两项不能相加作为提分承诺。

                $Ca^{2+}+CO_3^{2-}\rightarrow CaCO_3$

                | 核对项 | 反应前 | 反应后 |
                | --- | --- | --- |
                | 总电荷 | 0 | 0 |
                | 氧原子 | 3 | 3 |
                """,
            _ => "# 长卷复盘\n\n第 20 题未作答，B 卷得分待核实。已复核，无已确认错题。\n\n" +
                "|行号|验算|\n|---|---|\n" + string.Join("\n", Enumerable.Range(1, 180).Select(i => $"|{i}|核对单位和量纲|")) +
                "\n\n$$" + string.Concat(Enumerable.Repeat(@"\frac{1}{100}+", 99)) + @"\frac{1}{100}=1$$"
        };
        body += "\n\n::exam-score\n\n::score-breakdown\n\n::annotated-page{page=1}";
        if (count != 0) body += "\n\n## 逐题订正\n\n::mistake-list";
        var report = new ExamPublicationService.Published(new(2, DateTime.UnixEpoch.AddDays(20000), false),
            source.Resolve(body, scope), source, "exam-analysis-v1", Payload.HashBytes(System.Text.Encoding.UTF8.GetBytes(body)));
        var bytes = await ExamPdf.RenderAsync(PrintEdition.Published(report),
            (id, _) => Task.FromResult((files[id], "image/png")), _ => Task.CompletedTask, default);
        using var pdf = PdfDocument.Open(bytes);
        Assert.Equal(pages, pdf.GetPages().Sum(p => p.NumberOfImages));
        var text = string.Concat(pdf.GetPages().Select(p => p.Text));
        Assert.Contains(key switch { "physics" => "101/118", "chemistry" => "58/100", _ => "180" }, text);
        if (key == "physics") Assert.Contains("2 + 2 + 1 = 5", text);
        if (key == "chemistry")
        {
            Assert.Contains("失去 22 分", text);
            Assert.Contains("可挽回 6 分", text);
            Assert.Contains("原卷 09", pdf.GetPage(pdf.NumberOfPages - 1).Text);
            Assert.Contains("原卷 10", pdf.GetPage(pdf.NumberOfPages).Text);
        }
        if (key == "long")
        {
            Assert.True(pdf.GetPages().Count(p => p.Text.Contains("验算")) >= 4);
            var reads = 0;
            await Assert.ThrowsAsync<ExtractionException>(() => ExamPdf.RenderAsync(PrintEdition.Published(report),
                (id, _) => Task.FromResult((++reads == pages ? Array.Empty<byte>() : files[id], "image/png")),
                _ => Task.CompletedTask, default));
            Assert.Equal(pages, reads);
        }

        var directory = Environment.GetEnvironmentVariable("EMENDA_PORTAL_FIXTURES");
        if (directory == null) return;
        var bundle = new
        {
            key, exam, skill = ExamTeaching.Version, contract = 1, publication = report.Visible(),
            sha256 = Payload.HashBytes(bytes), pages = source.Originals.Select(p => new
            {
                p.Position, p.Id, p.Sha256, role = subject == 5 && p.Position >= 9 ? "answer-card" : "paper", bytes = files[p.Id]
            })
        };
        await File.WriteAllBytesAsync(Path.Combine(directory, key + ".pdf"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(directory, key + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(bundle, JsonSerializerOptions.Web));
    }
}
