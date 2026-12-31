using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Reports;

internal sealed class ReportSources(MistakeDbContext db)
{
    internal sealed record Original(Guid Id, string Sha256, string Mime, int Position, int Width, int Height, int? Orientation,
        Guid? AnnotationVersion, JsonElement? Annotations);
    internal sealed record Correction(Guid Id, string Question, string? Answer, string? Explanation, string ImageVersion);
    internal sealed record Snapshot(string? Title, DateOnly? Date, int Subject, ReportEvidence.Score Score, Guid ScoreToken,
        Original[] Originals, Correction[] Corrections, int? ReviewedCount, int Pending, string ReviewVersion)
    {
        // Validation context is live editor data. Keep it out of published snapshots and content hashes.
        internal ReportChecks.Finding[] ScoreFindings { get; init; } = [];
        internal Guid[] PendingItems { get; init; } = [];
        internal Guid[] AmbiguousItems { get; init; } = [];
        internal Dictionary<Guid, int?> ReviewPages { get; init; } = [];

        public string Fingerprint() => Hash(this);

        public object Visible() => new
        {
            Title, Date, Subject, Score,
            Originals = Originals.Select(p => new { p.Id, p.Position, p.Mime, p.Width, p.Height, p.Orientation, p.Annotations }),
            Corrections = Corrections.Select(i => new { i.Id, i.Question, i.Answer, i.Explanation })
        };

        public bool Retains(Snapshot previous) =>
            previous.Originals.All(old => Originals.Any(p => p.Id == old.Id && p.Sha256 == old.Sha256)) &&
            previous.Corrections.All(old => Corrections.Any(i => i.Id == old.Id && i.ImageVersion == old.ImageVersion));

        public ReportDocument Resolve(string body, ReportEvidence.Scope scope)
        {
            var sections = new[]
            {
                new ReportEvidence.ScoreRow("A", Score.A, Score.MaxA),
                new ReportEvidence.ScoreRow("B", Score.B, Score.MaxB)
            };
            var pages = Originals.Select(p => new ReportEvidence.Page(scope, p.Id, true,
                p.Annotations?.GetProperty("marks").GetArrayLength() > 0)).ToArray();
            var assets = Originals.Select(p => new ReportEvidence.Asset(scope, p.Id, p.Mime, p.Width, p.Height, true)).ToArray();
            var items = Corrections.Select(i => new ReportEvidence.Item(scope, i.Id, true, i.Question, i.Answer, i.Explanation, null)).ToArray();
            return ReportDocument.Parse(body, scope, new ReportEvidence(scope, Title, Date, Score,
                sections.Any(s => s.Earned.HasValue || s.Maximum.HasValue) ? sections : null, pages, items, assets));
        }
    }

    private sealed record ReviewRow(Guid Item, bool Uncertain, int? Page);
    private sealed record Paper(string? Title, DateOnly? Date, decimal? Score, decimal? Max, decimal? A, decimal? MaxA,
        decimal? B, decimal? MaxB, Guid Token, int? Reviewed, int? AnalysisVersion, int? Incorrect, int? Uncertain, Guid[] Pages);
    private sealed record PageRow(Guid Id, string Sha256, string Mime, int Position, int Width, int Height, int? Orientation,
        Guid? AnnotationVersion, string? Annotations);

