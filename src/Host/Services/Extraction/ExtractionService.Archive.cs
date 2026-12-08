using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private static async Task<bool> ArchiveIfReviewedAsync(MistakeDbContext db, ExtractionJobEntity job,
        CancellationToken ct, Guid? requestKey = null)
    {
        var pending = from question in db.ExtractionQuestions
                      join item in db.MistakeItems on question.ItemId equals item.Id
                      where question.JobId == job.Id && question.Active && item.ReviewStatus == (int)ReviewStatus.PendingReview
                      select item.Id;
        if (await pending.AnyAsync(ct)) return false;
        // A question flagged as undrawable still needs a recrop, which an archived task no longer accepts.
        if ((await CurrentSnapshotAsync(db, job, ct)).Questions.Any(q => q.ImageError is not null)) return false;
        job.Status = "Archived";
        job.UpdatedAt = await NowAsync(db, ct);
        job.ArchivedAt = job.UpdatedAt;
        job.ArchiveRequestKey = requestKey;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// A retained confirmed crop at a display size. The crop stays referenced after its task is deleted,
    /// so cleanup keeps it and its variants together; a missing variant is rendered from the verified file.
    /// </summary>
    public async Task<(byte[] Bytes, string ContentType)> ReadRetainedCropAsync(ExtractionAccess access, Guid itemId, int index,
        string? size, CancellationToken ct)
    {
        var display = DisplaySize(size);
        if (index < 0) throw new ExtractionException("not_found", 404);
        await using var db = Open();
        var (item, jobId) = await RetainedItemAsync(db, access, itemId, ct);
        return await ReadItemImageAsync(item, jobId, index, display, ct);
    }

    // The caller has already authorized this item. Its own ordered regions and immutable object
    // names (or historical retained-file manifest) identify the image without loading a task.
    internal async Task<(byte[] Bytes, string ContentType)> ReadItemImageAsync(MistakeItemEntity item, Guid jobId,
        int index, string display, CancellationToken ct)
    {
        if (index < 0 || index >= item.SourceRegions.Count) throw new ExtractionException("not_found", 404);
        var path = item.SourceRegions[index].SourceImagePath;
        if (!IsJobObjectPath(jobId, path)) throw new ExtractionException("not_found", 404);
        if (display == Emenda.Common.Oss.ImageVariants.Full) return await ReadRetainedFileAsync(item, jobId, path, ct);
        return (await VariantAsync(path, display, async token => (await ReadRetainedFileAsync(item, jobId, path, token)).Bytes, ct),
            Emenda.Common.Oss.ImageVariants.ContentType);
    }

    internal async Task<(byte[] Bytes, string ContentType)> ReadWithdrawalImageAsync(ExtractionAccess access, Guid jobId,
        Guid requestKey, int index, string? size, CancellationToken ct)
    {
        RequireDeletionAccess(access);
        var display = DisplaySize(size);
        await using var db = Open();
        var json = await db.ExtractionRevisions.Where(r => r.JobId == jobId && r.RequestKey == requestKey)
            .Select(r => r.WithdrawalJson).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("not_found", 404);
        var previous = Payload.Read<ExtractionQuestionView>(json);
        var image = index >= 0 && index < previous.Images.Count
            ? (previous.Images[index].Path, previous.Images[index].Length, previous.Images[index].Sha256)
            : index == previous.Images.Count && previous.PrimaryImage is { } picture
                ? (picture.Path, picture.Length, picture.Sha256)
                : throw new ExtractionException("not_found", 404);
        if (!IsJobObjectPath(jobId, image.Path)) throw new ExtractionException("not_found", 404);
        Task<byte[]> Verified(CancellationToken token) => VerifiedImageAsync(image.Path, image.Length, image.Sha256, token);
        if (display == Emenda.Common.Oss.ImageVariants.Full) return (await Verified(ct), "image/png");
        return (await VariantAsync(image.Path, display, Verified, ct), Emenda.Common.Oss.ImageVariants.ContentType);
    }

    private static async Task<(MistakeItemEntity Item, Guid JobId)> RetainedItemAsync(MistakeDbContext db,
        ExtractionAccess access, Guid itemId, CancellationToken ct)
    {
        var item = await db.MistakeItems.AsNoTracking().SingleOrDefaultAsync(i =>
            i.Id == itemId && i.ReviewStatus == (int)ReviewStatus.Confirmed, ct);
        if (item is null || MistakeSource.ExtractionJobId(item) is not { } jobId)
            throw new ExtractionException("not_found", 404);
        var ownerHash = Payload.HashJson(Owner(access));
        if (!await db.ExtractionDeletions.AnyAsync(d => d.JobId == jobId &&
            (access.Administrator || d.OwnerHash == ownerHash), ct))
            throw new ExtractionException("not_found", 404);
        return (item!, jobId);
    }

    private async Task<(byte[] Bytes, string ContentType)> ReadRetainedFileAsync(MistakeItemEntity item,
        Guid jobId, string path, CancellationToken ct)
    {
        if (!IsJobObjectPath(jobId, path)) throw new ExtractionException("not_found", 404);
        if (MistakeSource.RetainedFiles(item) is { } manifest)
        {
            var file = JsonSerializer.Deserialize<List<RetainedFile>>(manifest, Payload.Json)?.SingleOrDefault(f => f.Path == path)
                ?? throw new ExtractionException("not_found", 404);
            if (file.ContentType is not ("image/png" or "image/jpeg") || file.Length <= 0 ||
                file.Sha256.Length != 64 || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new ExtractionException("invalid_retained_state", 503);
            var bytes = await ReadObjectAsync(path, Rules.MaxCropBytes, ct);
            if (bytes.LongLength != file.Length || Payload.HashBytes(bytes) != file.Sha256)
                throw new ExtractionException("retained_image_bytes_conflict", 503);
            return (bytes, file.ContentType);
        }

        return await ReadLegacyFileAsync(path, ct);
    }

    private async Task<(byte[] Bytes, string ContentType)> ReadLegacyFileAsync(string path, CancellationToken ct)
    {
        // rc.12 receipts have no file manifest. Exact owner-bound references remain readable;
        // crop names carry a full digest (new) or a 16-hex digest (historical).
        var contentType = path.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg";
        var limit = path.Contains("/versions/", StringComparison.Ordinal) ? Rules.MaxCropBytes : Rules.MaxImageBytes;
        var retained = await ReadObjectAsync(path, limit, ct);
        if (path.Contains("/versions/", StringComparison.Ordinal))
        {
            var hash = path[(path.LastIndexOf('-') + 1)..^4];
            if (!Payload.HashBytes(retained).AsSpan(0, hash.Length).SequenceEqual(hash))
                throw new ExtractionException("crop_bytes_conflict", 503);
        }
        return (retained, contentType);
    }
}
