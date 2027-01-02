using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

internal sealed class InvalidPagesException(int[] positions) : Exception("Invalid archive images")
{
    public int[] Positions { get; } = positions;
}

public sealed partial class ExtractionService
{
    // The receipt is stable while the image changes from pending to complete or failed.
    // Reject a terminal failure before treating any other page as transient.
    private static async Task CheckPendingAsync(MistakeDbContext db, WorksheetPage[] pages, bool saving, CancellationToken ct)
    {
        var pending = pages.Where(p => p.PendingImage.HasValue).Select(p => p.PendingImage!.Value).ToArray();
        if (pending.Length == 0) return;
        var failed = await db.Database.SqlQuery<Guid>($"""
            SELECT image_id AS "Value" FROM image WHERE image_id=ANY({pending}) AND orientation_status='failed'
            """).ToListAsync(ct);
        if (failed.Count > 0)
        {
            if (!saving) throw new ExtractionException("invalid_image", 422);
            throw new InvalidPagesException(pages.Select((p, i) => p.PendingImage is Guid id && failed.Contains(id) ? i + 1 : 0)
                .Where(i => i > 0).ToArray());
        }
    }

    internal static async Task ReplaceFailedAsync(MistakeDbContext db, string student, string owner, Guid archive,
        bool exam, Guid failed, Guid[] replacements, CancellationToken ct)
    {
        if (failed == Guid.Empty || replacements is not [var replacement] || replacement == Guid.Empty || replacement == failed)
            throw new ExtractionException("invalid_page_reference");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var pages = await ResolvePagesAsync(db, student, replacements, ct, lockForSave: true);
        await LockAsync(db, archive.ToString(), ct);
        var scope = exam ? "exam" : "worksheet:" + owner;
        var position = await db.Database.SqlQuery<int>($"""
            SELECT u.position::int AS "Value" FROM archive_page_use u
            JOIN worksheet_page p ON p.student_id=u.student_id AND p.id=u.page_id
            JOIN image i ON i.image_id=p.pending_image
            WHERE u.student_id={student} AND u.scope={scope} AND u.archive_id={archive}
              AND u.page_id={failed} AND i.orientation_status='failed' FOR UPDATE OF u
            """).SingleOrDefaultAsync(ct);
        if (position < 1) throw new ExtractionException("page_changed", 409);
        var matches = await ArchivePageChecks.FindAsync(db, student, owner, exam, replacements, [], ct);
        if (matches.Any(m => m.Kind == "existing")) throw new DuplicatePagesException(matches);
        if (exam && await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM student_exam_annotation
            WHERE student_id={student} AND exam_id={archive} AND position={position}
            """).AnyAsync(ct)) throw new ExtractionException("annotated_page", 409);

        // Never edit a published page, an analyzed archive or another caller's worksheet.
        var changed = exam
            ? await db.Database.ExecuteSqlAsync($"""
                UPDATE student_exam SET pages[{position}]={replacement}
                WHERE student_id={student} AND id={archive} AND pages[{position}]={failed} AND analysis_job IS NULL
                """,ct)
            : await db.Database.ExecuteSqlAsync($"""
                UPDATE student_worksheet SET pages[{position}]={replacement}
                WHERE student_id={student} AND caller={owner} AND id={archive} AND pages[{position}]={failed} AND analysis_job IS NULL
                """,ct);
        if (changed != 1) throw new ExtractionException("page_changed", 409);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE archive_page_use SET page_id={replacement}
            WHERE student_id={student} AND scope={scope} AND archive_id={archive} AND page_id={failed}
            """,ct);
        await BindArchiveFilesAsync(db, student, archive, pages, ct, worksheet: !exam);
        await tx.CommitAsync(ct);
    }
}
