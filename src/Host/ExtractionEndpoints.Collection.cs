using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    /// <summary>The longest exam title a saved exam or an exam-details update may carry.</summary>
    private const int MaxExamTitleLength = 100;

    /// <summary>The lowest subject number an exam may carry.</summary>
    private const int MinExamSubject = 1;

    /// <summary>The highest subject number an exam may carry.</summary>
    private const int MaxExamSubject = 9;

    /// <summary>The lowest page number an exam list may request, and the page a request without one reads.</summary>
    private const int MinExamPage = 1;

    /// <summary>The highest page number an exam list may request.</summary>
    private const int MaxExamPage = 100000;

    /// <summary>The number of exams one exam list page carries.</summary>
    private const int ExamPageSize = 20;

    /// <summary>The request body budget of the exam save endpoint.</summary>
    private const int ExamRequestBudgetBytes = 16384;

    /// <summary>The request body budget of the exam details endpoint.</summary>
    private const int ExamDetailsRequestBudgetBytes = 2048;

    /// <summary>The request body budget of the exam score endpoint.</summary>
    private const int ExamScoreRequestBudgetBytes = 1024;

    // A missing component is unknown. Never turn a partially marked paper into a zero.
    internal record ExamScore(decimal? Score, decimal? MaxScore, decimal? ScoreA = null, decimal? MaxScoreA = null,
        decimal? ScoreB = null, decimal? MaxScoreB = null, Guid? ScoreToken = null)
    {
        private bool Split => ScoreA.HasValue || ScoreB.HasValue || MaxScoreA.HasValue || MaxScoreB.HasValue;
        public decimal? Earned => Split ? ScoreA + ScoreB : Score;
        public decimal? Possible => Split ? MaxScoreA + MaxScoreB : MaxScore;

        private static bool ValidPair(decimal? earned, decimal? possible) =>
            earned is not < 0 && possible is not <= 0 && !(earned > possible);

        public bool ValidScore
        {
            get
            {
                if (!Split) return ValidPair(Score, MaxScore);
                if (!ValidPair(ScoreA, MaxScoreA) || !ValidPair(ScoreB, MaxScoreB)) return false;
                try { return ValidPair(Earned, Possible); }
                catch (OverflowException) { return false; }
            }
        }
    }

    private sealed record Paper(string? Title, int? Subject, DateOnly? ExamDate, decimal? Score, decimal? MaxScore, Guid[] Pages,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        PageReuse[]? Reuse = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? ReplaceFailed = null);
    private sealed record CheckPages(string Destination, string?[] Hashes);
    private sealed record ExamDetails(string? Title, int? Subject, DateOnly? ExamDate, decimal? Score, decimal? MaxScore,
        decimal? ScoreA = null, decimal? MaxScoreA = null, decimal? ScoreB = null, decimal? MaxScoreB = null, Guid? ScoreToken = null)
        : ExamScore(Score, MaxScore, ScoreA, MaxScoreA, ScoreB, MaxScoreB, ScoreToken)
    {
        public string? NormalizedTitle => string.IsNullOrWhiteSpace(Title) ? null : Title.Trim();
        public bool Valid => NormalizedTitle is not { Length: > MaxExamTitleLength } && Subject is not (< MinExamSubject or > MaxExamSubject)
            && ExamDate != DateOnly.MinValue && ValidScore;
    }

    internal sealed record Exam(Guid Id, string? Title, int? Subject, DateOnly? ExamDate, decimal? Score, decimal? MaxScore,
        decimal? ScoreA, decimal? MaxScoreA, decimal? ScoreB, decimal? MaxScoreB, Guid ScoreToken,
        int PageCount, Guid? AnalysisJob, int? ResultTotal, int? ResultIncorrect, int? ResultUncertain, Guid[] FailedPages, bool ImagesPending,
        DateTimeOffset CreatedAt);

    internal static IQueryable<Exam> Exams(MistakeDbContext db, string student) => db.Database.SqlQuery<Exam>($"""
        SELECT id AS "Id", title AS "Title", subject AS "Subject", exam_date AS "ExamDate",
          score AS "Score", max_score AS "MaxScore", score_a AS "ScoreA", max_score_a AS "MaxScoreA",
          score_b AS "ScoreB", max_score_b AS "MaxScoreB", score_token AS "ScoreToken",
          cardinality(pages) AS "PageCount", analysis_job AS "AnalysisJob",
          result_total AS "ResultTotal", result_incorrect AS "ResultIncorrect", result_uncertain AS "ResultUncertain",
          ARRAY(SELECT CASE WHEN i.orientation_status='failed' THEN p.id ELSE '00000000-0000-0000-0000-000000000000'::uuid END
                FROM unnest(student_exam.pages) WITH ORDINALITY v(page,n)
                LEFT JOIN worksheet_page p ON p.id=v.page AND p.student_id=student_exam.student_id
                LEFT JOIN image i ON i.image_id=p.pending_image ORDER BY v.n) AS "FailedPages",
          EXISTS(SELECT FROM worksheet_page p JOIN image i ON i.image_id=p.pending_image
                 WHERE p.student_id=student_exam.student_id AND p.id=ANY(student_exam.pages) AND i.orientation_status<>'failed') AS "ImagesPending",
          created_at AS "CreatedAt"
        FROM student_exam WHERE student_id={student}
        """);

    private static void MapCollection(WebApplication app)
    {
        var group = app.MapGroup("/api/intake/extractions/collection/{student:guid}");
        MapErrors(group);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!PortalStudentAssertion.VerifyCollection(http, app.Configuration, http.Request.RouteValues["student"]!.ToString()!))
                throw new ExtractionException("student_assertion_invalid", 403);
            return await next(context);
        });
        var policy = new WorksheetUploadPolicy(app.Configuration.GetValue<bool>("Orientation:Enabled"));
        group.MapGet("/worksheet-pages/policy", () => Ok(policy));
        group.MapPut("/worksheet-pages", async (string student, HttpRequest request, ExtractionService service, CancellationToken ct) =>
        {
            if (!ImageProcessing.InputFormats.Supports(request.ContentType)) throw new ExtractionException("unsupported_image", 415);
            byte[] bytes;
            try
            {
                bytes = await ImageBytes.ReadAsync(request.Body, policy.MaxUploadBytes, ct, request.ContentLength)
                    ?? throw new ExtractionException("image_too_large", 413);
            }
            catch (EndOfStreamException) { throw new ExtractionException("invalid_image", 400); }
            var imageId = await service.UploadPageAsync(student, new() { Content = bytes, ContentType = request.ContentType! }, ct);
            return Ok(new { imageId });
        }).WithMetadata(new RequestSizeLimitAttribute(policy.MaxUploadBytes));
        group.MapPost("/worksheet-pages/check", async (HttpContext http, string student, CheckPages input,
            MistakeDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            if (input.Destination is not ("worksheet" or "exam") || input.Hashes == null)
                throw new ExtractionException("invalid_request");
            if (ObserveOnly(config)) return Ok(Array.Empty<PageMatch>());
            return Ok(await ArchivePageChecks.CheckAsync(db, student, WorksheetOwner(http),
                input.Destination == "exam", input.Hashes, ct));
        }).WithMetadata(new RequestSizeLimitAttribute(ExamRequestBudgetBytes));
        MapWorksheets(group);
        var exams = group.MapGroup("/exams");
        MapExamAnnotations(exams);
        exams.MapGet("", async (string student, int? page, int? subject, MistakeDbContext db, CancellationToken ct) =>
        {
            if (page is < MinExamPage or > MaxExamPage || subject is < MinExamSubject or > MaxExamSubject) throw new ExtractionException("invalid_filter");
            var query = Exams(db, student);
            var subjects = await query.Where(e => e.Subject.HasValue).Select(e => e.Subject!.Value).Distinct().Order().ToListAsync(ct);
            if (subject.HasValue) query = query.Where(e => e.Subject == subject);
            var rows = await query.OrderByDescending(e => e.CreatedAt).ThenBy(e => e.Id)
                .Skip(((page ?? MinExamPage) - 1) * ExamPageSize).Take(ExamPageSize + 1).ToListAsync(ct);
            return Ok(new { items = rows.Take(ExamPageSize), subjects, hasMore = rows.Count > ExamPageSize });
        });
        exams.MapGet("/{id:guid}", async (string student, Guid id, MistakeDbContext db, CancellationToken ct) =>
            Ok(await ExamAsync(db, student, id, ct)));
        exams.MapPut("/{id:guid}", SaveExamAsync).WithMetadata(new RequestSizeLimitAttribute(ExamRequestBudgetBytes));
        exams.MapPut("/{id:guid}/details", (string student, Guid id, ExamDetails details, MistakeDbContext db, CancellationToken ct) =>
            UpdateExamAsync(db, student, id, details, null, ct)).WithMetadata(new RequestSizeLimitAttribute(ExamDetailsRequestBudgetBytes));
        exams.MapPut("/{id:guid}/score", (string student, Guid id, int? subject, ExamScore score, MistakeDbContext db, CancellationToken ct) =>
            UpdateExamAsync(db, student, id, score, subject, ct)).WithMetadata(new RequestSizeLimitAttribute(ExamScoreRequestBudgetBytes));
        exams.MapGet("/{id:guid}/pages/{position:int}", async (HttpContext http, string student, Guid id, int position, string? size,
            MistakeDbContext db, ExtractionService service, CancellationToken ct) =>
        {
            var page = await db.Database.SqlQuery<Guid?>($"""
                SELECT pages[{position}] AS "Value" FROM student_exam WHERE student_id={student} AND id={id}
                """).SingleOrDefaultAsync(ct);
            return page is Guid image ? Image(http, await service.ReadPageAsync(student, image, size, ct, id, http.Response), mutable: true) : Error("page_not_found", 404);
        });
        exams.MapPost("/{id:guid}/analysis", AnalyzeExamAsync);
        exams.MapGet("/{id:guid}/analysis", ExamResultAsync);
    }

    private static async Task<IResult> UpdateExamAsync(MistakeDbContext db, string student, Guid id, ExamScore score,
        int? subject, CancellationToken ct)
    {
        var token = await TryUpdateExamAsync(db, student, id, score, subject, ct);
        if (token.HasValue) return Ok(new { id, scoreToken = token, score = score.Earned, maxScore = score.Possible });
        var paper = await ExamAsync(db, student, id, ct);
        return subject.HasValue && subject != paper.Subject ? Error("exam_not_found", 404) : Error("score_conflict", 409);
    }

    internal static async Task<Guid?> TryUpdateExamAsync(MistakeDbContext db, string student, Guid id, ExamScore score,
        int? subject, CancellationToken ct)
    {
        var details = score as ExamDetails;
        if (details is { Valid: false }) throw new ExtractionException("invalid_exam");
        if (!score.ValidScore) throw new ExtractionException("invalid_score");
        var token = Guid.NewGuid();
        // Older clients may still update a single score, but cannot erase a split they never read.
        var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET
                title=CASE WHEN {details != null} THEN {details?.NormalizedTitle} ELSE title END,
                subject=CASE WHEN {details != null} THEN {details?.Subject} ELSE subject END,
                exam_date=CASE WHEN {details != null} THEN {details?.ExamDate} ELSE exam_date END,
                score={score.Earned}, max_score={score.Possible}, score_a={score.ScoreA}, max_score_a={score.MaxScoreA},
                score_b={score.ScoreB}, max_score_b={score.MaxScoreB}, score_token={token}
            WHERE student_id={student} AND id={id} AND ({subject}::int IS NULL OR subject={subject})
              AND (score_token={score.ScoreToken} OR ({score.ScoreToken}::uuid IS NULL
                AND score_a IS NULL AND max_score_a IS NULL AND score_b IS NULL AND max_score_b IS NULL))
            """, ct);
        return count == 1 ? token : null;
    }

    private static async Task<Exam> ExamAsync(MistakeDbContext db, string student, Guid id, CancellationToken ct) =>
        await Exams(db, student).SingleOrDefaultAsync(e => e.Id == id, ct) ?? throw new ExtractionException("exam_not_found", 404);

    private static bool ObserveOnly(IConfiguration config) => config.GetValue<bool>("Emenda:DuplicatePages:ObserveOnly");

    private static async Task<IResult> SaveExamAsync(HttpContext http, IConfiguration config, string student, Guid id, Paper paper, MistakeDbContext db, CancellationToken ct)
    {
        if (paper.ReplaceFailed is Guid failed)
        {
            await ExtractionService.ReplaceFailedAsync(db, student, WorksheetOwner(http), id, true, failed, paper.Pages, ct);
            return Ok(new { id });
        }
        var details = new ExamDetails(paper.Title, paper.Subject, paper.ExamDate, paper.Score, paper.MaxScore);
        var title = details.NormalizedTitle;
        if (id == Guid.Empty || !details.Valid ||
            paper.Pages is not { Length: >= 1 and <= Rules.MaxWorksheetPages }) throw new ExtractionException("invalid_exam");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ExtractionService.ResolvePagesAsync(db,student,paper.Pages,ct,lockForSave:true);
        var hash = Payload.HashJson(paper with { Title = title, Reuse = null });
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,title,subject,exam_date,score,max_score,pages,admission_hash,created_at)
            VALUES({student},{id},{title},{paper.Subject},{paper.ExamDate},{paper.Score},{paper.MaxScore},{paper.Pages},{hash},clock_timestamp())
            ON CONFLICT (student_id,id) DO NOTHING
            """, ct);
        if (inserted == 0 && !await db.Database.SqlQuery<string>($"""
            SELECT admission_hash AS "Value" FROM student_exam WHERE student_id={student} AND id={id}
            """).AnyAsync(value => value == hash, ct)) throw new ExtractionException("exam_conflict", 409);
        if (inserted == 1)
        {
            var pages = await ArchivePageChecks.ClaimAsync(db, student, WorksheetOwner(http), true, id, paper.Pages,
                paper.Reuse, ObserveOnly(config), ct);
            await ExtractionService.BindArchiveFilesAsync(db, student, id, pages, ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new { id });
    }

    private static async Task<IResult> AnalyzeExamAsync(HttpContext http, string student, Guid id, MistakeDbContext db,
        ExtractionService service, CancellationToken ct)
    {
        var access = Access(http, false);
        var exam = await ExamAsync(db, student, id, ct);
        var jobId = exam.AnalysisJob;
        if (!jobId.HasValue || await db.ExtractionJobs.AnyAsync(j => j.Id == jobId && j.Status == "Staging", ct))
        {
            var pages = await db.Database.SqlQuery<Guid[]>($"""
                SELECT pages AS "Value" FROM student_exam WHERE student_id={student} AND id={id}
                """).SingleAsync(ct);
            var admitted = await service.SubmitPagesAsync(access, student, pages, true, ct, id);
            return Ok(new { admitted.Id, admitted.Status });
        }
        // Creating the analysis binds the task without starting it: the bound task keeps its own state
        // and waits in AwaitingStart until the caller starts it through POST /api/intake/extractions/{id}/start.
        var job = await service.GetAsync(access, jobId.Value, ct);
        return Ok(new { job.Id, job.Status });
    }

    private static async Task<IResult> ExamResultAsync(HttpContext http, string student, Guid id, MistakeDbContext db,
        ExtractionService service, CancellationToken ct)
    {
        var exam = await ExamAsync(db, student, id, ct);
        if (exam.AnalysisJob is not Guid bound) return Error("analysis_not_found", 404);
        try
        {
            var job = await service.GetAsync(Access(http, false), bound, ct);
            if (job.StudentId != student) throw new ExtractionException("invalid_exam_binding", 503);
            var counts = ExtractionService.ExamCounts(job);
            if (counts != null)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE student_exam SET result_version={job.Version}, result_total={counts.Total},
                        result_incorrect={counts.Incorrect}, result_uncertain={counts.Uncertain}
                    WHERE student_id={student} AND id={id} AND analysis_job={bound}
                      AND (result_version IS NULL OR result_version < {job.Version})
                    """, ct);
            return Ok(new { job.Status, summary = counts });
        }
        catch (ExtractionException error) when (error.Status == 404)
        {
            exam = await ExamAsync(db, student, id, ct);
            var caller = "caller:" + Access(http, false).Caller;
            var owner = Payload.HashJson(caller);
            var prior = await db.ExtractionDeletions.Where(d => d.JobId == bound && d.OwnerHash == owner)
                .Select(d => d.StatusBeforeDeletion).SingleOrDefaultAsync(ct);
            var archived = prior == null && await db.ExtractionJobs.AnyAsync(j => j.Id == bound &&
                j.StudentId == student && j.Caller == caller && j.Status == "Archived", ct);
            return Ok(new { status = "Closed", statusBeforeDeletion = prior, reviewed = archived ? true : prior is null ? (bool?)null : prior == "Archived", summary = exam.ResultTotal.HasValue
                ? new { total = exam.ResultTotal, incorrect = exam.ResultIncorrect, uncertain = exam.ResultUncertain } : null });
        }
    }
}
