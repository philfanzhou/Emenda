using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;

namespace Emenda.Service.Tests;

public sealed class ReportChecksTests
{
    private static readonly ReportEvidence.Scope Scope = new("caller", "fixture", 2, Guid.NewGuid());
    private static readonly Guid First = Guid.NewGuid(), Second = Guid.NewGuid();

    private static ReportDocument Parse(string text, decimal? earned = 95) =>
        ReportDocument.Parse(text, Scope, new(Scope, null, null, new(earned, 100), null, [],
            [new(Scope, First, true, "First", null, null, null), new(Scope, Second, true, "Second", null, null, null)], []));

    private static string Allocation(Guid id, string part, int loss = 2, int gain = 1) =>
        $"::recovery{{item=\"{id}\" part=\"{part}\" loss={loss} gain={gain}}}";

    [Theory]
    [InlineData("4", "4.1")]
    [InlineData("4.1.2", "4.1")]
    [InlineData("4.1", "4.1")]
    public void ParentAndChildCreditCannotOverlapInEitherOrder(string part, string duplicate)
    {
        var error = Assert.Throws<ReportDocument.Invalid>(() =>
            Parse(Allocation(First, part) + "\n\n" + Allocation(Second, duplicate)));
        Assert.Equal("duplicate_loss_credit", error.Message);
        Assert.Equal(Second, error.ItemId);
        Assert.Equal(3, error.Line);
    }

    [Fact]
    public void ConditionalGainsRequireDistinctConfirmedEvidenceAndKnownBounds()
    {
        var first = Allocation(First, "1.1");
        Assert.Equal(2, Parse(first + "\n\n" + Allocation(Second, "1.10")).Blocks.Count);
        Assert.Equal("duplicate_loss_credit", Assert.Throws<ReportDocument.Invalid>(() =>
            Parse(first + "\n\n" + Allocation(First, "2"))).Message);
        Assert.Equal("recovery_exceeds_loss", Assert.Throws<ReportDocument.Invalid>(() =>
            Parse(first + "\n\n" + Allocation(Second, "2", 4))).Message);
        Assert.Equal("invalid_recovery", Assert.Throws<ReportDocument.Invalid>(() =>
            Parse(Allocation(First, "2", 1, 2))).Message);
        Assert.Equal("recovery_bound_unknown", Assert.Throws<ReportDocument.Invalid>(() => Parse(first, null)).Message);
        Assert.Equal("missing_confirmed_mistake", Assert.Throws<ReportDocument.Invalid>(() =>
            Parse(Allocation(Guid.NewGuid(), "7"))).Message);
        Assert.Equal(7, Assert.Throws<ReportDocument.Invalid>(() => Parse("::exam-page{page=7}")).Page);
    }

    [Fact]
    public void OnlyStructuredScoresAreCheckedAndHeadingsStayOptional()
    {
        Assert.Single(Parse("Possible gain after checking units.").Blocks);
        Assert.Equal(3, Parse("# Next attempt\n\n## Check units\n\n" + Allocation(First, "3")).Blocks.Count);
        Assert.Contains(ReportChecks.Scores(new(0, 10, 0, 6, 1, 4)), i => i.Code == "verified_total_conflict");
        Assert.Contains(ReportChecks.Scores(new(0, 10, 0, 6, 0, 3)), i => i.Code == "verified_total_conflict");
        Assert.Contains(ReportChecks.Scores(new(0, 10, 7, 6)), i => i.Code == "score_out_of_bounds");
        Assert.Empty(ReportChecks.Scores(new(0, 100, 0, 50, 0, 50)));
        var warnings = ReportChecks.Scores(new(null, 100, 0, 50, null, 50));
        Assert.All(warnings, i => Assert.Equal("warning", i.Severity));
        Assert.Contains(warnings, i => i.Code == "partial_section_score");
        var reviewed = new ReportSources.Snapshot(null, null, 2, new(null, 100), Guid.NewGuid(),
            [new(Guid.NewGuid(), "hash", "image/png", 1, 100, 100, 1, null, null)], [], 10, 0, "v1")
            { ScoreFindings = warnings };
        ReportChecks.RequirePublishable(reviewed);
        var pending = reviewed with { Pending = 1, PendingItems = [First], AmbiguousItems = [First] };
        Assert.Contains(ReportChecks.Assess(pending).Issues, i => i.Code == "ambiguous_answer" && i.Location.ItemId == First);
        Assert.Throws<ExtractionException>(() => ReportChecks.RequirePublishable(pending));
    }
}