    internal static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    internal async Task<Snapshot> ReadAsync(ReportEvidence.Scope scope, bool publishing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(scope.Caller) || scope.Caller != db.CallerScope || scope.Subject is < 1 or > 9)
            throw new ExtractionException("report_access_denied", 403);
        if (publishing)
        {
            // Serialize changes to metadata, original order and the first annotation on a page.
            var id = await db.Database.SqlQuery<Guid?>($"""
                SELECT id AS "Value" FROM student_exam
                WHERE student_id={scope.Student} AND id={scope.Exam} AND subject={scope.Subject} FOR UPDATE
                """).SingleOrDefaultAsync(ct);
            if (id == null) throw new ExtractionException("exam_not_found", 404);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT id FROM worksheet_page WHERE student_id={scope.Student} AND id IN
                    (SELECT unnest(pages) FROM student_exam WHERE student_id={scope.Student} AND id={scope.Exam})
                    ORDER BY id FOR SHARE;
                SELECT id FROM mistake_item WHERE student_id={scope.Student} AND source_exam_id={scope.Exam} FOR SHARE
                """, ct);
        }
        var paper = await db.Database.SqlQuery<Paper>($"""
            SELECT title AS "Title", exam_date AS "Date", score AS "Score", max_score AS "Max",
                score_a AS "A", max_score_a AS "MaxA", score_b AS "B", max_score_b AS "MaxB",
                score_token AS "Token", result_total AS "Reviewed", result_version AS "AnalysisVersion",
                result_incorrect AS "Incorrect", result_uncertain AS "Uncertain", pages AS "Pages"
            FROM student_exam WHERE student_id={scope.Student} AND id={scope.Exam} AND subject={scope.Subject}
            """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("exam_not_found", 404);

        var pages = await db.Database.SqlQuery<PageRow>($"""
            SELECT p.id AS "Id", p.sha256 AS "Sha256", p.content_type AS "Mime", n.position::int AS "Position", p.width AS "Width",
                p.height AS "Height", p.orientation AS "Orientation", a.edit_token AS "AnnotationVersion",
                a.document_json::text AS "Annotations"
            FROM unnest({paper.Pages}::uuid[]) WITH ORDINALITY AS n(id,position)
            JOIN worksheet_page p ON p.id=n.id AND p.student_id={scope.Student}
            LEFT JOIN student_exam_annotation a ON a.student_id=p.student_id AND a.exam_id={scope.Exam}
                AND a.page_id=p.id AND a.position=n.position
            ORDER BY n.position
            """).ToListAsync(ct);
        if (pages.Count == 0 || pages.Count != paper.Pages.Length || !pages.Select(p => p.Id).SequenceEqual(paper.Pages))
            throw new ExtractionException("report_original_unavailable", 409);
        var originals = pages.Select(p => new Original(p.Id, p.Sha256, p.Mime, p.Position, p.Width, p.Height, p.Orientation,
            p.AnnotationVersion, p.Annotations == null ? null : VisibleMarks(p.Annotations))).ToArray();
        var rows = await db.LearningItems(scope.Student)
            .Where(i => i.StudentId == scope.Student && i.SourceExamId == scope.Exam && i.Subject == scope.Subject)
            .OrderBy(i => i.CreatedAt).ThenBy(i => i.Id)
            .Select(i => new { i.Id, i.ReviewStatus, i.Content, i.SourceRegions, i.UpdatedAt, i.ReviewedAt }).ToListAsync(ct);
        var items = rows.Where(i => i.ReviewStatus == (int)ReviewStatus.Confirmed).Select(i =>
        {
            using var content = JsonDocument.Parse(i.Content);
            string? Text(string name) => content.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new Correction(i.Id, Text("statement") ?? "", Text("referenceAnswer"), Text("explanation"), Hash(i.SourceRegions));
        }).ToArray();
        var split = paper.A.HasValue || paper.MaxA.HasValue || paper.B.HasValue || paper.MaxB.HasValue;
        var score = new ReportEvidence.Score(split ? paper.A + paper.B : paper.Score,
            split ? paper.MaxA + paper.MaxB : paper.Max, paper.A, paper.MaxA, paper.B, paper.MaxB);
        var pending = rows.Where(r => r.ReviewStatus is (int)ReviewStatus.PendingReview or (int)ReviewStatus.Unspecified)
            .Select(r => r.Id).ToArray();
        var review = pending.Length == 0 ? [] : await db.Database.SqlQuery<ReviewRow>($"""
            SELECT q.item_id AS "Item", bool_or(a.question->'question'->>'outcome'='unknown') AS "Uncertain",
                min(array_position(e.pages, p.id)) AS "Page"
            FROM student_exam e JOIN extraction_job j ON e.analysis_job=j.id AND j.student_id=e.student_id
            JOIN extraction_revision v ON v.job_id=j.id AND v.version=j.version
            JOIN extraction_question q ON q.job_id=j.id AND q.active
            JOIN LATERAL jsonb_array_elements(v.snapshot_json->'questions') AS a(question) ON
                a.question->>'itemId'=q.item_id::text
            LEFT JOIN LATERAL jsonb_array_elements(j.sources_json) AS s(original) ON
                s.original->>'id'=a.question->'question'->'regions'->0->>'sourceId'
            LEFT JOIN worksheet_page p ON p.student_id=e.student_id AND p.id=ANY(e.pages)
                AND p.sha256=s.original->>'sha256'
            WHERE e.student_id={scope.Student} AND e.id={scope.Exam} AND e.subject={scope.Subject}
                AND j.caller={"caller:" + scope.Caller} AND q.item_id=ANY({pending})
            GROUP BY q.item_id
            """).ToArrayAsync(ct);
        return new Snapshot(paper.Title, paper.Date, scope.Subject, score, paper.Token, originals, items, paper.Reviewed,
            pending.Length + (paper.Uncertain ?? 0),
            Hash(new { paper.AnalysisVersion, paper.Incorrect, paper.Uncertain,
                items = rows.Select(i => new { i.Id, i.ReviewStatus, i.UpdatedAt, i.ReviewedAt, i.Content }) }))
        {
            ScoreFindings = ReportChecks.Scores(score with { Earned = paper.Score, Maximum = paper.Max }),
            PendingItems = pending, AmbiguousItems = review.Where(r => r.Uncertain).Select(r => r.Item).ToArray(),
            ReviewPages = review.ToDictionary(r => r.Item, r => r.Page)
        };
    }

    // Annotation validation permits extra fields for forward compatibility. Never copy them to a learner.
    private static JsonElement VisibleMarks(string json)
    {
        using var document = JsonDocument.Parse(json);
        var marks = document.RootElement.GetProperty("marks").EnumerateArray().Select(m =>
        {
            var type = m.GetProperty("type").GetString();
            var fields = m.EnumerateObject().Where(p => p.Name is "id" or "batchId" or "type" or "color" or "width" ||
                type == "text" && p.Name is "x" or "y" or "text" or "fontSize" ||
                type == "check" && p.Name is "x" or "y" or "size")
                .ToDictionary(p => p.Name, p => p.Value);
            if (m.TryGetProperty("points", out var points))
                fields["points"] = JsonSerializer.SerializeToElement(points.EnumerateArray().Select(p =>
                    new { x = p.GetProperty("x").GetDouble(), y = p.GetProperty("y").GetDouble() }));
            return fields;
        });
        return JsonSerializer.SerializeToElement(new { version = 1, marks });
    }
}
