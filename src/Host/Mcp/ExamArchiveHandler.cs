using System.Text.Json;
using Emenda.Database;
using Emenda.Host.Services.Records;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Mcp;

internal sealed class ExamArchiveHandler(MistakeDbContext db, ExtractionService extraction, ExamTeaching? teaching = null) : IExamHandler
{
    public IReadOnlyCollection<string> Operations =>
    [
        "list_exams", "get_exam", "get_exam_page", "get_exam_annotations", "get_exam_analysis_context",
        "save_exam_score", "preview_exam_annotations", "save_exam_annotations"
    ];

    private sealed record ListRequest(int Page = 1);
    private sealed record Empty;
    private sealed record PageRequest(int Position, Guid PageId);
    private sealed record Pending(Guid UploadRequestId, string Sha256);
    private sealed record Edit(int Position, Guid PageId, Guid? BaseEditToken, JsonElement? Document);
    internal sealed record Grade(Guid ScoreToken, string Provenance, decimal? Score = null, decimal? MaxScore = null,
        decimal? ScoreA = null, decimal? MaxScoreA = null, decimal? ScoreB = null, decimal? MaxScoreB = null);
    private sealed record State(int Revision, int? Published, int? AnalysisVersion, string? Status);

    private Task<ReportSources.Snapshot> ReadAsync(ExamDelegation call, CancellationToken ct) =>
        new ReportSources(db).ReadAsync(new(call.Caller, call.Student, call.Subject, call.Exam), false, ct);

    public async Task<string?> BaseVersionAsync(ExamDelegation call, CancellationToken ct) =>
        call.Operation == "save_exam_annotations" ? (await ReadAsync(call, ct)).Fingerprint() : null;

    private async Task<string> ProvenanceAsync(ExamDelegation call, ReportSources.Snapshot snapshot, CancellationToken ct) =>
        await db.Database.SqlQuery<string>($"""
            SELECT receipt::jsonb->'data'->>'provenance' AS "Value" FROM exam_operation
            WHERE caller={call.Caller} AND student_id={call.Student} AND exam_id={call.Exam}
              AND receipt::jsonb->'data'->>'scoreToken'={snapshot.ScoreToken.ToString()}
            """).SingleOrDefaultAsync(ct) ?? (snapshot.Score.Earned == null && snapshot.Score.A == null &&
                snapshot.Score.B == null ? "unknown" : "recorded");

