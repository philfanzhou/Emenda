using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

// Job manifests and historical API handles are immutable. Only this boundary translates them to bucket keys.
internal sealed class LayoutObjectStore(DbContextOptions<MistakeDbContext> options, IImageObjectStore objects) : IOssService, IImageVariantParent, IStreamingObjectReader, IOssPathResolver
{
    private const string MistakesPrefix = "mistakes/";
    private const string ExamPapersPrefix = "emenda/exam-papers/";
    private const string VersionsSegment = "/versions/";
    private const string SupplementsSegment = "/supplements/";

    internal static IQueryable<ImageLocation> Locations(MistakeDbContext db) => db.Database.SqlQueryRaw<ImageLocation>("""
        SELECT handle AS "Handle",target AS "Target",source AS "Source",digest AS "Digest",ready AS "Ready",retire AS "Retire"
        FROM image_location
        """);

    public async Task<string> GetVariantParentAsync(string handle, CancellationToken ct)
    {
        // Two historical images such as photo.jpg and photo.png have the same legacy thumbnail stem.
        // Resolve the exact parent before deriving its thumbnail name in the independent destination directory.
        if (!handle.StartsWith(MistakesPrefix, StringComparison.Ordinal) || handle.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal) ||
            handle.StartsWith(ImageLayout.Worksheets, StringComparison.Ordinal)) return handle;
        await using var db = new MistakeDbContext(options);
        return await Locations(db).Where(l => l.Handle == handle && l.Ready).Select(l => l.Target).SingleOrDefaultAsync(ct) ?? handle;
    }

    private async Task<string> ResolveAsync(string handle, bool write, CancellationToken ct = default) =>
        (await ResolveCoreAsync(handle, write, ct)).Key;

    private async Task<(string Key, bool Mapped)> ResolveCoreAsync(string handle, bool write, CancellationToken ct = default)
    {
        ImageLayout.Variant(handle, out var parents, out var size);
        if (handle.StartsWith(ExamPapersPrefix, StringComparison.Ordinal))
            parents = parents.Select(ImageLayout.FlatExamPage).ToArray();
        await using var db = new MistakeDbContext(options);
        var row = await Locations(db).Where(l => parents.Contains(l.Handle)).OrderBy(l => l.Handle).FirstOrDefaultAsync(ct);
        if (row == null)
        {
            var current = await ImageFiles.ResolveAsync(db, handle, ct);
            return current == null ? (ImageLayout.DefaultKey(handle), false) : (current, true);
        }
        var parent = write || row.Ready ? row.Target : row.Source!;
        return (size == null ? parent : ImageVariants.PathFor(parent, size), true);
    }

    // A reader can resolve the old address just before the verified cutover retires it.
    private async Task<T> ReadAsync<T>(string handle, Func<string, Task<T>> read)
    {
        var (path, mapped) = await ResolveCoreAsync(handle, false);
        try { return await read(path); }
        catch (Exception) when (mapped)
        {
            var (current, _) = await ResolveCoreAsync(handle, false);
            if (current == path) throw;
            return await read(current);
        }
    }

    internal static Task<string> PutAsync(IOssService store, string path, byte[] bytes, string mime)
    {
        var split = path.LastIndexOf('/');
        var root = path.IndexOf('/');
        var bucket = path[..root] switch
        {
            "emenda" => OssBucket.Emenda,
            "mistakes" => OssBucket.Mistakes,
            _ => throw new InvalidDataException("Unexpected image storage prefix.")
        };
        return store.UploadAsync(bytes, path[(split + 1)..], mime, bucket, path[(root + 1)..split]);
    }

    public async Task<string> UploadAsync(byte[] data, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null)
    {
        if (bucket is not (OssBucket.Mistakes or OssBucket.Emenda) || string.IsNullOrEmpty(folder))
            throw new InvalidDataException("Image uploads require a named parent directory.");
        var handle = $"{(bucket == OssBucket.Emenda ? "emenda" : "mistakes")}/{folder}/{fileName}";
        var key = await ResolveAsync(handle, true);
        if (key == handle && handle.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal) && handle.Contains(VersionsSegment, StringComparison.Ordinal))
            throw new InvalidDataException("A crop write requires its registered student and image address.");
        // A staging job or old worksheet receipt may point to a missing original. A replay of the
        // same verified bytes can resume every pending copy without recreating the old address.
        if (!ThumbnailHelper.IsThumbnailPath(handle) && (handle.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal) ||
            handle.StartsWith(ImageLayout.Worksheets, StringComparison.Ordinal)))
        {
            await using var db = new MistakeDbContext(options);
            var pending = await Locations(db).Where(l => l.Handle == handle && !l.Ready).SingleOrDefaultAsync();
            if (pending?.Source is string source && source != key && !await objects.ObjectExistsOrThrowAsync(source, default))
            {
                var digest = Extraction.Payload.HashBytes(data);
                if (pending.Digest != null && !digest.StartsWith(pending.Digest, StringComparison.Ordinal))
                    throw new InvalidDataException("Replayed image differs from its receipt.");
                await ImageRelocationWorker.CopyVerifiedAsync(objects, key, data, contentType, default);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE image_location SET source={key},retire=false,next_attempt=clock_timestamp()
                    WHERE source={source} AND NOT ready AND (digest IS NULL OR starts_with({digest},digest))
                    """);
                return handle;
            }
        }
        if (await PutAsync(objects, key, data, contentType) != key) throw new IOException("Image address mismatch.");
        await ImageFiles.RecordAsync(options, handle, key, data, contentType, default);
        return handle;
    }

    public Task<Stream> DownloadAsync(string path) => ReadAsync(path, objects.DownloadAsync);

    // Opens a live object stream for HTTP forwarding without buffering the whole object first.
    public async Task<Stream?> OpenReadAsync(string handle, CancellationToken ct = default)
    {
        var (key, mapped) = await ResolveCoreAsync(handle, false, ct);
        var stream = await objects.OpenReadAsync(key, ct);
        if (stream != null || !mapped) return stream;
        var (current, _) = await ResolveCoreAsync(handle, false, ct);
        return current != key ? await objects.OpenReadAsync(current, ct) : null;
    }

    public Task<string> ResolveReadKeyAsync(string handle, CancellationToken ct = default) => ResolveAsync(handle, false, ct);
    public Task<string> ResolveWriteKeyAsync(string handle, CancellationToken ct = default) => ResolveAsync(handle, true, ct);
    public Task<Stream?> OpenReadResolvedAsync(string key, CancellationToken ct = default) => objects.OpenReadAsync(key, ct);
    public Task<bool> ObjectExistsResolvedAsync(string key, CancellationToken ct = default) => objects.ObjectExistsOrThrowAsync(key, ct);
    public Task<string> GetPresignedUrlResolvedAsync(string key, int expirySeconds = 3600) => objects.GetPresignedUrlAsync(key, expirySeconds);

    public async Task<string> UploadResolvedAsync(byte[] data, string key, string contentType, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // An unresolved crop key must not bypass its registered student and image address.
        if (key.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal) && key.Contains(VersionsSegment, StringComparison.Ordinal))
            throw new InvalidDataException("A crop write requires its registered student and image address.");
        var actual = await PutAsync(objects, key, data, contentType);
        if (actual != key) throw new IOException("Image address mismatch.");
        await ImageFiles.RecordAsync(options, key, key, data, contentType, ct);
        return actual;
    }

    public Task<long?> GetObjectSizeAsync(string path, CancellationToken ct) =>
        ReadAsync<long?>(path, key => objects is IStreamingObjectReader reader
            ? reader.GetObjectSizeAsync(key, ct)
            : Task.FromResult<long?>(null));
    public Task ReadAsync(string path, Func<Stream, CancellationToken, Task> consume, CancellationToken ct) =>
        ReadAsync<object?>(path, async key =>
        {
            if (objects is IStreamingObjectReader reader) await reader.ReadAsync(key, consume, ct);
            else await ObjectReader.ReadObjectAsync(objects, key, consume, ct);
            return null;
        });
    public async Task<bool> ObjectExistsAsync(string path)
    {
        try { return await ObjectExistsOrThrowAsync(path, default); }
        catch { return false; }
    }
    public async Task<bool> ObjectExistsOrThrowAsync(string path, CancellationToken ct)
    {
        var (key, mapped) = await ResolveCoreAsync(path, false, ct);
        if (await objects.ObjectExistsOrThrowAsync(key, ct)) return true;
        if (!mapped) return false;
        var (current, _) = await ResolveCoreAsync(path, false, ct);
        return current != key && await objects.ObjectExistsOrThrowAsync(current, ct);
    }

    public Task<bool> DeleteAsync(string path) => DeleteAsync(path, CancellationToken.None);
    public async Task<bool> DeleteAsync(string path, CancellationToken ct) =>
        await objects.DeleteAsync(await ResolveAsync(path, true, ct), ct);
    public Task<bool> DeleteIfExistsAsync(string path) => DeleteAsync(path);
    public Task<string> GetPresignedUrlAsync(string path, int expirySeconds = 3600) =>
        ReadAsync(path, key => objects.GetPresignedUrlAsync(key, expirySeconds));
    public Task<bool> CheckConnectivityAsync() => objects.CheckConnectivityAsync();

    public Task<bool> DeleteDerivedAsync(string path) =>
        (path.Contains(VersionsSegment, StringComparison.Ordinal) || path.Contains(SupplementsSegment, StringComparison.Ordinal) || AnalysisPreview.IsObjectPath(path))
            ? DeleteJobImageAsync(path) : Task.FromResult(false);
    public Task<bool> DeleteExtractionOriginalAsync(string path) =>
        path.Split('/') is ["mistakes", "extractions", var job, "originals", var file] &&
        Guid.TryParseExact(job, "N", out _) && Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) &&
        Path.GetExtension(file) is ".png" or ".jpg" ? DeleteJobImageAsync(path) : Task.FromResult(false);

    private async Task<bool> DeleteJobImageAsync(string path)
    {
        if (!path.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal)) return false;
        await using var db = new MistakeDbContext(options);
        await using var tx = await db.Database.BeginTransactionAsync();
        if (ImageLayout.Variant(path, out _, out _))
        {
            var variant = await ResolveAsync(path, true);
            return await objects.PurgeImageFamilyAsync(variant) && await objects.PurgeImageFamilyAsync(path);
        }
        var row = await db.Database.SqlQuery<ImageLocation>($"""
            SELECT handle AS "Handle",target AS "Target",source AS "Source",digest AS "Digest",ready AS "Ready",retire AS "Retire"
            FROM image_location WHERE handle={path} FOR UPDATE
            """).ToListAsync();
        var target = row.Count == 1 ? row[0].Target :
            path.Contains(VersionsSegment, StringComparison.Ordinal) ? path : ImageLayout.DefaultKey(path);
        // Use the same page locks as exam admission. A save that adopts this source must commit its
        // new references before the final check, even if it simultaneously changes the receipt's target.
        var receipts = await Locations(db).Where(l => l.Target == target && l.Handle.StartsWith(ImageLayout.Worksheets))
            .Select(l => l.Handle).OrderBy(h => h).ToListAsync();
        foreach (var receipt in receipts)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({Extraction.Payload.LockKey(receipt)})");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({target},38))");
        if (await Locations(db).AnyAsync(l => !l.Ready && l.Handle != path && (l.Source == target || l.Source == path || l.Target == target)))
            return false;
        // Pre-archive upload receipts remain reusable after deleting or rotating a task's private original.
        var detached = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE image_location SET target=replace(handle,'mistakes/worksheets/','emenda/pending-pages/'),
                source={target},ready=false,retire=false,next_attempt=clock_timestamp()
            WHERE target={target} AND starts_with(handle,'mistakes/worksheets/')
            """);
        if (detached != 0)
        {
            await tx.CommitAsync();
            return false;
        }
        if (!await objects.PurgeImageFamilyAsync(target) || !await objects.PurgeImageFamilyAsync(path)) return false;
        // Keep the address of a retired crop for in-flight thumbnail writers finishing their parent check.
        if (path.Contains(VersionsSegment, StringComparison.Ordinal))
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE image_location SET ready=true,source=NULL,next_attempt=NULL WHERE handle={path}");
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM image_location WHERE handle={path}");
        await tx.CommitAsync();
        return true;
    }

    public async Task<List<OssObjectInfo>> ListExtractionObjectsAsync(Guid jobId)
    {
        var result = await objects.ListExtractionObjectsAsync(jobId);
        var prefix = $"emenda/analysis-jobs/{jobId:N}/";
        foreach (var item in await objects.ListAnalysisObjectsAsync(jobId))
        {
            var suffix = item.ObjectPath[prefix.Length..];
            var parts = suffix.Split('/');
            if (parts is ["supplements", var addition, var file]) suffix = $"supplements/{addition}/originals/{file}";
            result.Add(new() { ObjectPath = $"{ImageLayout.Jobs}{jobId:N}/{suffix}", Size = item.Size, LastModified = item.LastModified });
        }
        // Detached crops keep their logical inventory entries. Listing the exact family also finds old
        // versions hidden by delete markers, which an ordinary object-exists probe would miss.
        await using var db = new MistakeDbContext(options);
        var cropPrefix = $"{ImageLayout.Jobs}{jobId:N}{VersionsSegment}";
        var crops = await (from file in db.ExtractionObjects
                           join location in Locations(db) on file.Path equals location.Handle
                           where file.JobId == jobId && file.Path.StartsWith(cropPrefix) && location.Target.StartsWith("emenda/mistake-images/")
                           select new { location.Handle, location.Target }).ToListAsync();
        foreach (var crop in crops)
        {
            var family = ThumbnailHelper.GetAllThumbnailPaths(crop.Target).Prepend(crop.Target)
                .Zip(ThumbnailHelper.GetAllThumbnailPaths(crop.Handle).Prepend(crop.Handle))
                .ToDictionary(pair => pair.First, pair => pair.Second);
            foreach (var item in await objects.ListMistakeImageAsync(crop.Target))
                if (family.TryGetValue(item.ObjectPath, out var handle))
                    result.Add(new() { ObjectPath = handle, Size = item.Size, LastModified = item.LastModified });
        }
        return result.DistinctBy(item => item.ObjectPath).ToList();
    }
}
