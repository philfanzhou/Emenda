using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    private sealed record WorksheetInput(Guid[] Pages, PageReuse[]? Reuse = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? ReplaceFailed = null);
    private sealed record Worksheet(Guid Id, DateTimeOffset CreatedAt, int PageCount, Guid? AnalysisJob,
        int? ResultTotal, int? ResultIncorrect, int? ResultUncertain, Guid[] FailedPages, bool ImagesPending);

    private static string WorksheetOwner(HttpContext http) => "caller:" + Access(http, false).Caller;

    private static IQueryable<Worksheet> Worksheets(MistakeDbContext db, string student, string owner) =>
        db.Database.SqlQuery<Worksheet>($"""
            SELECT w.id AS "Id",w.created_at AS "CreatedAt",cardinality(w.pages) AS "PageCount",
                CASE WHEN j.status='Succeeded' THEN j.id END AS "AnalysisJob",
                w.result_total AS "ResultTotal",w.result_incorrect AS "ResultIncorrect",w.result_uncertain AS "ResultUncertain",
            ARRAY(SELECT CASE WHEN i.orientation_status='failed' THEN p.id ELSE '00000000-0000-0000-0000-000000000000'::uuid END
                FROM unnest(w.pages) WITH ORDINALITY v(page,n)
                LEFT JOIN worksheet_page p ON p.id=v.page AND p.student_id=w.student_id
                LEFT JOIN image i ON i.image_id=p.pending_image ORDER BY v.n) AS "FailedPages",
            EXISTS(SELECT FROM worksheet_page p JOIN image i ON i.image_id=p.pending_image
                 WHERE p.student_id=w.student_id AND p.id=ANY(w.pages) AND i.orientation_status<>'failed') AS "ImagesPending"
            FROM student_worksheet w LEFT JOIN extraction_job j
                ON j.id=w.analysis_job AND j.student_id=w.student_id AND j.caller=w.caller
            WHERE w.student_id={student} AND w.caller={owner}
            """);

    private static async Task<Worksheet> WorksheetAsync(MistakeDbContext db, string student, string owner, Guid id, CancellationToken ct) =>
        await Worksheets(db, student, owner).SingleOrDefaultAsync(w => w.Id == id, ct)
            ?? throw new ExtractionException("worksheet_not_found", 404);

    private static void MapWorksheets(RouteGroupBuilder collection)
    {
        var group = collection.MapGroup("/worksheets");
        group.MapGet("", async (HttpContext http, string student, int? page, MistakeDbContext db, CancellationToken ct) =>
        {
            if (page is < MinExamPage or > MaxExamPage) throw new ExtractionException("invalid_filter");
            var rows = await Worksheets(db, student, WorksheetOwner(http)).OrderByDescending(w => w.CreatedAt)
                .ThenBy(w => w.Id).Skip(((page ?? 1) - 1) * ExamPageSize).Take(ExamPageSize + 1).ToListAsync(ct);
            return Ok(new { items = rows.Take(ExamPageSize), hasMore = rows.Count > ExamPageSize });
        });
        group.MapGet("/{id:guid}", async (HttpContext http, string student, Guid id, MistakeDbContext db, CancellationToken ct) =>
            Ok(await WorksheetAsync(db, student, WorksheetOwner(http), id, ct)));
        group.MapGet("/{id:guid}/analysis", async (HttpContext http, string student, Guid id, MistakeDbContext db, CancellationToken ct) =>
        {
            var row = await WorksheetAsync(db, student, WorksheetOwner(http), id, ct);
            return Ok(new { row.AnalysisJob, row.ResultTotal, row.ResultIncorrect, row.ResultUncertain });
        });
        group.MapGet("/{id:guid}/pages/{position:int}", async (HttpContext http, string student, Guid id, int position,
            string? size, MistakeDbContext db, ExtractionService service, CancellationToken ct) =>
        {
            var owner = WorksheetOwner(http);
            var page = await db.Database.SqlQuery<Guid?>($"""
                SELECT pages[{position}] AS "Value" FROM student_worksheet
                WHERE student_id={student} AND caller={owner} AND id={id}
                """).SingleOrDefaultAsync(ct);
            return page is Guid image ? Image(http, await service.ReadPageAsync(student, image, size, ct, preview:http.Response), mutable: true)
                : Error("page_not_found", 404);
        });
        group.MapPut("/{id:guid}", async (HttpContext http, string student, Guid id, WorksheetInput input, IConfiguration config,
            MistakeDbContext db, CancellationToken ct) =>
        {
            if (id == Guid.Empty || input.Pages is not { Length: >= 1 and <= Rules.MaxSources }) throw new ExtractionException("invalid_worksheet");
            var owner = WorksheetOwner(http);
            if (input.ReplaceFailed is Guid failed)
                await ExtractionService.ReplaceFailedAsync(db, student, owner, id, false, failed, input.Pages, ct);
            else
                await ExtractionService.SaveWorksheetAsync(db, student, owner, id, input.Pages, null, ct, input.Reuse, ObserveOnly(config));
            return Ok(await WorksheetAsync(db, student, owner, id, ct));
        }).WithMetadata(new RequestSizeLimitAttribute(ExamRequestBudgetBytes));

        // Trusted integrations can bind a job. It never starts on save or on replay.
        group.MapPost("/{id:guid}/analysis", async (HttpContext http, string student, Guid id, MistakeDbContext db,
            ExtractionService service, CancellationToken ct) =>
        {
            var owner = WorksheetOwner(http);
            var bound = await db.Database.SqlQuery<Guid?>($"""
                SELECT analysis_job AS "Value" FROM student_worksheet WHERE student_id={student} AND caller={owner} AND id={id}
                """).SingleOrDefaultAsync(ct);
            if (bound is Guid jobId && !await db.ExtractionJobs.AnyAsync(j => j.Id == jobId && j.Status == "Staging", ct))
            {
                var existing = await service.GetAsync(Access(http, false), jobId, ct);
                if (existing.StudentId != student) throw new ExtractionException("invalid_worksheet_binding", 503);
                return Ok(new { existing.Id, existing.Status });
            }
            var pages = await db.Database.SqlQuery<Guid[]>($"""
                SELECT pages AS "Value" FROM student_worksheet WHERE student_id={student} AND caller={owner} AND id={id}
                """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("worksheet_not_found", 404);
            var job = await service.SubmitPagesAsync(Access(http, false), student, pages, true, ct, worksheet: id);
            return Ok(new { job.Id, job.Status });
        });
    }
}
