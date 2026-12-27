using System.Globalization;
using System.Text.RegularExpressions;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Reports;

internal static class ReportChecks
{
    internal sealed record Location(string Field, int? Line = null, int? Column = null, int? Page = null, Guid? ItemId = null);
    internal sealed record Finding(string Code, string Severity, Location Location, string Recovery);
    internal sealed record Assessment(bool Ready, Finding[] Issues);

    internal static Finding[] Scores(ReportEvidence.Score raw)
    {
        var issues = new List<Finding>();
        void Bounds(string field, decimal? earned, decimal? maximum)
        {
            if (earned is < 0 || maximum is <= 0 || earned > maximum)
                issues.Add(new("score_out_of_bounds", "error", new(field), "Verify the awarded score and maximum against the rubric."));
        }
        Bounds("score", raw.Earned, raw.Maximum);
        Bounds("scoreA", raw.A, raw.MaxA);
        Bounds("scoreB", raw.B, raw.MaxB);
        var split = raw.A.HasValue || raw.MaxA.HasValue || raw.B.HasValue || raw.MaxB.HasValue;
        if (split)
        {
            if (raw.A == null || raw.B == null || raw.MaxA == null || raw.MaxB == null)
                issues.Add(new("partial_section_score", "warning", new("sections"), "Leave unrecorded section values unknown."));
            if (raw.Earned.HasValue && raw.A.HasValue && raw.B.HasValue && raw.Earned != raw.A + raw.B ||
                raw.Maximum.HasValue && raw.MaxA.HasValue && raw.MaxB.HasValue && raw.Maximum != raw.MaxA + raw.MaxB)
                issues.Add(new("verified_total_conflict", "error", new("sections"), "Reconcile earned and possible totals separately."));
        }
        if (split ? raw.A + raw.B == null || raw.MaxA + raw.MaxB == null : raw.Earned == null || raw.Maximum == null)
            issues.Add(new("score_incomplete", "warning", new("score"), "Describe gaps without assigning a zero."));
        return issues.ToArray();
    }

    internal static Assessment Assess(ReportSources.Snapshot source)
    {
        List<Finding> issues = [.. source.ScoreFindings];
        foreach (var page in source.Originals)
            if (page.Id == Guid.Empty || page.Width <= 0 || page.Height <= 0 ||
                page.Mime is not ("image/png" or "image/jpeg") || string.IsNullOrWhiteSpace(page.Sha256))
                issues.Add(new("report_original_unavailable", "error", new("pages", Page: page.Position),
                    "Recover and verify this original before publishing."));
        foreach (var duplicate in source.Originals.GroupBy(p => p.Id).Where(g => g.Count() > 1))
            issues.Add(new("duplicate_original", "error", new("pages", Page: duplicate.Last().Position),
                "Resolve the repeated page reference and recheck the order."));
        foreach (var id in source.PendingItems)
            issues.Add(new("pending_decision", "warning", new("review", Page: source.ReviewPages.GetValueOrDefault(id),
                ItemId: id), "Inspect this item with review authority."));
        foreach (var id in source.AmbiguousItems)
            issues.Add(new("ambiguous_answer", "warning", new("review", Page: source.ReviewPages.GetValueOrDefault(id), ItemId: id),
                "Check the final answer against the original or request a clearer picture."));
        if (source.Pending > source.PendingItems.Length && source.AmbiguousItems.Length == 0)
            issues.Add(new("ambiguous_answer", "warning", new("review"), "Resolve the recorded uncertain judgments."));
        if (source.Pending != 0 || source.ReviewedCount == null && source.Corrections.Length == 0)
            issues.Add(new("report_review_incomplete", "warning", new("review"), "Keep the draft private until review is complete."));
        return new(!issues.Any(i => i.Severity == "error" || i.Code == "report_review_incomplete"), issues.ToArray());
    }

    internal static void RequirePublishable(ReportSources.Snapshot source)
    {
        var check = Assess(source);
        if (!check.Ready) throw new ExtractionException(check.Issues.First(i =>
            i.Severity == "error" || i.Code == "report_review_incomplete").Code, 409);
    }

    // The author supplies a structured allocation. The server verifies references, non-overlap
    // and arithmetic. The marking scheme and the proposed counterfactual still require review.
    internal sealed class Recovery(ReportEvidence evidence)
    {
        private readonly HashSet<string> parts = new(StringComparer.Ordinal);
        private readonly HashSet<string> ancestors = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> credited = [];
        private decimal allocated;
        private static readonly Regex Pattern = new(
            """\A::recovery\{item="(?<item>[0-9a-fA-F-]{36})" part="(?<part>[1-9][0-9]{0,3}(?:\.[1-9][0-9]{0,3}){0,5})" loss=(?<loss>[0-9]{1,6}(?:\.[0-9]{1,2})?) gain=(?<gain>[0-9]{1,6}(?:\.[0-9]{1,2})?)\}\z""",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        internal ReportDocument.Node Resolve(string text, int line, int column)
        {
            var m = Pattern.Match(text);
            if (!m.Success || !Guid.TryParseExact(m.Groups["item"].Value, "D", out var item))
                throw new ReportDocument.Invalid("invalid_recovery", line, column);
            ReportDocument.Invalid Error(string code) => new(code, line, column, itemId: item);
            if (!evidence.Items.Any(i => i.Id == item && i.Confirmed && i.Owner == evidence.Owner))
                throw Error("missing_confirmed_mistake");
            var part = m.Groups["part"].Value;
            var loss = decimal.Parse(m.Groups["loss"].Value, CultureInfo.InvariantCulture);
            var gain = decimal.Parse(m.Groups["gain"].Value, CultureInfo.InvariantCulture);
            if (loss <= 0 || gain <= 0 || gain > loss) throw Error("invalid_recovery");
            if (!credited.Add(item) || !parts.Add(part) || ancestors.Contains(part)) throw Error("duplicate_loss_credit");
            for (var i = part.IndexOf('.'); i >= 0; i = part.IndexOf('.', i + 1))
            {
                if (parts.Contains(part[..i])) throw Error("duplicate_loss_credit");
                ancestors.Add(part[..i]);
            }
            if (evidence.Recorded is not { Earned: decimal earned, Maximum: decimal maximum })
                throw Error("recovery_bound_unknown");
            allocated += loss;
            if (allocated > maximum - earned) throw Error("recovery_exceeds_loss");
            var message = FormattableString.Invariant($"第 {part} 题记录失分 {loss} 分，若完成相应检查，预计可挽回 {gain} 分。此估计不计入实际成绩。");
            return new("paragraph", line, Children: [new("text", line, Text: message)]);
        }
    }
}
