using System.Globalization;
using System.Text.Json;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;

namespace Emenda.Host.Learning;

internal sealed class ExamReportHandler(ExamReportStore drafts, ExamPublicationService publications,
    ReportSources sources, IConfiguration config) : IExamHandler
{
    public IReadOnlyCollection<string> Operations =>
    [
        "get_exam_report", "get_exam_report_draft", "save_exam_report", "update_exam_report",
        "validate_exam_analysis", "publish_exam_report"
    ];

    public bool Authorized(ExamDelegation call) =>
        call.Caller == config["Emenda:ExamReports:EvidenceCaller"] && call.Actor != Guid.Empty &&
        Operations.Contains(call.Operation);

    internal sealed record Replacement(string Before, string After);
    internal sealed record Edit(int ExpectedRevision, int FormatVersion, string Reason,
        string? Body = null, Replacement? Replace = null);
    private sealed record Read(int? Revision = null);
    private sealed record Validate(int ExpectedRevision, string? Fingerprint = null);
    private sealed record Publish(int ExpectedRevision, int? ExpectedPublished, string Fingerprint);

    internal static object Issue(string code, int? line = null, int? column = null, int? currentRevision = null,
        int? page = null, Guid? itemId = null) =>
        new
        {
            code, severity = "error", location = new { field = line.HasValue ? "body" : "report", line, column, page, itemId },
            currentRevision, recovery = code switch
            {
                "report_revision_changed" or "report_patch_conflict" or "base_version_changed" =>
                    "Read the latest draft, reapply the intended change and use a fresh request ID.",
                "report_sources_changed" or "report_publication_changed" =>
                    "Reload the current inventory and validate the draft again before publishing.",
                "report_review_incomplete" => "Check the analysis and resolve uncertain answers for this paper.",
                "duplicate_loss_credit" => "Keep one allocation per item and use disjoint numbered subparts.",
                "invalid_recovery" or "recovery_exceeds_loss" or "recovery_bound_unknown" =>
                    "Check the rubric, allocated losses and earned total before estimating a conditional gain.",
                "score_out_of_bounds" or "verified_total_conflict" => "Reconcile the recorded score and section totals.",
                "missing_exam_page" or "missing_confirmed_mistake" or "missing_or_invalid_asset" or
                    "report_evidence_removed" or "report_original_unavailable" =>
                    "Refresh the authorized page and confirmed-item inventory and repair the reference.",
                _ => "Check the report format and the indicated field or Markdown location."
            }
        };

    private static ExamReportStore.Access Access(ExamDelegation call) =>
        new(call.Student, call.Exam, call.Subject, call.Actor.ToString(), call.Operation != "get_exam_report");

    public async Task<string?> BaseVersionAsync(ExamDelegation call, CancellationToken ct)
    {
        if (call.Operation is not ("save_exam_report" or "update_exam_report")) return null;
        var draft = await drafts.ReadDraftAsync(Access(call), null, ct);
        return (draft?.Number ?? 0).ToString(CultureInfo.InvariantCulture);
    }

    internal static string Materialize(Edit edit, string? previous)
    {
        if (edit.Body != null && edit.Replace == null) return edit.Body;
        if (edit.Body != null || edit.Replace is not { } patch || previous == null ||
            string.IsNullOrEmpty(patch.Before)) throw new ExtractionException("invalid_report");
        var offset = previous.IndexOf(patch.Before, StringComparison.Ordinal);
        if (offset < 0 || previous.LastIndexOf(patch.Before, StringComparison.Ordinal) != offset)
            throw new ExtractionException("report_patch_conflict", 409);
        return string.Concat(previous.AsSpan(0, offset), patch.After, previous.AsSpan(offset + patch.Before.Length));
    }

    // A report permission does not include inspection of pending question/item pairs.
    private static ReportChecks.Finding[] Findings(ReportChecks.Finding[] issues) =>
        issues.Select(i => i.Location.Field == "review" ? i with
            { Location = i.Location with { ItemId = null } } : i).ToArray();

    private static object Handles(ReportSources.Snapshot snapshot) => new
    {
        pages = snapshot.Originals.Select(p => new { pageId = p.Id, p.Position }),
        confirmedItems = snapshot.Corrections.Select(i => i.Id)
    };

    public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
    {
        if (!Authorized(call)) throw new ExtractionException("report_access_denied", 403);
        var access = Access(call);
        var scope = new ReportEvidence.Scope(call.Caller, call.Student, call.Subject, call.Exam);
        switch (call.Operation)
        {
            case "get_exam_report":
            {
                var read = payload.Read<Read>();
                var published = await publications.ReadAsync(access, read.Revision, ct, includeMarkdown: true);
                return new { published.Publication, published.Profile, published.Digest, body = published.Markdown,
                    formatVersion = published.Document.Version, resources = Handles(published.Sources) };
            }
            case "get_exam_report_draft":
            {
                var read = payload.Read<Read>();
                var draft = await drafts.ReadDraftAsync(access, read.Revision, ct)
                    ?? throw new ExtractionException("report_not_found", 404);
                var source = await sources.ReadAsync(scope, false, ct);
                return new { revision = draft.Number, draft.Body, draft.Digest, draft.FormatVersion,
                    draft.Reason, draft.CreatedAt, resources = Handles(source), fingerprint = source.Fingerprint() };
            }
            case "save_exam_report":
            case "update_exam_report":
            {
                var edit = payload.Read<Edit>();
                var create = call.Operation == "save_exam_report";
                if (create ? edit.ExpectedRevision != 0 || edit.Replace != null : edit.ExpectedRevision <= 0)
                    throw new ExtractionException("invalid_report_action");
                var current = await drafts.ReadDraftAsync(access, null, ct);
                if ((current?.Number ?? 0) != edit.ExpectedRevision)
                    throw new ExamReportStore.Conflict("report_revision_changed", current?.Number ?? 0);
                var body = Materialize(edit, current?.Body);
                var saved = await drafts.SaveDraftAsync(access, new(edit.ExpectedRevision, call.Request,
                    edit.FormatVersion, body, edit.Reason), ct);
                List<object> issues = [];
                try
                {
                    var source = await sources.ReadAsync(scope, false, ct);
                    issues.AddRange(Findings(ReportChecks.Assess(source).Issues));
                    source.Resolve(body, scope);
                }
                catch (ReportDocument.Invalid e) { issues.Add(Issue(e.Message, e.Line, e.Column, page: e.Page, itemId: e.ItemId)); }
                catch (ExtractionException e) when (e.Status == 409) { issues.Add(Issue(e.Code)); }
                return new { revision = saved.Number, saved.Digest, saved.FormatVersion, issues };
            }
            case "validate_exam_analysis":
            {
                var input = payload.Read<Validate>();
                var preview = await publications.PreviewAsync(access, ct);
                if (preview.Revision != input.ExpectedRevision)
                    throw new ExamReportStore.Conflict("report_revision_changed", preview.Revision);
                if (input.Fingerprint != null && input.Fingerprint != preview.Fingerprint)
                    throw new ExamReportStore.Conflict("report_sources_changed", preview.Revision);
                return new { preview.Revision, preview.Published, preview.Fingerprint, preview.Profile,
                    preview.Ready, issues = Findings(preview.Issues) };
            }
            case "publish_exam_report":
            {
                var input = payload.Read<Publish>();
                return await publications.PublishAsync(access, new(input.ExpectedRevision, input.ExpectedPublished,
                    input.Fingerprint, call.Request), ct);
            }
            default: throw new ExtractionException("report_access_denied", 403);
        }
    }
}
