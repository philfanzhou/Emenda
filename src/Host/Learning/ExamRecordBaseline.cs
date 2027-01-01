using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Learning;

internal sealed class ExamRecordBaseline
{
    internal sealed record Page(Guid PageId, int Order, string SourceVersion, string Digest);
    private sealed record Source(Guid Id, int Position, string? Sha, Guid? Annotation, Guid Score, int? Orientation,
        int? Extraction);
    internal Page[] Pages { get; }
    internal string Digest { get; }
    private readonly Dictionary<Guid, Page> index;
    internal object Projection => new
    {
        digest = Digest,
        pages = Pages.Select(p => new { p.PageId, p.Order, p.SourceVersion, p.Digest, availability = "available" })
    };

    internal ExamRecordBaseline(Page[] pages)
    {
        Pages = pages;
        index = pages.ToDictionary(p => p.PageId);
        Digest = ExamRecordValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(pages, JsonSerializerOptions.Web));
    }

    internal static async Task<ExamRecordBaseline> ReadAsync(MistakeDbContext db, ExamDelegation call, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<Source>($"""
            SELECT n.id AS "Id", n.position::int AS "Position", p.sha256 AS "Sha",
                a.edit_token AS "Annotation", e.score_token AS "Score", p.orientation AS "Orientation",
                e.result_version AS "Extraction"
            FROM student_exam e CROSS JOIN LATERAL unnest(e.pages) WITH ORDINALITY AS n(id,position)
            LEFT JOIN worksheet_page p ON p.id=n.id AND p.student_id=e.student_id
            LEFT JOIN student_exam_annotation a ON a.student_id=e.student_id AND a.exam_id=e.id
                AND a.page_id=n.id AND a.position=n.position
            WHERE e.student_id={call.Student} AND e.id={call.Exam} AND e.subject={call.Subject}
            ORDER BY n.position
            """).ToListAsync(ct);
        if (rows.Select(p => p.Id).Distinct().Count() != rows.Count) throw new ExamRecordException("record_unavailable");
        return new(rows.Where(p => p.Sha != null).Select(p =>
            new Page(p.Id, p.Position, ExamRecordValidation.Hash(JsonSerializer.Serialize(p)), p.Sha!)).ToArray());
    }

    internal object Drift(JsonObject body)
    {
        var changes = new List<object>();
        foreach (var page in body["pages"]!.AsArray().OfType<JsonObject>())
        {
            var id = Guid.Parse(page["pageId"]!.ToString());
            index.TryGetValue(id, out var current);
            var recorded = new { sourceVersion = page["sourceVersion"], digest = page["digest"] };
            var kind = current == null ? "source_missing" :
                current.Digest != recorded.digest?.ToString() ? "source_digest_changed" :
                current.SourceVersion != recorded.sourceVersion?.ToString() ? "source_version_changed" : null;
            if (kind != null) changes.Add(new { pageId = id, kind, recorded, current });
        }
        return new { state = changes.Count == 0 ? "none" : "drift_detected", changes };
    }

    internal JsonObject ProjectEvidence(JsonObject fact)
    {
        var result = fact.DeepClone().AsObject();
        var kind = fact["locator"]?["kind"]?.ToString();
        result["approximate"] = kind == "coarse_region";
        index.TryGetValue(Guid.Parse(fact["pageId"]!.ToString()), out var page);
        var reason = page == null ? "source_missing" :
            page.SourceVersion != fact["sourceVersion"]?.ToString() || page.Digest != fact["sourceDigest"]?.ToString()
            ? "source_retired" : null;
        result["availability"] = reason == null ? "available" : "unavailable";
        if (reason != null) result["availabilityReason"] = reason;
        return result;
    }
}
