using Emenda.Database;
using Emenda.Host.Services.Images;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private sealed record Candidate(string Student, Guid Id, Guid Image);
    private sealed record Archive(Guid Id, bool Worksheet);

    internal async Task<bool> PublishPageAsync(CancellationToken ct)
    {
        if (orientation == null) return false;
        await using var db = Open();
        var next = await db.Database.SqlQueryRaw<Candidate>("""
            SELECT p.student_id AS "Student",p.id AS "Id",p.pending_image AS "Image"
            FROM worksheet_page p JOIN image i ON i.image_id=p.pending_image
            WHERE i.orientation_status='complete' ORDER BY random() LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if (next == null) return false;
        var input = await orientation.CurrentAsync(next.Image,false,ct);
        var hash = Payload.HashBytes(input.Content);
        var path = PagePath(next.Student,hash,input.ContentType);
        var source = DescribeUpload(input,hash,(_,_)=>path);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await ResolvePagesAsync(db,next.Student,[next.Id],ct,lockForSave:true);
        if (rows[0].PendingImage != next.Image) return true;
        await LockAsync(db,path,ct);
        await StoreAsync(path,input.Content,input.ContentType,ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE worksheet_page SET pending_image=NULL,sha256={hash},content_type={input.ContentType},
                length={input.Content.Length},width={source.Width},height={source.Height},orientation={source.Orientation}
            WHERE student_id={next.Student} AND id={next.Id} AND pending_image={next.Image}
            """,ct);
        await ImageVariantSchema.EnqueueAsync(db,[path],ct);
        var pages = await ResolvePagesAsync(db,next.Student,[next.Id],ct);
        var archives = await db.Database.SqlQuery<Archive>($"""
            SELECT id AS "Id",false AS "Worksheet" FROM student_exam
                WHERE student_id={next.Student} AND {next.Id}=ANY(pages)
            UNION SELECT id,true FROM student_worksheet
                WHERE student_id={next.Student} AND {next.Id}=ANY(pages)
            ORDER BY 1,2
            """).ToListAsync(ct);
        foreach (var archive in archives)
        {
            await LockAsync(db,archive.Id.ToString(),ct);
            await BindArchiveFilesAsync(db,next.Student,archive.Id,pages,ct,archive.Worksheet);
            // Serializing per archive lets the last publisher see every prior page commit.
            if (archive.Worksheet)
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE student_worksheet a SET review_pending=NULL WHERE student_id={next.Student}
                    AND id={archive.Id} AND review_pending IS NOT NULL AND NOT EXISTS (
                        SELECT FROM worksheet_page p WHERE p.student_id=a.student_id AND p.id=ANY(a.pages)
                            AND p.pending_image IS NOT NULL)
                    """,ct);
            else
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE student_exam a SET review_pending=NULL WHERE student_id={next.Student}
                    AND id={archive.Id} AND review_pending IS NOT NULL AND NOT EXISTS (
                        SELECT FROM worksheet_page p WHERE p.student_id=a.student_id AND p.id=ANY(a.pages)
                            AND p.pending_image IS NOT NULL)
                    """,ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }
}