    public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
    {
        if (call.Operation == "list_exams")
        {
            var page = payload.Read<ListRequest>().Page;
            if (page is < 1 or > 100000) throw new ExtractionException("invalid_page");
            var rows = await ExtractionEndpoints.Exams(db, call.Student).Where(e => e.Subject == call.Subject)
                .OrderByDescending(e => e.ExamDate).ThenBy(e => e.Id)
                .Skip((page - 1) * 20).Take(21).Select(e => new { e.Id, e.Title, e.ExamDate, e.PageCount }).ToListAsync(ct);
            return new { items = rows.Take(20), page, hasMore = rows.Count > 20 };
        }

        var snapshot = await ReadAsync(call, ct);
        if (call.Operation == "save_exam_score")
        {
            var input = payload.Read<Grade>();
            if (snapshot.ScoreToken != input.ScoreToken) throw new ExtractionException("score_conflict", 409);
            var score = Reconcile(input, snapshot.Score);
            if (input.Provenance == "provisional" && await ProvenanceAsync(call, snapshot, ct) is "school" or "recorded")
                throw new ExtractionException("preserve_recorded_score", 409);
            var token = await ExtractionEndpoints.TryUpdateExamAsync(db, call.Student, call.Exam, score, call.Subject, ct)
                ?? throw new ExtractionException("score_conflict", 409);
            return new { scoreToken = token, input.Provenance, score = score.Earned, maxScore = score.Possible,
                score.ScoreA, score.MaxScoreA, score.ScoreB, score.MaxScoreB };
        }
        if (call.Operation is "get_exam" or "get_exam_analysis_context")
        {
            payload.Read<Empty>();
            var inventory = snapshot.Originals.Select(p => new { p.Id, p.Position, p.Sha256, p.Width, p.Height,
                p.Mime, p.Orientation, p.AnnotationVersion, markCount = p.Annotations?.GetProperty("marks").GetArrayLength() ?? 0 });
            var provenance = await ProvenanceAsync(call, snapshot, ct);
            var details = new { id = call.Exam, snapshot.Title, snapshot.Date, snapshot.Subject, snapshot.Score,
                snapshot.ScoreToken, provenance, pages = inventory, fingerprint = snapshot.Fingerprint() };
            if (call.Operation == "get_exam") return details;

            var state = await db.Database.SqlQuery<State>($"""
                SELECT COALESCE(r.latest_revision,0) AS "Revision", r.published_revision AS "Published",
                    COALESCE(j.version,e.result_version) AS "AnalysisVersion", j.status AS "Status"
                FROM student_exam e LEFT JOIN exam_report r ON r.student_id=e.student_id AND r.exam_id=e.id
                    AND EXISTS (SELECT FROM exam_report_revision v WHERE v.report_id=r.id
                        AND v.revision=r.latest_revision AND v.subject=e.subject)
                LEFT JOIN extraction_job j ON j.id=e.analysis_job AND j.student_id=e.student_id AND j.caller={"caller:" + call.Caller}
                WHERE e.id={call.Exam} AND e.student_id={call.Student} AND e.subject={call.Subject}
                """).SingleAsync(ct);
            var checks = new List<string>();
            if (snapshot.Score.Earned == null) checks.Add("score_unknown");
            if (snapshot.Score.Maximum == null) checks.Add("maximum_unknown");
            if (snapshot.Pending > 0) checks.Add("review_pending");
            if (snapshot.ReviewedCount == null && state.AnalysisVersion is null or 0) checks.Add("analysis_missing");
            if (state.Revision == 0 || state.Published != state.Revision) checks.Add("publication_pending");
            // R06 signs a single permitted operation. The gateway owns the rest of the grant.
            return new { exam = details, state, checks, snapshot.Pending, snapshot.ReviewedCount,
                permittedActions = new[] { "emenda_" + call.Operation }, actionDiscovery = "tools/list",
                versions = new { provider = 1, annotation = 1, report = 1,
                    skill = teaching?.InstalledVersion, guide = teaching?.InstalledVersion } };
        }

        var editing = call.Operation is "preview_exam_annotations" or "save_exam_annotations";
        if (call.Operation == "preview_exam_annotations" && payload.TryGetProperty("uploadRequestId", out _))
        {
            var pending = payload.Read<Pending>();
            var upload = call with { Operation = "save_exam_annotations", Request = pending.UploadRequestId };
            payload = await ExamTransport.PendingAsync(db, upload, snapshot.Fingerprint(), pending.Sha256, ct);
        }
        var edit = editing ? payload.Read<Edit>() : null;
        var target = edit == null ? payload.Read<PageRequest>() : new PageRequest(edit.Position, edit.PageId);
        var pageInfo = snapshot.Originals.SingleOrDefault(p => p.Position == target.Position && p.Id == target.PageId)
            ?? throw new ExtractionException("page_not_found", 404);
        var document = pageInfo.Annotations ?? JsonSerializer.SerializeToElement(new { version = 1, marks = Array.Empty<object>() });
        if (edit != null)
        {
            if (edit.BaseEditToken != pageInfo.AnnotationVersion) throw new ExtractionException("annotation_conflict", 409);
            if (edit.Document is { } candidate) document = ExamOverlay.Validate(document, candidate);
            if (call.Operation == "save_exam_annotations")
            {
                if (edit.Document == null) throw new ExtractionException("invalid_annotation");
                var token = await ExtractionEndpoints.StoreAnnotationAsync(call.Student, call.Exam, target.Position,
                    new(call.Actor, call.Subject, edit.BaseEditToken, document), db, ct);
                return new { target.Position, target.PageId, editToken = token, count = document.GetProperty("marks").GetArrayLength() };
            }
        }
        if (call.Operation == "get_exam_annotations")
            return new { target.Position, target.PageId, editToken = pageInfo.AnnotationVersion, document, scoreSources = ScoreSource.Read(document) };
        var (bytes, mime) = await extraction.ReadPageAsync(call.Student, target.PageId, "full", ct, call.Exam);
        var metadata = new { target.Position, target.PageId, pageInfo.Width, pageInfo.Height, pageInfo.Orientation,
            pageInfo.Sha256, editToken = pageInfo.AnnotationVersion };
        if (!editing) return new ExamImage(metadata, bytes, mime);
        return new ExamImage(new { page = metadata, document }, ExamOverlay.Paint(bytes, mime, document), "image/png");
    }

    internal static ExtractionEndpoints.ExamScore Reconcile(Grade grade, ReportEvidence.Score existing)
    {
        var score = new ExtractionEndpoints.ExamScore(grade.Score, grade.MaxScore, grade.ScoreA, grade.MaxScoreA,
            grade.ScoreB, grade.MaxScoreB, grade.ScoreToken);
        if (grade.Provenance is not ("school" or "provisional") || !score.ValidScore ||
            grade.Score.HasValue && grade.Score != score.Earned || grade.MaxScore.HasValue && grade.MaxScore != score.Possible ||
            grade.Score == null && grade.ScoreA == null && grade.ScoreB == null)
            throw new ExtractionException("invalid_score");
        static bool Changes(decimal? saved, decimal? next) => saved.HasValue && saved != next;
        if (Changes(existing.Earned, score.Earned) || Changes(existing.Maximum, score.Possible) ||
            Changes(existing.A, score.ScoreA) || Changes(existing.MaxA, score.MaxScoreA) ||
            Changes(existing.B, score.ScoreB) || Changes(existing.MaxB, score.MaxScoreB))
            throw new ExtractionException("recorded_score_disagrees", 409);
        return score;
    }
}
