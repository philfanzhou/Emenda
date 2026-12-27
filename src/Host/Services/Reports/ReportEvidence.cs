namespace Emenda.Host.Services.Reports;

/// <summary>Only learner-visible data may be placed in the resolved document.</summary>
internal sealed record ReportEvidence(
    ReportEvidence.Scope Owner, string? Title, DateOnly? Date, ReportEvidence.Score Recorded,
    IReadOnlyList<ReportEvidence.ScoreRow>? Breakdown, IReadOnlyList<ReportEvidence.Page> Pages,
    IReadOnlyList<ReportEvidence.Item> Items, IReadOnlyList<ReportEvidence.Asset> Attachments)
{
    internal sealed record Scope(string Caller, string Student, int Subject, Guid Exam);
    internal sealed record Score(decimal? Earned, decimal? Maximum, decimal? A = null, decimal? MaxA = null,
        decimal? B = null, decimal? MaxB = null);
    internal sealed record ScoreRow(string Label, decimal? Earned, decimal? Maximum);
    internal sealed record Page(Scope Owner, Guid Id, bool Available, bool MarksAvailable);
    internal sealed record Item(Scope Owner, Guid Id, bool Confirmed, string Question, string? Answer,
        string? Explanation, Guid? Picture);
    internal sealed record Asset(Scope Owner, Guid Id, string Mime, int Width, int Height, bool Available);
}
