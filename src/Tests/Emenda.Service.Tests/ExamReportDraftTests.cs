using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;

namespace Emenda.Service.Tests;

public sealed class ExamReportDraftTests
{
    [Fact]
    public void ValidateExactTextAndEncoding()
    {
        var edit = new ExamReportStore.Edit(0, Guid.NewGuid(), 1, "# Free heading\n\nUnicode λ", "Create");
        Assert.NotEqual(ExamReportStore.Validate(edit), ExamReportStore.Validate(edit with { Body = edit.Body + "\n" }));
        foreach (var invalid in new[]
        {
            edit with { FormatVersion = 0 }, edit with { ExpectedRevision = -1 }, edit with { RequestKey = Guid.Empty },
            edit with { Body = " " }, edit with { Body = "A\0B" }, edit with { Body = "\ud800" },
            edit with { Reason = "" }, edit with { Body = new string('题', 400000) }
        }) Assert.Throws<ExtractionException>(() => ExamReportStore.Validate(invalid));
    }
}
