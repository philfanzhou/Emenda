using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal static class ManagedLegacyImageUpload
{
    private const int Limit = 15 * 1024 * 1024;

    internal static async Task<IResult> ReplaceAsync(Guid id, int index, HttpRequest request,
        MistakeDbContext db, ManagedLegacyImageStore store, CancellationToken ct)
    {
        if (store.Identity is null) return Results.StatusCode(503);
        var processor = request.HttpContext.RequestServices?.GetService<ImageProcessing.OrientationFiles>();
        var limit = processor == null ? Limit : 30 * 1024 * 1024;
        if (request.ContentLength > limit) return Results.StatusCode(413);
        var mime = request.ContentType;
        if (mime == null || (processor == null ? mime is not ("image/jpeg" or "image/png") : !ImageProcessing.InputFormats.Supports(mime))) return Results.StatusCode(415);
        if (index < 0) return Results.NotFound();
        if (!await store.BucketAvailableAsync(ct)) return Results.StatusCode(503);

        byte[]? bytes;
        try { bytes = await ImageBytes.ReadAsync(request.Body, limit, ct, request.ContentLength); }
        catch (EndOfStreamException) { return Results.BadRequest(); }
        if (bytes == null) return Results.StatusCode(413);
        try
        {
            if (processor != null)
            {
                var normalized = await processor.PrepareAsync($"legacy:{id:N}:{index}",
                    new Emenda.Service.Intake.ExtractionImage { ContentType = mime, Content = bytes },ct);
                bytes = normalized.Content;
                mime = normalized.ContentType;
            }
            QuestionImage.Inspect(bytes, mime);
            await ImageVariants.RenderAsync(bytes, ct);
        }
        catch (Emenda.Service.Intake.ExtractionException failure) { return Results.StatusCode(failure.Status); }
        catch (Exception ex) when (ex is ArgumentException or ImageMagick.MagickException or InvalidDataException)
        {
            return Results.BadRequest();
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var item = await db.MistakeItems.FromSqlInterpolated($"SELECT * FROM mistake_item_images WHERE id={id} AND withdrawn_at IS NULL FOR UPDATE")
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
