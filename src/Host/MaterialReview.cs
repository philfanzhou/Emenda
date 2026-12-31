using System.Security.Cryptography;
using System.Text;
using ReviewWork;
using Emenda.Host.Services.Reports;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Images;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

// Private, fixed product route. The review engine never receives an arbitrary storage path.
internal sealed partial class MaterialReview(ExamReportStore reports, ExamPublicationService publications, IConfiguration settings, MistakeDbContext db, ExtractionService extraction,
    IOssService oss, ManagedLegacyImageStore managed, ILoggerFactory logs)
{
    internal sealed record Input(Guid Student, Guid Actor, int[] Subjects, string Kind, Guid Id,
        int Position = 0, Change[]? Changes = null, string? Revision = null, int Offset = 0, Guid Grant = default, Ticket? Work = null, bool PendingOnly = false, ExtractionService.Admission? Admission = null);
    internal sealed record Change(int Position, Guid? EditToken, JsonElement Document);
    private sealed record Sheet(Guid Id, int? Subject, string Title, Guid[] Pages, DateTimeOffset? Submitted, Guid? Score);
    private sealed record Stored(int Position, string Key, Guid EditToken, string Document);
    private sealed record Card(Guid Id, int? Subject, string Title, DateTimeOffset? Submitted);
    private sealed record Source(string Key, string? Digest, Guid? EditToken, string? Document);
    private sealed record Inventory(string Title, int? Subject, Source[] Pages, string Revision, string? QuestionId);
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static async Task<IResult> InvokeAsync(HttpContext http, string operation, Input input,
        MaterialReview service, IConfiguration config, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] is not string caller ||
            string.IsNullOrWhiteSpace(caller) || service.DbCaller != caller)
            return Results.Unauthorized();
        if (ReviewAccess.Granted(http, ReviewAccess.Legacy))
        {
            if (config["MaterialReview:Key"] is not { Length: >= 32 } key || string.IsNullOrWhiteSpace(key) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key),
                    Encoding.UTF8.GetBytes(http.Request.Headers["X-Material-Review"].ToString())))
                return Results.Unauthorized();
        }
        else if (ReviewAccess.Required(operation) is not { } permission || !ReviewAccess.Granted(http, permission))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (input.Student == Guid.Empty || input.Actor == Guid.Empty || input.Subjects is not { Length: > 0 and <= 9 } ||
            input.Subjects.Any(x => x is < 1 or > 9) || input.Kind is not ("exam" or "worksheet" or "mistake" or "homework") ||
            input.Kind == "homework" && operation is not ("admitted" or "admit" or "recrop" or "sync") ||
            operation is not ("admit" or "admitted" or "recrop" or "sync" or "context" or "list" or "page" or "save" or "tasks" or "feedback" or "status" or "claim" or "renew" or "resolve" or "withdraw" or "feedback-context") || input.Offset < 0 ||
            operation is not ("list" or "tasks") && input.Id == Guid.Empty) return Results.BadRequest();
        try { return await service.RunAsync(caller, input, operation, ct); }
        catch (WorkConflict ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (ExamReportStore.Conflict) { return Results.Conflict(); }
        catch (ExtractionException ex) when (input.Kind == "mistake" && ex.Status is 404 or 503)
        {
            return Results.StatusCode(ex.Status);
        }
        catch (ExtractionException) { return Results.Conflict(); }
        catch (JsonException) { return Results.BadRequest(); }
        catch (FormatException) { return Results.BadRequest(); }
    }
    private string? DbCaller => db.CallerScope;

    private async Task<IResult> RunAsync(string caller, Input q, string op, CancellationToken ct)
    {
        if (op is "admit" or "admitted" or "recrop" or "sync")
        {
            if (q.Grant == Guid.Empty || q.Admission == null || q.Kind == "mistake") return Results.StatusCode(403);
            return await extraction.MarkingAsync(caller, q, op, q.Admission, ct);
        }
        var student = q.Student.ToString();
        var subjectIds = q.Subjects;
        var owner = "caller:" + caller;
        var queue = new ReviewQueueStore(db, caller, student, q.Kind, q.Kind == "worksheet" ? [0] : subjectIds,
            q.Actor, q.Grant, q.Id, q.Work ?? new());
        if (op == "tasks") return Results.Json(await queue.List(q.Offset, ct));
        var work = op is not ("list" or "context" or "page" or "save");
        var exam = q.Kind == "exam";
        var mistake = q.Kind == "mistake";
        var mistakes = db.MistakeItems.AsNoTracking().Where(m => m.StudentId == student &&
            (m.ReviewStatus == (int)ReviewStatus.Confirmed || work && m.ReviewStatus == 1 ||
             (op == "status" || op == "resolve") && m.ReviewStatus == 3) && subjectIds.Contains(m.Subject));
        var sheets = exam ? db.Database.SqlQuery<Sheet>($"""
            SELECT id AS "Id", subject AS "Subject", coalesce(title,'Exam') AS "Title", pages AS "Pages",
                exam_date::timestamp AT TIME ZONE 'Asia/Shanghai' AS "Submitted", score_token AS "Score"
            FROM student_exam WHERE student_id={student} AND subject=ANY({subjectIds})
            """) : db.Database.SqlQuery<Sheet>($"""
            SELECT id AS "Id", NULL::int AS "Subject", 'Worksheet'::text AS "Title", pages AS "Pages",
                created_at AS "Submitted", NULL::uuid AS "Score"
            FROM student_worksheet WHERE student_id={student} AND caller={owner}
            """);
        if (op == "list")
        {
            if (q.PendingOnly && mistake) return Results.Json(new { candidates = Array.Empty<Card>(), next = (int?)null });
            if (q.PendingOnly)
            {
                var marked = exam ? db.Database.SqlQuery<Guid>($"""
                    SELECT DISTINCT exam_id AS "Value" FROM student_exam_annotation WHERE student_id={student}
                    """) : db.Database.SqlQuery<Guid>($"""
                    SELECT DISTINCT source_id AS "Value" FROM student_material_annotation
                    WHERE student_id={student} AND caller={caller} AND source_kind={q.Kind}
                    """);
                mistakes = mistakes.Where(m => !marked.Contains(m.Id));
                sheets = sheets.Where(m => !marked.Contains(m.Id));
            }
            var cards = mistake ? await mistakes.OrderByDescending(m => m.CreatedAt).ThenBy(m => m.Id)
                .Skip(q.Offset).Take(101).Select(m => new Card(m.Id, m.Subject, "Mistake", m.CreatedAt)).ToArrayAsync(ct)
                : await sheets.OrderByDescending(s => s.Submitted).ThenBy(s => s.Id).Skip(q.Offset).Take(101)
                    .Select(s => new Card(s.Id, s.Subject, s.Title, s.Submitted)).ToArrayAsync(ct);
            return Results.Json(new { candidates = cards.Take(100), next = cards.Length == 101 ? q.Offset + 100 : (int?)null });
        }

        await using var tx = op == "save" || work ? await db.Database.BeginTransactionAsync(ct) : null;
        if (tx != null)
        {
            if (exam) await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM student_exam WHERE student_id={student} AND id={q.Id} FOR UPDATE", ct);
            else if (mistake) await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM mistake_item WHERE student_id={student} AND id={q.Id} FOR UPDATE", ct);
            else await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM student_worksheet WHERE student_id={student} AND caller={owner} AND id={q.Id} FOR UPDATE", ct);
        }
        var item = mistake ? await mistakes.SingleOrDefaultAsync(m => m.Id == q.Id, ct) : null;
        var sheet = mistake ? null : await sheets.SingleOrDefaultAsync(s => s.Id == q.Id, ct);
        if (item == null && sheet == null) return Results.NotFound();
        var count = item?.SourceRegions.Count ?? sheet!.Pages.Length;
        if (work && mistake && item!.SourceRegions.Count == 0)
            return Results.Conflict();
        if (count is < 1 or > 100) return Results.Conflict();
        async Task<byte[]> ImageAsync(int i)
        {
            if (!mistake) return (await extraction.ReadPageAsync(student, sheet!.Pages[i], null, ct, exam ? q.Id : null)).Bytes;
            var picture = await MistakeImageReader.ReadAsync(q.Id, i, ImageVariants.Full, db, oss,
                managed, extraction, logs, ct, mistakes);
            return await picture.ReadBytesAsync(ct);
        }
        if (op == "page")
        {
            if (q.Position < 1 || q.Position > count) return Results.NotFound();
            return Results.Bytes(await ImageAsync(q.Position - 1), "application/octet-stream");
        }

        var stored = exam ? db.Database.SqlQuery<Stored>($"""
            SELECT position AS "Position", page_id::text AS "Key", edit_token AS "EditToken", document_json::text AS "Document"
            FROM student_exam_annotation WHERE student_id={student} AND exam_id={q.Id}
            """) : db.Database.SqlQuery<Stored>($"""
            SELECT position AS "Position", source_image_key AS "Key", edit_token AS "EditToken", document_json::text AS "Document"
            FROM student_material_annotation WHERE student_id={student} AND caller={caller} AND source_kind={q.Kind} AND source_id={q.Id}
            """);
        var files = !mistake ? await ExtractionService.ResolvePagesAsync(db, student, sheet!.Pages, ct) : [];
        var prior = await stored.ToDictionaryAsync(a => a.Position, ct);
        var pages = Enumerable.Range(0, count).Select(i =>
        {
            var key = mistake ? Digest(JsonSerializer.SerializeToUtf8Bytes(new { item!.SourceUploadId, item.SourceKind,
                region = item.SourceRegions[i], i })) : sheet!.Pages[i].ToString();
            var old = prior.GetValueOrDefault(i + 1);
            return new Source(key, mistake ? null : files[i].Sha256, old?.EditToken, old?.Key == key ? old.Document : null);
        }).ToArray();
        var revision = Digest(JsonSerializer.SerializeToUtf8Bytes(new { q.Student, q.Id, q.Kind, sheet, item?.UpdatedAt,
            item?.Subject, pages = pages.Select(p => new { p.Key, p.Digest, p.EditToken }) }));
        var subject = item?.Subject ?? sheet?.Subject;
        if (work)
        {
            var answer = await WorkAsync(q, op, queue, revision, item, subject ?? 0, pages, caller, ImageAsync, ct);
            await tx!.CommitAsync(ct);
            return answer;
        }
        if (op == "context") return Results.Json(new Inventory(sheet?.Title ?? "Mistake", subject, pages, revision, item?.QuestionId));
        if (q.Revision != revision || q.Changes is not { Length: > 0 } changes ||
            changes.DistinctBy(c => c.Position).Count() != changes.Length) return Results.Conflict();

        ReviewQueueStore.Row? task = null;
        if (q.Work != null)
        {
            task = await queue.Lock(ct);
            queue.Require(task, revision);
            var target = ReviewQueueStore.Target(task!);
            if (changes.Any(c => c.Document.TryGetProperty("marking",out _)) &&
                target.Category != "initial" && (q.Work.Category != target.Category || target.Category == "cause"))
                throw new WorkConflict("Use the category of the claimed feedback.");
            if (target.Page > 0 && !changes.Any(c => c.Position == target.Page) ||
                ReviewQueueStore.Suggestion(target.Category!) || target.Category is "crop" or "wrongCrop")
                throw new WorkConflict("Wrong feedback scope.");
        }
        if (item?.ReviewStatus == 1) return Results.Conflict();
        foreach (var change in changes)
        {
            var pos = change.Position;
            if (pos < 1 || pos > count || change.EditToken != pages[pos - 1].EditToken ||
                !Valid(change.Document, q.Kind, q.Id, pos)) return Results.Conflict();
            if (q.Kind == "worksheet")
            {
                var previous = pages[pos - 1].Document;
                using var oldDocument = previous == null ? null : JsonDocument.Parse(previous);
                var oldRecovery = default(JsonElement);
                var existed = oldDocument?.RootElement.TryGetProperty("recovery", out oldRecovery) == true;
                if (change.Document.TryGetProperty("recovery", out var recovery) != existed ||
                    existed && !JsonElement.DeepEquals(oldRecovery, recovery)) return Results.Conflict();
            }
            var hash = Digest(await ImageAsync(pos - 1));
            if (hash != change.Document.GetProperty("reviewMeta").GetProperty("sourceHash").GetString()) return Results.Conflict();
            if (exam)
                await ExtractionEndpoints.StoreAnnotationAsync(student, q.Id, pos,
                    new(q.Actor, subject!.Value, change.EditToken, change.Document), db, ct,
                    publishMarking: change.Document.TryGetProperty("marking", out _));
            else
            {
                var doc = change.Document.GetRawText();
                var key = pages[pos - 1].Key;
                var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO student_material_annotation(student_id,caller,source_kind,source_id,position,source_image_key,
                        source_hash,document_json,edit_token,updated_by,updated_at)
                    VALUES ({student},{caller},{q.Kind},{q.Id},{pos},{key},{hash},{doc}::jsonb,{Guid.NewGuid()},{q.Actor},now())
                    ON CONFLICT (student_id,caller,source_kind,source_id,position) DO UPDATE SET
                        source_image_key=excluded.source_image_key,source_hash=excluded.source_hash,document_json=excluded.document_json,
                        edit_token=excluded.edit_token,updated_by=excluded.updated_by,updated_at=excluded.updated_at
                    WHERE student_material_annotation.edit_token={change.EditToken}
                    """, ct);
                if (changed != 1) return Results.Conflict();
            }
        }
        var after = await stored.ToDictionaryAsync(a => a.Position, ct);
        foreach (var c in changes)
        {
            if (!after.TryGetValue(c.Position, out var a) || a.EditToken == c.EditToken ||
                !JsonElement.DeepEquals(c.Document, JsonSerializer.Deserialize<JsonElement>(a.Document))) return Results.Conflict();
        }
        if (task != null)
            await queue.Finish(task, new { decision = "corrected", reason = q.Work!.Reason, verified = true }, ct);
        if (task == null && changes.Any(c => c.Document.TryGetProperty("marking", out _)))
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE review_task SET state='superseded', result=jsonb_build_object('verified',true)
                WHERE owner={caller} AND student_id={student} AND kind={q.Kind} AND source_id={q.Id}
                    AND payload->>'category'='initial' AND state IN ('pending','retrying','waiting_evidence')
                """,ct);
        await tx!.CommitAsync(ct);
        return Results.Json(new { verified = true, q.Id, pages = changes.Select(c => new { c.Position, after[c.Position].EditToken }) });
    }

    internal static bool Valid(JsonElement doc, string kind, Guid id, int position) =>
        ExtractionEndpoints.ValidAnnotation(doc) && doc.TryGetProperty("reviewMeta", out var meta) &&
        meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("sourceHash", out var hash) && hash.ValueKind == JsonValueKind.String &&
        hash.GetString() is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit) &&
        doc.TryGetProperty("reviewEvidence", out var evidence) && evidence.ValueKind == JsonValueKind.Array &&
        meta.TryGetProperty("skillVersion", out var version) && version.ValueKind == JsonValueKind.String &&
        version.GetString() is "2.1.0" or "2.2.0" &&
        meta.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object &&
        src.TryGetProperty("kind", out var k) && k.ValueEquals(kind) && src.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String && i.TryGetGuid(out var sourceId) && sourceId == id &&
        src.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var page) && page == position &&
        meta.TryGetProperty("coverage", out var coverage) && coverage.ValueKind == JsonValueKind.Object &&
        coverage.TryGetProperty("gaps", out var gaps) && gaps.ValueKind == JsonValueKind.Array &&
        gaps.GetArrayLength() == 0 && coverage.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
        status.GetString() is "complete" or "pending" or "checked" or "notApplicable";
}
