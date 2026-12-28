using Emenda.Host.Services.Images;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Service;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

/// <summary>
/// One authenticated read for every picture a mistake shows, at any display size. Extraction crops are
/// read from the authorized item’s own file references (digest-verified) and legacy images directly; no storage URL is exposed.
/// </summary>
public static class MistakeImageEndpoints
{
    internal const int MaxLegacyBytes = 15 * 1024 * 1024;

    public static WebApplication MapMistakeImageEndpoints(this WebApplication app)
    {
        app.MapGet("/api/mistakes/{id:guid}/images/{index:int}", ReadImageAsync);
        app.MapPut("/api/mistakes/{id:guid}/images/{index:int}", ManagedLegacyImageUpload.ReplaceAsync);
        return app;
    }

    private static async Task<IResult> ReadImageAsync(HttpContext http, Guid id, int index, string? size,
        MistakeDbContext db, IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory loggers, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        var caller = http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] as string;
        if (string.IsNullOrWhiteSpace(caller)) return Error("caller_required", 401);
        return await ReadImageCoreAsync(id, index, size, db, oss, managed, extraction, loggers, ct);
    }

    internal static async Task<IResult> ReadImageCoreAsync(Guid id, int index, string? size,
        MistakeDbContext db, IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory loggers, CancellationToken ct,
        IQueryable<MistakeItemEntity>? visibleItems = null)
    {
        if (ImageVariants.Normalize(size) is not { } display) return Error("invalid_size", 400);
        try
        {
            // Apply any additional student/review restrictions in the same query that loads the file references.
            var item = await (visibleItems ?? db.MistakeItems).AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
            if (item is null || index < 0 || index >= item.SourceRegions.Count) return Error("not_found", 404);
            var path = item.SourceRegions[index].SourceImagePath ?? "";
            if (item.SourceKind == MistakeSource.Extraction)
            {
                if (MistakeSource.ExtractionJobId(item) is not { } jobId) return Error("not_found", 404);
                return File(await extraction.ReadItemImageAsync(item, jobId, index, display, ct));
            }
            if (path.StartsWith(ManagedLegacyImageSchema.Prefix, StringComparison.Ordinal))
                return await managed.ReadAsync(db, path, display, ct);
            if (MistakeHttpEndpoints.IsWorksheetPagePath(path) || !path.StartsWith("mistakes/", StringComparison.Ordinal) || path.StartsWith("mistakes/extractions/", StringComparison.Ordinal)
                || ThumbnailHelper.IsThumbnailPath(path))
                return Error("not_found", 404);
            // Retired conversation evidence belongs to other callers; a legacy row cannot be pointed at it.
            if (MistakeHttpEndpoints.IsRetiredConversationPath(path)) return Error("not_found", 404);
            async Task<byte[]> Parent(CancellationToken token) =>
                await ReadLegacyStreamAsync(await oss.OpenReadAsync(path, token)
                    ?? throw new FileNotFoundException("Image object not found.", path), token);
            if (display == ImageVariants.Full)
            {
                // Forward the stored stream directly; a missing object is a 404 from the GET itself.
                var stream = await oss.OpenReadAsync(path, ct)
                    ?? throw new FileNotFoundException("Image object not found.", path);
                // The buffered path rejected anything above MaxLegacyBytes; keep that bound for the response.
                if (stream is IObjectContentLength sized && sized.ContentLength is > MaxLegacyBytes)
                {
                    await stream.DisposeAsync();
                    throw new InvalidDataException("Legacy image exceeds the byte budget.");
                }
                return File(stream, MediaType(path));
            }
            return File((await ImageVariants.ReadOrCreateAsync(oss, path, display, Parent, ct), ImageVariants.ContentType));
        }
        catch (ExtractionException error) { return Error(error.Code, error.Status); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (FileNotFoundException) { return Error("not_found", 404); }
        catch (Exception error) when (error is ImageMagick.MagickException or InvalidDataException or IOException)
        {
            loggers.CreateLogger("MistakeImages").LogWarning("Mistake image unavailable {ErrorType}", error.GetType().Name);
            return Error("image_unavailable", 503);
        }
    }

    internal static async Task<byte[]> ReadLegacyStreamAsync(Stream source, CancellationToken ct)
    {
        await using var stream = source;
        return await ImageBytes.ReadAsync(stream, MaxLegacyBytes, ct)
            ?? throw new InvalidDataException("Image exceeds its size budget.");
    }

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg"
    };

    // The item address is stable while a correction can replace its picture, so responses are not cached.
    private static IResult File((byte[] Bytes, string ContentType) image) => Results.File(image.Bytes, image.ContentType);
    private static IResult File(Stream image, string contentType) => Results.File(image, contentType);

    // Same error envelope as the rest of the /api/mistakes namespace.
    private static IResult Error(string code, int status) => Results.Json(new { success = false, errorKind = code }, statusCode: status);
}
