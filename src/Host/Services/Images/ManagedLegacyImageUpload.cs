using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal static class ManagedLegacyImageUpload
{
    private const int Limit = 15 * 1024 * 1024;

    /// <summary>The chunk size a replacement image body is read in.</summary>
    private const int ReadBufferBytes = 81920;

    internal static async Task<IResult> ReplaceAsync(Guid id, int index, HttpRequest request,
        MistakeDbContext db, ManagedLegacyImageStore store, CancellationToken ct)
    {
        if (store.Identity is null) return Results.StatusCode(503);
        if (request.ContentLength > Limit) return Results.StatusCode(413);
        var mime = request.ContentType;
        if (mime is not ("image/jpeg" or "image/png")) return Results.StatusCode(415);
        if (index < 0) return Results.NotFound();
        if (!await store.BucketAvailableAsync(ct)) return Results.StatusCode(503);

        using var buffer = new MemoryStream();
        var chunk = new byte[ReadBufferBytes];
        int n;
        while ((n = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > Limit) return Results.StatusCode(413);
            buffer.Write(chunk, 0, n);
        }
        var bytes = buffer.ToArray();
        try
        {
            QuestionImage.Inspect(bytes, mime);
            ImageVariants.Render(bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or ImageMagick.MagickException or InvalidDataException)
        {
            return Results.BadRequest();
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var item = await db.MistakeItems.FromSqlInterpolated($"SELECT * FROM mistake_item WHERE id={id} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (item is null) return Results.NotFound();
        if (item.SourceKind != MistakeSource.Legacy) return Results.Conflict(new { errorKind = "source_managed" });
        if (index >= item.SourceRegions.Count) return Results.NotFound();
        var previous = item.SourceRegions[index].SourceImagePath;
        var identical = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM managed_legacy_image WHERE path={previous} AND store={store.Identity} AND sha256={digest}
            """).AnyAsync(ct);
        if (identical) return Results.Ok(new { sourceImagePath = previous });
        var owner = Extraction.Payload.Identity(item.StudentId).ToString("N");
        var path = ManagedLegacyImageSchema.Prefix + Guid.NewGuid().ToString("N");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO managed_legacy_image(path,store,sha256,media_type,item_count,original,next_attempt,student_key,layout_state)
            VALUES ({path},{store.Identity},{digest},{mime},0,{bytes},clock_timestamp(),{owner},'current')
            """, ct);
        item.SourceRegions[index].SourceImagePath = path;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { sourceImagePath = path });
    }
}
