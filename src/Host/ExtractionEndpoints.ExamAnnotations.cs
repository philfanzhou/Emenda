using System.Text.Json;
using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    internal sealed record AnnotationWrite(Guid TeacherId, int Subject, Guid? BaseEditToken, JsonElement Document);
    private sealed record StoredAnnotation(string? Document, Guid? EditToken);

    private static void MapExamAnnotations(RouteGroupBuilder exams)
    {
        const string page = "/{id:guid}/pages/{position:int}/annotation";
        exams.MapGet(page, ReadAnnotationAsync);
        exams.MapPut(page, WriteAnnotationAsync).WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024));
        exams.MapGet("/{id:guid}/annotations/summary", async (string student, Guid id, int? subject,
            MistakeDbContext db, CancellationToken ct) =>
        {
            var positions = await db.Database.SqlQuery<int>($"""
                SELECT a.position AS "Value"
                FROM student_exam_annotation a JOIN student_exam e ON e.student_id=a.student_id AND e.id=a.exam_id
                WHERE e.student_id={student} AND e.id={id} AND e.subject IS NOT DISTINCT FROM COALESCE({subject}::int,e.subject)
                  AND e.pages[a.position]=a.page_id AND jsonb_array_length(a.document_json->'marks')>0
                ORDER BY a.position
                """).ToListAsync(ct);
            return Ok(new { positions });
        });
    }

    private static async Task<IResult> ReadAnnotationAsync(string student, Guid id, int position, int? subject,
        MistakeDbContext db, CancellationToken ct)
    {
        var row = await db.Database.SqlQuery<StoredAnnotation>($"""
            SELECT a.document_json::text AS "Document", a.edit_token AS "EditToken"
            FROM student_exam e LEFT JOIN student_exam_annotation a ON a.student_id=e.student_id
                AND a.exam_id=e.id AND a.position={position} AND a.page_id=e.pages[{position}]
            WHERE e.student_id={student} AND e.id={id} AND e.pages[{position}] IS NOT NULL
                AND e.subject IS NOT DISTINCT FROM COALESCE({subject}::int,e.subject)
            """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("exam_not_found", 404);
        return Ok(new { document = JsonSerializer.Deserialize<JsonElement>(row.Document ?? """{"version":1,"marks":[]}"""), row.EditToken });
    }

    // Like the exam details endpoint, the signed portal is the authorization boundary.
    // The teacher portal supplies the authenticated actor and the subject it just authorized.
    private static async Task<IResult> WriteAnnotationAsync(string student, Guid id, int position, AnnotationWrite input,
        MistakeDbContext db, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var editToken = await StoreAnnotationAsync(student, id, position, input, db, ct);
        await transaction.CommitAsync(ct);
        return Ok(new { editToken });
    }

    internal static async Task<Guid> StoreAnnotationAsync(string student, Guid id, int position, AnnotationWrite input,
        MistakeDbContext db, CancellationToken ct, bool publishMarking = false)
    {
        if (input.TeacherId == Guid.Empty || input.Subject is < MinExamSubject or > MaxExamSubject ||
            !ValidAnnotation(input.Document)) throw new ExtractionException("invalid_annotation");

        // Hold the subject stable across the write, including simultaneous metadata changes.
        var page = await db.Database.SqlQuery<Guid?>($"""
            SELECT pages[{position}] AS "Value" FROM student_exam
            WHERE student_id={student} AND id={id} AND subject={input.Subject} FOR SHARE
            """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("exam_not_found", 404);
        var editToken = Guid.NewGuid();
        var incoming = System.Text.Json.Nodes.JsonNode.Parse(input.Document.GetRawText())!.AsObject();
        if (!publishMarking)
        {
            incoming.Remove("marking");
            if (incoming["reviewMeta"] is System.Text.Json.Nodes.JsonObject meta &&
                meta["origin"]?.ToString() == "marking")
                meta["origin"] = "editor";
        }
        var json = incoming.ToJsonString();
        var changed = input.BaseEditToken is Guid expected
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE student_exam_annotation SET document_json={json}::jsonb ||
                    CASE WHEN NOT {publishMarking} AND document_json ? 'marking'
                        THEN jsonb_build_object('marking',document_json->'marking') ELSE jsonb_build_object() END,
                    edit_token={editToken},
                    updated_by={input.TeacherId}, updated_at=now()
                WHERE student_id={student} AND exam_id={id} AND position={position} AND page_id={page}
                    AND edit_token={expected}
                """, ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO student_exam_annotation(student_id,exam_id,position,page_id,document_json,edit_token,updated_by,updated_at)
                VALUES({student},{id},{position},{page},{json}::jsonb,{editToken},{input.TeacherId},now())
                ON CONFLICT DO NOTHING
                """, ct);
        if (changed != 1) throw new ExtractionException("annotation_conflict", 409);
        return editToken;
    }

    internal static bool ValidAnnotation(JsonElement document)
    {
        static bool Number(JsonElement obj, string name, double min = 0, double max = 1) =>
            obj.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number &&
            n.TryGetDouble(out var value) && value >= min && value <= max;
        static bool Point(JsonElement point) => point.ValueKind == JsonValueKind.Object &&
            Number(point, "x", -0.05, 1.05) && Number(point, "y", -0.05, 1.05);
        static string? Field(JsonElement mark, string key) =>
            mark.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        if (document.ValueKind != JsonValueKind.Object || !Number(document, "version", 1, 1) ||
            !document.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array ||
            marks.GetArrayLength() > 2000) return false;
        var raw = document.GetRawText();
        if (raw.Length > 1_000_000 || raw.Contains(@"\u0000", StringComparison.Ordinal)) return false;
        var ids = new HashSet<string>();
        foreach (var mark in marks.EnumerateArray())
        {
            if (mark.ValueKind != JsonValueKind.Object || Field(mark, "id") is not { Length: > 0 and <= 128 } id ||
                !ids.Add(id) || Field(mark, "batchId") is not { Length: > 0 and <= 128 } ||
                Field(mark, "color") is not { Length: 7 } color || color[0] != '#' || !color.Skip(1).All(char.IsAsciiHexDigit) ||
                !Number(mark, "width")) return false;
            var type = Field(mark, "type");
            if (type != "pen" && mark.TryGetProperty("points", out _)) return false;
            var valid = type switch
            {
                "pen" => mark.TryGetProperty("points", out var points) && points.ValueKind == JsonValueKind.Array &&
                    points.GetArrayLength() >= 2 && points.EnumerateArray().All(Point),
                "check" => Point(mark) && Number(mark, "size"),
                "text" => Point(mark) && Number(mark, "fontSize") && Field(mark, "text") is { Length: > 0 and <= 200 },
                _ => false
            };
            if (!valid) return false;
        }
        return true;
    }
}
