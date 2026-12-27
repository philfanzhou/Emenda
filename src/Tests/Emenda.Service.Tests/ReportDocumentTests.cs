using System.Text.Json;
using Emenda.Host.Services.Reports;

namespace Emenda.Service.Tests;

public sealed class ReportDocumentTests
{
    private static readonly ReportEvidence.Scope Scope = new("portal", "fixture", 2, Guid.NewGuid());
    private static readonly Guid Picture = Guid.NewGuid(), Item = Guid.NewGuid(), Page = Guid.NewGuid();
    private static readonly ReportEvidence Evidence = new(Scope, "化学", null, new(0, 45), null,
        [new(Scope, Page, true, true)], [new(Scope, Item, true, "Question", "Answer", "Reason", Picture)],
        [new(Scope, Picture, "image/png", 320, 120, true)]);

    [Fact]
    public void FreeHeadingsTablesTasksMathAndCalloutsAreStructured()
    {
        const string body = """
            # 任意章节

            ## 检查

            **先读条件**，再算 $v = \frac{\Delta n}{V\Delta t}$。

            | Q | 分值 |
            |---|---|
            | 1 | 2 |

            - [ ] *单位*
            - [x] 复核

            :::suggestion
            验算
            :::

            $$\mathrm{SO}_{4}^{2-} \rightleftharpoons x$$

            ## 检查

            > **复习**

            ::page-break
            """;
        var doc = ReportDocument.Parse(body, Scope, Evidence);
        var anchors = doc.Blocks.Where(b => b.Kind == "heading").Select(b => b.Target).ToArray();
        Assert.Equal(new[] { "h-任意章节-1", "h-检查-1", "h-检查-2" }, anchors);
        var json = JsonSerializer.Serialize(doc);
        foreach (var kind in new[] { "table-header", "table-row", "strong", "emphasis", "checkbox", "callout",
            "math", "display-math", "quote", "page-break" }) Assert.Contains("\"" + kind + "\"", json);
        Assert.Equal(json, JsonSerializer.Serialize(ReportDocument.Parse(body, Scope, Evidence)));
    }

    [Fact]
    public void AlignedDerivationsAndUnitsArePreserved()
    {
        const string body = """
            $$
            \begin{aligned}
            v &= \frac{d}{t}\\
              &= 3\,\mathrm{m/s}
            \end{aligned}
            $$
            """;
        var formula = Assert.Single(ReportDocument.Parse(body, Scope, Evidence).Blocks);
        Assert.Equal("display-math", formula.Kind);
        Assert.Contains(@"\mathrm{m/s}", formula.Text);
    }

    [Fact]
    public void ExpansionIsBoundedAndErrorsPointToTheDirective()
    {
        var repeated = Evidence with
        {
            Items = Enumerable.Range(0, 120).Select(_ => Evidence.Items[0] with
                { Id = Guid.NewGuid(), Explanation = new string('A', 1000) }).ToArray()
        };
        var source = string.Join("\n\n", Enumerable.Repeat("::mistake-list", 200));
        var error = Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse(source, Scope, repeated));
        Assert.True(error.Line > 1);
    }

    [Fact]
    public void OnlyProjectedEvidenceMayEnterTheOutput()
    {
        var doc = ReportDocument.Parse($$"""
            ::exam-info

            ::exam-score

            ::score-breakdown

            ::mistake-list

            ::mistake{id="{{Item}}"}

            ::exam-page{page=1}

            ::annotated-page{page=1}

            ![example](attachment:{{Picture}})
            """, Scope, Evidence);
        Assert.Equal(8, doc.Blocks.Count);
        var score = Assert.IsType<ReportEvidence.Score>(doc.Blocks[1].Value);
        Assert.Equal(0, score.Earned);
        Assert.Null(score.A);
        Assert.Null(doc.Blocks[2].Value);
        Assert.Equal(Item.ToString(), doc.Blocks[4].Target);
        Assert.Equal(Page.ToString(), doc.Blocks[6].Target);
        Assert.Equal(Picture.ToString(), Assert.Single(doc.Blocks[7].Children!).Target);
        Assert.DoesNotContain("fixture", JsonSerializer.Serialize(doc));
    }

    [Theory]
    [InlineData("::unknown")]
    [InlineData("::exam-page{page=9}")]
    [InlineData(":::unsupported\nwrong\n:::")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("a <em>hello</em>")]
    [InlineData("![image](https://external.invalid/image.png)")]
    [InlineData("![image](file:///tmp/a)")]
    [InlineData("[link](javascript:alert)")]
    [InlineData(@"$\href{https://external.invalid}{x}$")]
    [InlineData(@"$\frac{a}$")]
    [InlineData(@"$x_{1$")]
    [InlineData("$unterminated")]
    public void ErrorsIdentifyTheSource(string invalid)
    {
        var error = Assert.Throws<ReportDocument.Invalid>(() =>
            ReportDocument.Parse("# Safe\n\n" + invalid, Scope, Evidence));
        Assert.Equal(3, error.Line);
        Assert.True(error.Column >= 1);
    }

    [Fact]
    public void RejectForeignMissingOrPendingEvidence()
    {
        var directive = $"::mistake{{id=\"{Item}\"}}";
        foreach (var foreign in new[] { Scope with { Student = "other" }, Scope with { Exam = Guid.NewGuid() },
            Scope with { Subject = 3 }, Scope with { Caller = "foreign" } })
        {
            Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse(directive, foreign, Evidence));
            Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse(directive, Scope,
                Evidence with { Items = [Evidence.Items.Single() with { Owner = foreign }] }));
            Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse("::exam-page{page=1}", Scope,
                Evidence with { Pages = [Evidence.Pages.Single() with { Owner = foreign }] }));
        }
        Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse(directive, Scope,
            Evidence with { Items = [Evidence.Items.Single() with { Confirmed = false }] }));
        Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse(directive, Scope, Evidence with { Attachments = [] }));
        Assert.Throws<ReportDocument.Invalid>(() => ReportDocument.Parse(new string('字', 400000), Scope, Evidence));
    }
}
