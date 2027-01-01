using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal static class ImageFiles
{
    internal static async Task RecordAsync(DbContextOptions<MistakeDbContext> options, string handle,
        string key, byte[] bytes, string mime, CancellationToken ct)
    {
        await using var db = new MistakeDbContext(options);
        var hash = Payload.HashBytes(bytes);
        if (ImageLayout.Variant(key, out var parents, out var variant))
        {
            // A legacy receipt and its archive may both resolve to this physical parent.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO image_file(file_id,image_id,object_key,content_sha256,mime_type,byte_length,variant,source_file_id)
                SELECT gen_random_uuid(),f.image_id,{key},{hash},{mime},{bytes.LongLength},{variant},f.file_id
                FROM image_file f JOIN image i ON i.current_file_id=f.file_id WHERE f.object_key=ANY({parents})
                ON CONFLICT(source_file_id,variant) DO UPDATE SET
                  content_sha256=excluded.content_sha256,mime_type=excluded.mime_type,byte_length=excluded.byte_length,
                  object_key=excluded.object_key
                """, ct);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var image = await db.Database.SqlQuery<Guid>($"SELECT register_image({handle}) AS \"Value\"").SingleAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE image_file f SET object_key={key},content_sha256={hash},mime_type={mime},byte_length={bytes.LongLength}
            FROM image i WHERE i.image_id={image} AND f.file_id=i.current_file_id
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task<string?> ResolveAsync(MistakeDbContext db, string handle, CancellationToken ct) =>
        await db.Database.SqlQuery<string>($"""
            SELECT f.object_key AS "Value" FROM image i JOIN image_file f ON i.current_file_id=f.file_id
            WHERE i.handle={handle}
            """).SingleOrDefaultAsync(ct);
}
