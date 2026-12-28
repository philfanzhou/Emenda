using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

// External services use the shared Oss bucket. Only opaque handles leave this private store.
internal sealed class ManagedLegacyImageStore : IDisposable
{
    public string? Identity { get; }
    private readonly IImageObjectStore? storage;

    public ManagedLegacyImageStore(IConfiguration configuration) : this(configuration,
        options => new S3OssService(options, ["mistakes/owned-legacy/", "emenda/mistake-images/"])) { }

    internal ManagedLegacyImageStore(IConfiguration configuration, Func<OssOptions,IImageObjectStore> open)
    {
        var bucket = configuration["Oss:LegacyImageBucket"];
        if (string.IsNullOrWhiteSpace(bucket)) return;
        var options = configuration.GetSection("Oss").Get<OssOptions>() ?? new();
        if (bucket == options.BucketName) throw new InvalidOperationException("Oss:LegacyImageBucket must be a separate private bucket.");
        options.BucketName = bucket;
        options.PublicBaseUrl = null;
        Identity = $"{OssEndpoint.Parse(options.InternalEndpoint).Origin}/{bucket}";
        storage = open(options);
    }

    internal sealed class Entry
    {
        public string Path { get; set; } = "";
        public string Store { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public string MediaType { get; set; } = "";
        public byte[]? Original { get; set; }
        public bool HasOriginal { get; set; }
        public int ItemCount { get; set; }
        public Guid Id => Guid.ParseExact(Path[ManagedLegacyImageSchema.Prefix.Length..], "N");
        public string? StudentKey { get; set; }
        public string? LayoutState { get; set; }
        public string TargetKey => $"emenda/mistake-images/{StudentKey}/{Id:N}/{Name}";
        public string Name => MediaType == "image/png" ? "original.png" : "original.jpg";
        public string PreviousKey => $"mistakes/owned-legacy/{Id:N}/{Name}";
        public string ObjectKey => LayoutState == null ? PreviousKey : TargetKey;
    }

    internal Task<bool> BucketAvailableAsync(CancellationToken ct) =>
        storage is null ? Task.FromResult(false) : storage.CheckConnectivityAsync().WaitAsync(ct);

