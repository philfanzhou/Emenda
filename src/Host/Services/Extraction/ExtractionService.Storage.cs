using System.Security.Cryptography;
using System.Text;
using Emenda.Common.Oss;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private async Task<byte[]> ReadObjectAsync(string path, int limit, CancellationToken ct)
    {
        var pending = oss.DownloadAsync(path);
        Stream stream;
        try { stream = await pending.WaitAsync(ct); }
        catch (OperationCanceledException)
        {
            _ = pending.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); }, TaskScheduler.Default);
            throw;
        }
        await using (stream)
        {
            return await ImageBytes.ReadAsync(stream, limit, ct)
                ?? throw new ExtractionException("image_too_large", 503);
        }
    }

    private IStudentOriginals SharedOriginals => studentOriginals ?? throw new ExtractionException("student_original_unavailable", 503);

    private async Task<ExtractionSource> StoreSourceAsync(ExtractionSource source, byte[] bytes, CancellationToken ct)
    {
        if (StudentOriginalReference.From(source.Path) is not { } shared)
        {
            await StoreAsync(source.Path, bytes, source.ContentType, ct);
            return source;
        }
        if (shared.Image == Guid.Empty)
        {
            var image = await SharedOriginals.AttachAsync(shared.Student, shared.Job, source, bytes, ct);
            if (image == Guid.Empty) throw StudentOriginalReference.Invalid();
            source = source with {Path = (shared with {Image=image}).Receipt, ImageRevision = 1};
        }
        if (orientation != null && !source.OrientationChecked)
        {
            var image = StudentOriginalReference.From(source.Path)!.Image;
            for (int wait = 0; ; wait++)
            {
                try
                {
                    var current = await SharedOriginals.CurrentAsync(shared.Student,shared.Job,image,ct);
                    source = new ExtractionSource(source.Id,source.Path,current.MimeType,current.ByteLength,current.ContentSha256,
                        current.Width,current.Height,null)
                    {
                        OrientationChecked = true, ImageRevision = current.Revision,
                        UploadRotation = source.Sha256 == current.ContentSha256 ? null : new(source.Sha256,source.ContentType,0)
                    };
                    break;
                }
                catch (ExtractionException e) when (wait < 80 && e.Status == 503) { await Task.Delay(250,ct); }
            }
        }
        await VerifiedSourceAsync(source, ct);
        return source;
    }

    private async Task<byte[]> VerifiedSourceAsync(ExtractionSource source, CancellationToken ct)
    {
        var bytes = StudentOriginalReference.From(source.Path) is { } shared
            ? shared.Image != Guid.Empty ? await SharedOriginals.ReadAsync(shared.Student, shared.Job, shared.Image, source, ct)
                : throw new ExtractionException("original_attach_pending",503)
            : await ReadObjectAsync(source.Path, Rules.MaxImageBytes, ct);
        if (bytes.LongLength != source.Length || Payload.HashBytes(bytes) != source.Sha256)
            throw new ExtractionException("source_bytes_conflict", 503);
        return bytes;
    }

    private async Task StoreAsync(string path, byte[] bytes, string contentType, CancellationToken ct)
    {
        if (!await oss.ObjectExistsAsync(path).WaitAsync(ct))
        {
            var split = path.LastIndexOf('/');
            var folder = path[(path.IndexOf('/') + 1)..split];
            // Do not release the job lock while an uncancellable PUT can still complete.
            var actual = await oss.UploadAsync(bytes, path[(split + 1)..], contentType, path.StartsWith("emenda/", StringComparison.Ordinal) ? OssBucket.Emenda : OssBucket.Mistakes, folder);
            if (actual != path) throw new ExtractionException("storage_path_conflict", 503);
        }
        var stored = await ReadObjectAsync(path, Rules.MaxCropBytes, ct);
        if (stored.Length != bytes.Length || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(stored), SHA256.HashData(bytes)))
            throw new ExtractionException("storage_bytes_conflict", 503);
    }

    /// <summary>Validates a requested display size before any lookup; unknown sizes never reach storage.</summary>
    internal static string DisplaySize(string? size) =>
        ImageVariants.Normalize(size) ?? throw new ExtractionException("invalid_size");

    public async Task<(byte[] Bytes, string ContentType)> ReadSourceAsync(ExtractionAccess access, Guid id,
        Guid sourceId, CancellationToken ct = default) => await ReadSourceAsync(access, id, sourceId, null, ct);

    public async Task<(byte[] Bytes, string ContentType)> ReadSourceAsync(ExtractionAccess access, Guid id,
        Guid sourceId, string? size, CancellationToken ct = default)
    {
        var display = DisplaySize(size);
        ExtractionSource source;
        await using (var db = Open())
        {
            var job = await FindAsync(db, access, id, ct, readArchived: true);
            source = Sources(job).SingleOrDefault(s => s.Id == sourceId) ?? throw new ExtractionException("not_found", 404);
        }
        if (display == ImageVariants.Full) return (await VerifiedSourceAsync(source, ct), source.ContentType);
        return (await VariantAsync(source.Path, display, token => VerifiedSourceAsync(source, token), ct), ImageVariants.ContentType);
    }

    public async Task<(byte[] Bytes, string ContentType)> ReadCropAsync(ExtractionAccess access, Guid id,
        Guid questionId, int version, int index, CancellationToken ct = default) =>
        await ReadCropAsync(access, id, questionId, version, index, null, ct);

    public async Task<(byte[] Bytes, string ContentType)> ReadCropAsync(ExtractionAccess access, Guid id,
        Guid questionId, int version, int index, string? size, CancellationToken ct = default) =>
        await (await PrepareCropAsync(access, id, questionId, version, index, size, ct)).Read(ct);

    /// <summary>Authorizes a versioned crop and computes its immutable tag before any storage read.</summary>
    internal async Task<PreparedImage> PrepareCropAsync(ExtractionAccess access, Guid id,
        Guid questionId, int version, int index, string? size, CancellationToken ct)
    {
        var display = DisplaySize(size);
        var snapshot = await GetVersionAsync(access, id, version, ct);
        var question = snapshot.Questions.SingleOrDefault(q => q.Question.Id == questionId)
            ?? throw new ExtractionException("not_found", 404);
        if (index == question.Images.Count && question.PrimaryImage is { } primary && IsJobObjectPath(id, primary.Path))
            return Prepare(primary.Path, display, "image/png",
                token => VerifiedImageAsync(primary.Path, primary.Length, primary.Sha256, token));
        if (index < 0 || index >= question.Images.Count) throw new ExtractionException("not_found", 404);
        var crop = question.Images[index];
        if (!IsJobObjectPath(id, crop.Path)) throw new ExtractionException("not_found", 404);
        return Prepare(crop.Path, display, "image/png", token => VerifiedCropAsync(crop, token));
    }

    /// <summary>Authorizes a withdrawal snapshot image and computes its immutable tag before any storage read.</summary>
    internal async Task<PreparedImage> PrepareWithdrawalImageAsync(ExtractionAccess access, Guid jobId,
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
        return Prepare(image.Path, display, "image/png", Verified);
    }

    /// <summary>Authorizes a retained confirmed crop and computes its immutable tag before any storage read.</summary>
    internal async Task<PreparedImage> PrepareRetainedCropAsync(ExtractionAccess access, Guid itemId, int index,
        string? size, CancellationToken ct)
    {
        var display = DisplaySize(size);
        if (index < 0) throw new ExtractionException("not_found", 404);
        await using var db = Open();
        var (item, jobId) = await RetainedItemAsync(db, access, itemId, ct);
        if (index >= item.SourceRegions.Count) throw new ExtractionException("not_found", 404);
        var path = item.SourceRegions[index].SourceImagePath;
        if (!IsJobObjectPath(jobId, path)) throw new ExtractionException("not_found", 404);
        var tag = ImageTag(path, display);
        return new(tag, async token =>
        {
            if (display == ImageVariants.Full) return await ReadRetainedFileAsync(item, jobId, path, token);
            return (await VariantAsync(path, display,
                async variantToken => (await ReadRetainedFileAsync(item, jobId, path, variantToken)).Bytes, token),
                ImageVariants.ContentType);
        });
    }

    internal sealed record PreparedImage(string ETag, Func<CancellationToken, Task<(byte[] Bytes, string ContentType)>> Read);

    internal static string ImageTag(string path, string display) =>
        '"' + Payload.HashBytes(Encoding.UTF8.GetBytes($"{path}\n{display}")) + '"';

    private PreparedImage Prepare(string path, string display, string fullContentType,
        Func<CancellationToken, Task<byte[]>> parent)
    {
        var tag = ImageTag(path, display);
        return new(tag, async token =>
            display == ImageVariants.Full
                ? (await parent(token), fullContentType)
                : (await VariantAsync(path, display, parent, token), ImageVariants.ContentType));
    }

    private Task<byte[]> VerifiedCropAsync(ExtractionCrop crop, CancellationToken ct) =>
        VerifiedImageAsync(crop.Path, crop.Length, crop.Sha256, ct);

    private async Task<byte[]> VerifiedImageAsync(string path, long length, string sha256, CancellationToken ct)
    {
        var bytes = await ReadObjectAsync(path, Rules.MaxCropBytes, ct);
        if (bytes.LongLength != length || Payload.HashBytes(bytes) != sha256)
            throw new ExtractionException("crop_bytes_conflict", 503);
        return bytes;
    }

    // Variants are a cache: a miss renders from the verified parent; an undecodable parent is a storage fault.
    private async Task<byte[]> VariantAsync(string parentPath, string size, Func<CancellationToken, Task<byte[]>> parent,
        CancellationToken ct)
    {
        try
        {
            if (StudentOriginalReference.From(parentPath) is not null)
                return (await ImageVariants.RenderOnceAsync(oss, parentPath, parent, ct))[size];
            return await ImageVariants.ReadOrCreateAsync(oss, parentPath, size, parent, ct);
        }
        catch (Exception error) when (error is ImageMagick.MagickException or InvalidDataException)
        {
            logger.LogWarning("Image variant rendering failed {ErrorType}", error.GetType().Name);
            throw new ExtractionException("image_unavailable", 503);
        }
    }

    private async Task<ExtractionSnapshot> BuildSnapshotAsync(Guid jobId, Guid requestKey,
        List<ExtractionQuestionDraft> drafts, List<ExtractionSource> sources, ExtractionSnapshot? prior, CancellationToken ct, IReadOnlySet<Guid>? retainedQuestions = null)
    {
        var result = new List<ExtractionQuestionView>();
        var pages = sources.ToDictionary(s => s.Id);
        var previous = (prior?.Questions ?? []).ToDictionary(q => q.Question.Id);
        foreach (var draft in drafts)
        {
            var old = previous.GetValueOrDefault(draft.Id);
            if (old is not null && retainedQuestions?.Contains(draft.Id) == true)
            {
                result.Add(old);
                continue;
            }
            if (!Rules.Collected(draft) || old?.ItemDeleted == true)
            {
                result.Add(new(draft, old?.ItemId, old?.ItemDeleted ?? false, []));
                continue;
            }
            // A record from before single pictures keeps its stored images while its boxes and layout are unchanged.
            if (old is { Images.Count: > 0 } && old.Question.Regions.SequenceEqual(draft.Regions) &&
                Payload.HashJson(old.Question.Composition) == Payload.HashJson(draft.Composition))
            {
                result.Add(new(draft, old.ItemId, false, old.Images) { PrimaryImage = old.PrimaryImage });
                continue;
            }
            if (PictureMatches(old, draft, pages))
            {
                result.Add(new(draft, old!.ItemId, false, []) { PrimaryImage = old.PrimaryImage, ImageWarning = old.ImageWarning });
                continue;
            }
            var (picture, reduced) = await ComposeQuestionImageAsync(jobId, requestKey, draft, pages, ct);
            result.Add(new(draft, old?.ItemId, false, []) { PrimaryImage = picture, ImageWarning = reduced ? PictureReduced : null });
        }
        return new(result);
    }
}
