using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal sealed record WorksheetPage(Guid ImageId, string Sha256, string ContentType, int Length, int Width, int Height, int? Orientation);

    private static bool IsWorksheetPath(string path) => path.StartsWith("mistakes/worksheets/", StringComparison.Ordinal);
    private static string PagePath(string student, string hash, string type) =>
        $"mistakes/worksheets/{Payload.Identity(student):N}/{hash}.{(type == "image/png" ? "png" : "jpg")}";

    private static ExtractionSource PageSource(string student, WorksheetPage page) => new(page.ImageId,
        PagePath(student, page.Sha256, page.ContentType), page.ContentType, page.Length, page.Sha256, page.Width, page.Height, page.Orientation);

    private static readonly SemaphoreSlim PagePreparationSlots = new(2);

    internal async Task<Guid> UploadPageAsync(string student, ExtractionImage input, CancellationToken ct, WorksheetUploadPolicy? policy = null)
    {
        await PagePreparationSlots.WaitAsync(ct);
        try { input = (policy ?? new WorksheetUploadPolicy()).Prepare(input); }
        finally { PagePreparationSlots.Release(); }
        Rules.ValidateImages(student, [input]);
        var hash = Payload.HashBytes(input.Content);
        var id = Payload.Identity($"worksheet:{student}:{hash}");
        var path = PagePath(student, hash, input.ContentType);
        var source = DescribeUpload(input, hash, (_, _) => path);
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, path, ct);
        await StoreAsync(path, input.Content, input.ContentType, ct);
        var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height,orientation)
            VALUES({student},{id},{hash},{input.ContentType},{input.Content.Length},{source.Width},{source.Height},{source.Orientation})
            ON CONFLICT (student_id,id) DO NOTHING
            """, ct);
        if (added == 1) await ImageVariantSchema.EnqueueAsync(db, [path], ct);
        await tx.CommitAsync(ct);
        return id;
    }

    internal static async Task<WorksheetPage[]> ResolvePagesAsync(MistakeDbContext db, string student, Guid[] ids, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<WorksheetPage>($"""
            SELECT id AS "ImageId", sha256 AS "Sha256", content_type AS "ContentType", length AS "Length",
                   width AS "Width", height AS "Height", orientation AS "Orientation"
            FROM worksheet_page WHERE student_id={student} AND id=ANY({ids})
            """).ToDictionaryAsync(p => p.ImageId, ct);
        return ids.Select(id => rows.TryGetValue(id, out var page) ? page : throw new ExtractionException("invalid_page_reference")).ToArray();
    }

    internal async Task<(byte[] Bytes, string ContentType)> ReadPageAsync(string student, Guid id, string? size, CancellationToken ct)
    {
        var display = DisplaySize(size);
        await using var db = Open();
        var source = PageSource(student, (await ResolvePagesAsync(db, student, [id], ct))[0]);
        if (display == ImageVariants.Full) return (await VerifiedSourceAsync(source, ct), source.ContentType);
        return (await VariantAsync(source.Path, display, token => VerifiedSourceAsync(source, token), ct), ImageVariants.ContentType);
    }

    internal static async Task<Guid> BindExamJobAsync(MistakeDbContext db, string student, Guid examId, Guid admitted, CancellationToken ct)
    {
        // Admission already deduplicates immutable page manifests. Only hold a connection and the
        // job lifecycle lock for the binding, so cleanup observes it or the caller can retry.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, admitted.ToString(), ct);
        if (!await db.ExtractionJobs.AnyAsync(j => j.Id == admitted && j.StudentId == student && j.Status != "Archived", ct))
            throw new ExtractionException("analysis_binding_changed", 409);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET analysis_job={admitted} WHERE student_id={student} AND id={examId} AND analysis_job IS NULL
            """, ct);
        var bound = await db.Database.SqlQuery<Guid>($"""
            SELECT analysis_job AS "Value" FROM student_exam WHERE student_id={student} AND id={examId}
            """).SingleAsync(ct);
        await tx.CommitAsync(ct);
        return bound;
    }

    internal sealed record ExamSummary(int Total, int Incorrect, int Uncertain);

    internal static ExamSummary? ExamCounts(ExtractionJobView job)
    {
        if (job.Version == 0) return null;
        var active = job.Questions.Where(q => !q.ItemDeleted && Rules.Collected(q.Question)).ToList();
        return new(job.Questions.Count + job.DismissedQuestions.Count, active.Count(q => q.Question.Outcome == "incorrect"),
            active.Count(q => q.Question.Outcome == "unknown"));
    }

    private static async Task PreserveExamResultAsync(MistakeDbContext db, Emenda.Database.Entities.ExtractionJobEntity job, CancellationToken ct)
    {
        if (job.Status == "Archived" || job.Version == 0 || !await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM student_exam WHERE student_id={job.StudentId} AND analysis_job={job.Id}
            """).AnyAsync(ct)) return;
        var counts = ExamCounts(await ViewAsync(db, job, null, ct))!;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET result_version={job.Version}, result_total={counts.Total},
                result_incorrect={counts.Incorrect}, result_uncertain={counts.Uncertain}
            WHERE student_id={job.StudentId} AND analysis_job={job.Id}
            """, ct);
    }
}