    internal async Task<IResult> ReadAsync(MistakeDbContext db, string path, string size, CancellationToken ct)
    {
        var row = await db.Database.SqlQuery<Entry>($"""
            SELECT path AS "Path", store AS "Store", sha256 AS "Sha256", media_type AS "MediaType", (original IS NOT NULL) AS "HasOriginal",
                   item_count AS "ItemCount", student_key AS "StudentKey", layout_state AS "LayoutState"
            FROM managed_legacy_image WHERE path={path} AND item_count>0
            """).SingleOrDefaultAsync(ct);
        if (row is null) return Results.NotFound();
        if (row.Store != Identity || storage is null) return Results.StatusCode(503);
        var mime = size == ImageVariants.Full ? row.MediaType : ImageVariants.ContentType;
        if (row.HasOriginal)
        {
            // The staged original bytea is fetched only when this read needs its bytes.
            var staged = await db.Database.SqlQuery<byte[]>($"""
                SELECT original AS "Value" FROM managed_legacy_image
                WHERE path={path} AND item_count>0 AND original IS NOT NULL AND octet_length(original)<={MistakeImageEndpoints.MaxLegacyBytes}
                """).SingleOrDefaultAsync(ct) ?? throw new InvalidDataException("Managed legacy image exceeds its size budget.");
            return Results.File(size == ImageVariants.Full ? staged : (await ImageVariants.RenderAsync(staged, ct))[size], mime);
        }
        try
        {
            if (size == ImageVariants.Full)
            {
                // Forward the stored object directly instead of buffering it before the response.
                var stream = await storage.OpenReadAsync(row.ObjectKey, ct)
                    ?? throw new IOException("Managed legacy image object is missing.");
                return Results.File(stream, mime);
            }
            return Results.File(await ReadVariantAsync(storage, row, size, ct), mime);
        }
        catch (Exception error) when (error is Minio.Exceptions.MinioException or HttpRequestException or IOException)
        {
            if (row.LayoutState == null && await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM managed_legacy_image
                WHERE path={path} AND store={Identity} AND item_count>0 AND layout_state IS NOT NULL
                """).AnyAsync(ct))
                return await ReadAsync(db, path, size, ct);
            return Results.Json(new { success = false, errorKind = "image_unavailable" }, statusCode: 503);
        }
    }

    internal static async Task<byte[]> ReadVariantAsync(IOssService storage, Entry row, string size, CancellationToken ct)
    {
        if (await ImageVariants.TryReadAsync(storage, row.ObjectKey, size, ct) is { } cached) return cached;
        await using var original = await storage.OpenReadAsync(row.ObjectKey, ct)
            ?? throw new IOException("Invalid private image length.");
        var bytes = await ImageBytes.ReadAsync(original, MistakeImageEndpoints.MaxLegacyBytes, ct)
            ?? throw new IOException("Invalid private image length.");
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.Sha256)
            throw new InvalidDataException("Managed legacy image digest mismatch.");
        // A reader can outlive the last reference. Only the locked worker writes object versions.
        return (await ImageVariants.RenderAsync(bytes, ct))[size];
    }

    internal async Task<bool> RunOnceAsync(MistakeDbContext db, CancellationToken ct)
    {
        if (storage is null) return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.Database.SqlQuery<Entry>($"""
            SELECT path AS "Path", store AS "Store", sha256 AS "Sha256", media_type AS "MediaType", original AS "Original", (original IS NOT NULL) AS "HasOriginal", item_count AS "ItemCount", student_key AS "StudentKey", layout_state AS "LayoutState"
            FROM managed_legacy_image WHERE store={Identity} AND next_attempt<=clock_timestamp()
            ORDER BY next_attempt, path LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        if (batch.Count == 0) return false;
        var row = batch[0];
        try
        {
            if (row.ItemCount < 0)
            {
                if ((row.StudentKey != null && !await storage.PurgeImageFamilyAsync(row.TargetKey)) ||
                    !await storage.PurgeImageFamilyAsync(row.PreviousKey))
                    throw new IOException("Failed to purge private image versions.");
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM managed_legacy_image WHERE path={row.Path}", ct);
            }
            else if (row.LayoutState == "published")
            {
                if (!await storage.PurgeImageFamilyAsync(row.PreviousKey))
                    throw new IOException("Private image relocation cleanup will retry.");
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE managed_legacy_image SET layout_state='current',next_attempt=NULL WHERE path={row.Path}", ct);
            }
            else
            {
                if (row.StudentKey == null) throw new InvalidDataException("Missing private image owner.");
                var original = row.Original;
                if (original == null)
                {
                    await using var old = await storage.OpenReadAsync(row.ObjectKey, ct)
                        ?? throw new IOException("Invalid private image length.");
                    original = await ImageBytes.ReadAsync(old, MistakeImageEndpoints.MaxLegacyBytes, ct)
                        ?? throw new IOException("Invalid private image length.");
                }
                if (Convert.ToHexStringLower(SHA256.HashData(original)) != row.Sha256)
                    throw new InvalidDataException("Private original checksum mismatch.");
                await ImageRelocationWorker.CopyVerifiedAsync(storage, row.TargetKey, original, row.MediaType, ct);
                foreach (var (size, bytes) in await ImageVariants.RenderAsync(original, ct))
                    await ImageRelocationWorker.CopyVerifiedAsync(storage, ImageVariants.PathFor(row.TargetKey,size), bytes, ImageVariants.ContentType, ct);
                var migrated = row.LayoutState == null;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE managed_legacy_image SET original=NULL,layout_state={(migrated ? "published" : "current")},
                        next_attempt=CASE WHEN {migrated} THEN clock_timestamp() ELSE NULL END WHERE path={row.Path}
                    """, ct);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE managed_legacy_image SET next_attempt=clock_timestamp()+interval '30 seconds' WHERE path={row.Path}", ct);
            await tx.CommitAsync(ct);
            throw;
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public void Dispose() => (storage as IDisposable)?.Dispose();
}

internal sealed class ManagedLegacyImageWorker(IServiceScopeFactory scopes, ManagedLegacyImageStore store,
    ILogger<ManagedLegacyImageWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (store.Identity is null) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (await store.RunOnceAsync(scope.ServiceProvider.GetRequiredService<MistakeDbContext>(), ct)) continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Managed legacy image storage will retry after {ErrorType}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
    }
}
