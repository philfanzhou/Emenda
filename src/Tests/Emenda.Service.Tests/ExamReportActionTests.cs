using Emenda.Host.Learning;
using Emenda.Service.Intake;

namespace Emenda.Service.Tests;

public sealed class ExamReportActionTests
{
    [Fact]
    public void ReplacementsHaveOneExactAnchorAndPreserveSurroundingMarkdown()
    {
        var edit = new ExamReportHandler.Edit(1, 1, "correct explanation", Replace: new("A", "已修订"));
        Assert.Equal("# Report\r\n已修订\r\n", ExamReportHandler.Materialize(edit, "# Report\r\nA\r\n"));
        Assert.Throws<ExtractionException>(() => ExamReportHandler.Materialize(edit, "none"));
        Assert.Throws<ExtractionException>(() => ExamReportHandler.Materialize(edit, "A and A"));
        Assert.Throws<ExtractionException>(() => ExamReportHandler.Materialize(edit with { Body = "both" }, "A"));
        Assert.Throws<ExtractionException>(() => ExamReportHandler.Materialize(edit with { Replace = new("aa", "") }, "aaa"));
    }
}
