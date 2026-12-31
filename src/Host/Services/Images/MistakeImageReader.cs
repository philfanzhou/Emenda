using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Host.Services.Extraction;
using Emenda.Service;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal static class MistakeImageReader
{
    internal const int MaxLegacyBytes = 15 * 1024 * 1024;

    internal static async Task<MistakePicture> ReadAsync(Guid id, int index, string? size,
        MistakeDbContext db, IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory loggers, CancellationToken ct,
        IQueryable<MistakeItemEntity>? visibleItems = null)
    {
        if (ImageVariants.Normalize(size) is not { } display) throw new ExtractionException("invalid_size", 400);
        try
        {
            // Apply any additional student/review restrictions in the same query that loads the file references.
            var item = await (visibleItems ?? db.ActiveMistakes).AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
            if (item is null || index < 0 || index >= item.SourceRegions.Count) throw new ExtractionException("not_found", 404);
            var path = item.SourceRegions[index].SourceImagePath ?? "";
            if (item.SourceKind == MistakeSource.Extraction)
            {
                if (MistakeSource.ExtractionJobId(item) is not { } jobId) throw new ExtractionException("not_found", 404);
                var image = await extraction.ReadItemImageAsync(item, jobId, index, display, ct);
                return MistakePicture.Buffered(image.Bytes, image.ContentType);
            }
            if (path.StartsWith(ManagedLegacyImageSchema.Prefix, StringComparison.Ordinal))
                return await managed.ReadAsync(db, path, display, ct);
            if (MistakeHttpEndpoints.IsWorksheetPagePath(path) || !path.StartsWith("mistakes/", StringComparison.Ordinal) || path.StartsWith("mistakes/extractions/", StringComparison.Ordinal)
                || ThumbnailHelper.IsThumbnailPath(path))
                throw new ExtractionException("not_found", 404);
            // Retired conversation evidence belongs to other callers; a legacy row cannot be pointed at it.
            if (MistakeHttpEndpoints.IsRetiredConversationPath(path)) throw new ExtractionException("not_found", 404);
            var objectSize = display == ImageVariants.Full ? await oss.GetObjectSizeAsync(path, ct) : null;
            if (objectSize is null && !await oss.ObjectExistsOrThrowAsync(path, ct)) throw new ExtractionException("not_found", 404);
            async Task<byte[]> Parent(CancellationToken token) =>
                await ReadLegacyStreamAsync(await oss.DownloadAsync(path).WaitAsync(token), token);
            if (display == ImageVariants.Full)
            {
                if (objectSize > MaxLegacyBytes) throw new ExtractionException("image_unavailable", 503);
                return MistakePicture.Stored(oss, path, MediaType(path));
            }
            return MistakePicture.Buffered(await ImageVariants.ReadOrCreateAsync(oss, path, display, Parent, ct), ImageVariants.ContentType);
        }
        catch (FileNotFoundException) { throw new ExtractionException("not_found", 404); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is ImageMagick.MagickException or InvalidDataException or IOException or HttpRequestException or Minio.Exceptions.MinioException)
        {
            loggers.CreateLogger("MistakeImages").LogWarning("Mistake image unavailable {ErrorType}", error.GetType().Name);
            throw new ExtractionException("image_unavailable", 503);
        }
    }

    private static async Task<byte[]> ReadLegacyStreamAsync(Stream source, CancellationToken ct)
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
}
