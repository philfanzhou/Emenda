using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal sealed partial class ExtractionReconciler
{
    // A single match pins the whole job, including other extensions, derived sizes and both
    // physical and historical paths. Include snapshots and withdrawals, not only today's crops.
    private const string ReferenceRows = """
        SELECT j::text AS body FROM extraction_job j
        UNION ALL SELECT o::text FROM extraction_object o
        UNION ALL SELECT r::text FROM extraction_revision r
        UNION ALL SELECT q::text FROM extraction_question q
        UNION ALL SELECT p::text FROM extraction_proposal p
        UNION ALL SELECT s::text FROM extraction_supplement s
        UNION ALL SELECT m::text FROM mistake_item m
        UNION ALL SELECT l::text FROM image_location l
        UNION ALL SELECT path FROM image_variant_task
        UNION ALL SELECT path FROM managed_legacy_image
        UNION ALL SELECT a::text FROM legacy_archive a
        UNION ALL SELECT e::text FROM student_exam e
        UNION ALL SELECT w::text FROM student_worksheet w
        UNION ALL SELECT n::text FROM student_exam_annotation n
        UNION ALL SELECT r::text FROM exam_report_revision r
        UNION ALL SELECT p::text FROM exam_publication p
        """;

    private async Task<HashSet<Guid>> ReferencedAsync(CancellationToken ct)
    {
        const string sql = """
            SELECT DISTINCT hit[1]::uuid AS "Value" FROM (
            """ + ReferenceRows + """
            ) AS refs CROSS JOIN LATERAL
                regexp_matches(replace(lower(refs.body),'-',''), {0}, 'g') AS hit
            """;
        return (await db.Database.SqlQueryRaw<Guid>(sql, "([a-f0-9]{32})").ToListAsync(ct)).ToHashSet();
    }

    private async Task<bool> StillUnreferencedAsync(Guid job, ExtractionFile file, CancellationToken ct)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM extraction_deletion WHERE job_id={0} AND retained_confirmed=0 AND deleted_at>={2})
                AND NOT EXISTS (SELECT 1 FROM (
            """ + ReferenceRows + """
            ) AS refs WHERE strpos(replace(lower(refs.body),'-',''),{1})>0) AS "Value"
            """;
        return await db.Database.SqlQueryRaw<bool>(sql, job, job.ToString("N"), file.Modified).SingleAsync(ct);
    }

    private async Task<bool> RetireAsync(ObservationRow row, ExtractionFile file, Guid job, CancellationToken ct)
    {
        if (!await StillUnreferencedAsync(job, file, ct)) return false;
        var image = await files.ReadAsync(file, ct);
        if (image.Bytes.LongLength != file.Length) return false;
        var hash = Convert.ToHexStringLower(SHA256.HashData(image.Bytes));

        // Commit recovery bytes independently. A crash or cancellation after the object DELETE
        // must not roll back its only recoverable copy. Never overwrite an earlier backup.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE image_reconciliation SET backup={image.Bytes},sha256={hash},content_type={image.ContentType}
            WHERE id={row.Id} AND status='waiting' AND backup IS NULL
            """, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var key = Payload.LockKey("extraction-storage:" + job);
        if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({key}) AS \"Value\"").SingleAsync(ct))
            return false;
        var saved = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM image_reconciliation
                WHERE id={row.Id} AND job_id={job} AND scope={files.Scope} AND path={file.Key}
                  AND status='waiting' AND etag={file.ETag} AND modified={file.Modified}
                  AND length={file.Length} AND octet_length(backup)=length
                  AND sha256={hash} AND encode(sha256(backup),'hex')={hash}
                  AND content_type={image.ContentType}
                  AND last_seen-first_seen >= interval '7 days' FOR UPDATE) AS "Value"
            """).SingleAsync(ct);
        if (!saved || !await StillUnreferencedAsync(job, file, ct)) return false;
        await files.DeleteExactAsync(file, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE image_reconciliation SET status='removed',removed_at=clock_timestamp() WHERE id={row.Id}
            """, ct);
        await transaction.CommitAsync(ct);
        log.LogInformation("Retired extraction image with verified recovery receipt {Id}", row.Id);
        return true;
    }
}
