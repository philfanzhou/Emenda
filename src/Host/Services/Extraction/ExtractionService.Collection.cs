using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Services.Images;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal sealed record WorksheetPage(Guid ImageId, string Sha256, string ContentType, int Length, int Width, int Height, int? Orientation);

    private static bool IsWorksheetPath(string path) => path.StartsWith(ImageLayout.Worksheets, StringComparison.Ordinal) || path.StartsWith("emenda/exam-papers/", StringComparison.Ordinal);
    private static string PagePath(string student, string hash, string type) =>
        $"mistakes/worksheets/{Payload.Identity(student):N}/{hash}.{(type == "image/png" ? "png" : "jpg")}";

    private static ExtractionSource PageSource(string student, WorksheetPage page) => new(page.ImageId,
        PagePath(student, page.Sha256, page.ContentType), page.ContentType, page.Length, page.Sha256, page.Width, page.Height, page.Orientation);

    private static bool IsExamSource(string student, ExtractionSource source)
    {
        var path = ImageLayout.FlatExamPage(source.Path);
        var parts = path.Split('/');
        if (parts.Length != 6 || !Guid.TryParseExact(parts[4], "N", out var exam)) return false;
        var page = Payload.Identity($"worksheet:{student}:{source.Sha256}");
        return path == ImageLayout.ExamPage(student, exam, page, source.ContentType);
    }

    // Saving and replaying an exam are atomic with the durable copy plan. Page order lives on student_exam.
    internal static async Task BindArchiveFilesAsync(MistakeDbContext db, string student, Guid exam,
        WorksheetPage[] pages, CancellationToken ct)
    {
        foreach (var page in pages.DistinctBy(p => p.ImageId).OrderBy(p => p.ImageId))
        {
            var handle = PagePath(student, page.Sha256, page.ContentType);
            await LockAsync(db, handle, ct);
            var previous = await db.Database.SqlQuery<ImageLocation>($"""
                SELECT handle AS "Handle",target AS "Target",source AS "Source",digest AS "Digest",ready AS "Ready",retire AS "Retire"
                FROM image_location WHERE handle={handle} FOR UPDATE
                """).ToListAsync(ct);
            var current = previous.SingleOrDefault();
            var source = current == null ? ImageLayout.DefaultKey(handle) : current.Ready ? current.Target : current.Source!;
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({source},38))", ct);
            var target = ImageLayout.ExamPage(student, exam, page.ImageId, page.ContentType);
            var retire = source.StartsWith(ImageLayout.Pending, StringComparison.Ordinal) || source.StartsWith(ImageLayout.Worksheets, StringComparison.Ordinal);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO image_location(handle,target,source,digest,ready,retire,next_attempt)
                VALUES({target},{target},{source},{page.Sha256},false,{retire},clock_timestamp()) ON CONFLICT(handle) DO NOTHING
                """, ct);
            if (current == null || !current.Target.StartsWith("emenda/exam-papers/", StringComparison.Ordinal))
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO image_location(handle,target,source,digest,ready,retire,next_attempt)
                    VALUES({handle},{target},{source},{page.Sha256},false,{retire},clock_timestamp())
                    ON CONFLICT(handle) DO UPDATE SET target=excluded.target,source=excluded.source,
                        ready=false,retire=excluded.retire,next_attempt=excluded.next_attempt
                    """, ct);
        }
    }

    private static async Task BindJobReceiptsAsync(MistakeDbContext db, string student, WorksheetPage[] pages,
        IReadOnlyList<ExtractionSource> sources, CancellationToken ct)
    {
        foreach (var page in pages.DistinctBy(p => p.ImageId).OrderBy(p => p.ImageId))
        {
            var jobSource = sources.FirstOrDefault(s => s.Sha256 == page.Sha256 && s.Path.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal));
            if (jobSource == null) continue;
            var handle = PagePath(student, page.Sha256, page.ContentType);
            await LockAsync(db, handle, ct);
            var staging = ImageLayout.DefaultKey(handle);
            var target = ImageLayout.DefaultKey(jobSource.Path);
            // StoreSourceAsync has already read back and verified this original. Keep the receipt usable without
            // a permanent duplicate in staging. A later job cleanup detaches receipts before retiring this file.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO image_location(handle,target,source,digest,ready,retire,next_attempt)
                VALUES({handle},{target},{staging},{page.Sha256},false,true,clock_timestamp())
                ON CONFLICT(handle) DO UPDATE SET target=excluded.target,
                    source=CASE WHEN image_location.ready THEN image_location.target ELSE image_location.source END,
                    ready=false,retire=(image_location.ready OR image_location.retire),next_attempt=clock_timestamp()
                WHERE image_location.target={staging}
                """, ct);
        }
    }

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

    internal async Task<(byte[] Bytes, string ContentType)> ReadPageAsync(string student, Guid id, string? size, CancellationToken ct, Guid? exam = null)
    {
        var display = DisplaySize(size);
        await using var db = Open();
        var source = PageSource(student, (await ResolvePagesAsync(db, student, [id], ct))[0]);
        if (exam is Guid archive) source = source with { Path = ImageLayout.ExamPage(student, archive, id, source.ContentType) };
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
