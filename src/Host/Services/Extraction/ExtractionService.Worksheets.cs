using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal static async Task SaveWorksheetAsync(MistakeDbContext db, string student, string owner, Guid id,
        Guid[] ids, ExtractionJobEntity? historical, CancellationToken ct, PageReuse[]? reuse = null, bool observeOnly = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (historical != null)
        {
            await LockAsync(db, historical.Id.ToString(), ct);
            if (!await db.ExtractionJobs.AnyAsync(j => j.Id == historical.Id && j.Version == historical.Version &&
                j.StudentId == student && j.Caller == owner && j.UpdatedAt == historical.UpdatedAt, ct))
                throw new ExtractionException("history_changed", 409);
        }
        await ResolvePagesAsync(db,student,ids,ct,lockForSave:true);
        var hash = Payload.HashJson(ids);
        var created = historical?.CreatedAt ?? await NowAsync(db, ct);
        var jobId = historical?.Id;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_worksheet(student_id,caller,id,pages,admission_hash,created_at,analysis_job)
            VALUES({student},{owner},{id},{ids},{hash},{created},{jobId})
            ON CONFLICT (student_id,caller,id) DO NOTHING
            """, ct);
        if (inserted == 0 && !await db.Database.SqlQuery<string>($"""
            SELECT admission_hash AS "Value" FROM student_worksheet
            WHERE student_id={student} AND caller={owner} AND id={id}
            """).AnyAsync(value => value == hash, ct)) throw new ExtractionException("worksheet_conflict", 409);
        if (inserted == 1)
        {
            var pages = await ArchivePageChecks.ClaimAsync(db, student, owner, false, id, ids, reuse, historical != null || observeOnly, ct);
            await BindArchiveFilesAsync(db, student, id, pages, ct, worksheet: true);
            if (historical != null)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE mistake_item m SET material_kind='worksheet', material_id={id}, material_question_id=q.id
                    FROM extraction_question q WHERE q.job_id={historical.Id} AND q.item_id=m.id
                      AND m.student_id={student} AND m.material_id IS NULL AND m.source_exam_id IS NULL
                      AND 'caller:'||m.source_caller={owner}
                    """, ct);
                await PreserveWorksheetSummaryAsync(db, historical, ct);
            }
        }
        await tx.CommitAsync(ct);
    }

    private static async Task PreserveWorksheetSummaryAsync(MistakeDbContext db, ExtractionJobEntity job, CancellationToken ct)
    {
        if (job.Version == 0 || !await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM student_worksheet WHERE analysis_job={job.Id}
            """).AnyAsync(ct)) return;
        var counts = ExamCounts(await ViewAsync(db, job, null, ct))!;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_worksheet SET result_total={counts.Total},result_incorrect={counts.Incorrect},
                result_uncertain={counts.Uncertain} WHERE analysis_job={job.Id}
            """, ct);
    }

    // Explicit maintenance operation. Never guess at deleted sources or import administrator diagnostics.
    internal async Task<(int Checked, int Imported, int Failed)> RecoverWorksheetsAsync(bool apply, CancellationToken ct)
    {
        await using var db = Open();
        var candidates = await db.ExtractionJobs.AsNoTracking().Where(j => j.Caller.StartsWith("caller:") &&
            (j.SourceKey.StartsWith("images:") || j.SourceKey.StartsWith("images-manual:")) &&
            !j.SourceKey.StartsWith(MarkingPrefix) && !j.SourceKey.StartsWith(ExamKeyPrefix) && !j.SourceKey.StartsWith("images-manual:worksheet:"))
            .Select(j => j.Id).ToListAsync(ct);
        int checkedCount = 0, imported = 0, failed = 0;
        foreach (var id in candidates)
        {
            try
            {
                await using var guard = await SerializeJobAsync(id, ct);
                await using var work = Open();
                if (await work.Database.SqlQuery<int>($"""
                    SELECT 1 AS "Value" FROM student_exam WHERE analysis_job={id}
                    UNION ALL SELECT 1 FROM student_worksheet WHERE analysis_job={id}
                    """).AnyAsync(ct)) continue;
                var job = await work.ExtractionJobs.AsNoTracking().SingleAsync(j => j.Id == id, ct);
                var pages = new List<Guid>();
                var originals = Sources(job);
                if (originals.Count == 0 || job.Status == "Staging") throw new ExtractionException("incomplete_upload", 409);
                foreach (var source in originals)
                {
                    var bytes = await VerifiedSourceAsync(source, ct);
                    if (apply) pages.Add(await RegisterPageAsync(job.StudentId, new() { Content = bytes, ContentType = source.ContentType }, ct));
                }
                checkedCount++;
                if (!apply) continue;
                await SaveWorksheetAsync(work, job.StudentId, job.Caller, id, pages.ToArray(), job, ct);
                imported++;
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Worksheet recovery skipped job {JobId} ({Reason})", id, error is ExtractionException e ? e.Code : error.GetType().Name);
            }
        }
        return (checkedCount, imported, failed);
    }
}
