using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

// External services use the shared Oss bucket. Only opaque handles leave this private store.
internal sealed class ManagedLegacyImageStore : IDisposable
{
    public string? Identity { get; }
    private readonly S3OssService? storage;

    public ManagedLegacyImageStore(IConfiguration configuration)
    {
        var bucket = configuration["Oss:LegacyImageBucket"];
        if (string.IsNullOrWhiteSpace(bucket)) return;
        var options = configuration.GetSection("Oss").Get<OssOptions>() ?? new();
        if (bucket == options.BucketName) throw new InvalidOperationException("Oss:LegacyImageBucket must be a separate private bucket.");
        options.BucketName = bucket;
        options.PublicBaseUrl = null;
        Identity = $"{(options.InternalSecure ? "https" : "http")}://{options.InternalEndpoint}/{bucket}";
        storage = new S3OssService(options, ["mistakes/owned-legacy/"]);
    }

    internal sealed class Entry
    {
        public string Path { get; set; } = "";
        public string Store { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public string MediaType { get; set; } = "";
        public byte[]? Original { get; set; }
        public int ItemCount { get; set; }
        public Guid Id => Guid.ParseExact(Path[ManagedLegacyImageSchema.Prefix.Length..], "N");
        public string Folder => $"owned-legacy/{Id:N}";
        public string Name => MediaType == "image/png" ? "original.png" : "original.jpg";
        public string ObjectKey => $"mistakes/{Folder}/{Name}";
    }

    internal Task<bool> BucketAvailableAsync(CancellationToken ct) =>
        storage is null ? Task.FromResult(false) : storage.CheckConnectivityAsync().WaitAsync(ct);

    internal async Task<IResult> ReadAsync(MistakeDbContext db, string path, string size, CancellationToken ct)
    {
        var row = await db.Database.SqlQuery<Entry>($"""
            SELECT path AS "Path", store AS "Store", sha256 AS "Sha256", media_type AS "MediaType", original AS "Original", item_count AS "ItemCount"
            FROM managed_legacy_image WHERE path={path} AND item_count>0
            """).SingleOrDefaultAsync(ct);
        if (row is null) return Results.NotFound();
        if (row.Store != Identity || storage is null) return Results.StatusCode(503);
        var mime = size == ImageVariants.Full ? row.MediaType : ImageVariants.ContentType;
        if (row.Original is { } staged)
            return Results.File(size == ImageVariants.Full ? staged : ImageVariants.Render(staged)[size], mime);
        try
        {
            if (size == ImageVariants.Full) return Results.File(await storage.DownloadAsync(row.ObjectKey), mime);
            return Results.File(await ReadVariantAsync(storage, row, size, ct), mime);
        }
        catch (Exception error) when (error is Minio.Exceptions.MinioException or HttpRequestException or IOException)
        {
            return Results.Json(new { success = false, errorKind = "image_unavailable" }, statusCode: 503);
        }
    }

    internal static async Task<byte[]> ReadVariantAsync(IOssService storage, Entry row, string size, CancellationToken ct)
    {
        if (await ImageVariants.TryReadAsync(storage, row.ObjectKey, size, ct) is { } cached) return cached;
        await using var original = await storage.DownloadAsync(row.ObjectKey);
        using var buffer = new MemoryStream();
        await original.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.Sha256)
            throw new InvalidDataException("Managed legacy image digest mismatch.");
        // A reader can outlive the last reference. Only the locked worker writes object versions.
        return ImageVariants.Render(bytes)[size];
    }

    internal async Task<bool> RunOnceAsync(MistakeDbContext db, CancellationToken ct)
    {
        if (storage is null) return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.Database.SqlQuery<Entry>($"""
            SELECT path AS "Path", store AS "Store", sha256 AS "Sha256", media_type AS "MediaType", original AS "Original", item_count AS "ItemCount"
            FROM managed_legacy_image WHERE store={Identity} AND next_attempt<=clock_timestamp()
            ORDER BY next_attempt, path LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        if (batch.Count == 0) return false;
        var row = batch[0];
        try
        {
            if (row.ItemCount < 0)
            {
                if (!await storage.DeleteManagedLegacyImageAsync(row.Id, row.MediaType == "image/png"))
                    throw new IOException("Failed to purge private image versions.");
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM managed_legacy_image WHERE path={row.Path}", ct);
            }
            else
            {
                var original = row.Original ?? throw new InvalidDataException("Missing staged image.");
                await storage.UploadAsync(original, row.Name, row.MediaType, OssBucket.Mistakes, row.Folder);
                if (!(await ImageVariants.StoreAsync(storage, row.ObjectKey, original, ct)).Stored)
                    throw new IOException("The private original disappeared while storing display images.");
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE managed_legacy_image SET original=NULL,next_attempt=NULL WHERE path={row.Path}", ct);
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

    public void Dispose() => storage?.Dispose();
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
