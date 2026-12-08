using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Service.Intake;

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
            if (stream.CanSeek && stream.Length > limit) throw new ExtractionException("image_too_large", 503);
            using var memory = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, ct);
                if (count == 0) return memory.ToArray();
                if (memory.Length + count > limit) throw new ExtractionException("image_too_large", 503);
                await memory.WriteAsync(buffer.AsMemory(0, count), ct);
            }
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
            source = source with {Path = (shared with {Image=image}).Path};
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
            var folder = path["mistakes/".Length..split];
            // Do not release the job lock while an uncancellable PUT can still complete.
            var actual = await oss.UploadAsync(bytes, path[(split + 1)..], contentType, OssBucket.Mistakes, folder);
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
        Guid questionId, int version, int index, string? size, CancellationToken ct = default)
    {
        var display = DisplaySize(size);
        var snapshot = await GetVersionAsync(access, id, version, ct);
        var question = snapshot.Questions.SingleOrDefault(q => q.Question.Id == questionId)
            ?? throw new ExtractionException("not_found", 404);
        if (index == question.Images.Count && question.PrimaryImage is { } primary && IsJobObjectPath(id, primary.Path))
        {
            Task<byte[]> Parent(CancellationToken token) => VerifiedImageAsync(primary.Path, primary.Length, primary.Sha256, token);
            if (display != ImageVariants.Full) return (await VariantAsync(primary.Path, display, Parent, ct), ImageVariants.ContentType);
            return (await Parent(ct), "image/png");
        }
        if (index < 0 || index >= question.Images.Count) throw new ExtractionException("not_found", 404);
        var crop = question.Images[index];
        if (!IsJobObjectPath(id, crop.Path)) throw new ExtractionException("not_found", 404);
        if (display != ImageVariants.Full)
            return (await VariantAsync(crop.Path, display, token => VerifiedCropAsync(crop, token), ct), ImageVariants.ContentType);
        return (await VerifiedCropAsync(crop, ct), "image/png");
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
                return ImageVariants.Render(await parent(ct))[size];
            return await ImageVariants.ReadOrCreateAsync(oss, parentPath, size, parent, ct);
        }
        catch (Exception error) when (error is ImageMagick.MagickException or InvalidDataException)
        {
            logger.LogWarning("Image variant rendering failed {ErrorType}", error.GetType().Name);
            throw new ExtractionException("image_unavailable", 503);
        }
    }

    private async Task<ExtractionCrop> StoreCropAsync(Guid jobId, Guid requestKey, ExtractionSource original,
        ExtractionRegion region, CancellationToken ct)
    {
        var bytes = await VerifiedSourceAsync(original, ct);
        var crop = QuestionImage.Crop(bytes, region.X0, region.Y0, region.X1, region.Y1);
        if (crop.Bytes.Length > Rules.MaxCropBytes) throw new ExtractionException("crop_too_large", 413);
        var hash = Payload.HashBytes(crop.Bytes);
        var key = $"mistakes/extractions/{jobId:N}/versions/{requestKey:N}/{Payload.HashJson(region)}-{hash}.png";
        await TrackObjectAsync(jobId, key, ct);
        await StoreAsync(key, crop.Bytes, "image/png", ct);
        return new ExtractionCrop(key, crop.Width, crop.Height, region.SourceId, region, crop.Bytes.LongLength, hash);
    }

    private async Task<ExtractionSnapshot> BuildSnapshotAsync(Guid jobId, Guid requestKey,
        List<ExtractionQuestionDraft> drafts, List<ExtractionSource> sources, ExtractionSnapshot? prior, CancellationToken ct, IReadOnlySet<Guid>? retainedQuestions = null)
    {
        var result = new List<ExtractionQuestionView>();
        var reusable = (prior?.Questions ?? []).Where(q => !q.ItemDeleted && Rules.Collected(q.Question))
            .SelectMany(q => q.Images).GroupBy(i => i.Region).ToDictionary(g => g.Key, g => g.First());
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
            var crops = new List<ExtractionCrop>();
            foreach (var region in draft.Regions)
            {
                if (reusable.TryGetValue(region, out var retained))
                {
                    crops.Add(retained);
                    continue;
                }
                var original = sources.Single(s => s.Id == region.SourceId);
                var created = await StoreCropAsync(jobId, requestKey, original, region, ct);
                crops.Add(created);
                reusable.Add(region, created);
            }
            var sameLayout = old is not null && old.Images.SequenceEqual(crops) &&
                Payload.HashJson(old.Question.Composition) == Payload.HashJson(draft.Composition);
            var primary = sameLayout ? old?.PrimaryImage : await ComposePrimaryAsync(jobId, requestKey, draft, crops, ct);
            result.Add(new(draft, old?.ItemId, old?.ItemDeleted ?? false, crops) { PrimaryImage = primary });
        }
        return new(result);
    }
}
