using System.Data.Common;
using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal sealed class ImageRelocationWorker(IServiceScopeFactory scopes, ILogger<ImageRelocationWorker> log) : BackgroundService
{
    /// <summary>Seconds the worker waits before looking for another relocation row.</summary>
    private const int PollDelaySeconds = 5;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (scope.ServiceProvider.GetRequiredService<IOssService>() is not LayoutObjectStore) return;
                var db = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
                if (await RunOnceAsync(db, scope.ServiceProvider.GetRequiredService<IImageObjectStore>(), log, ct)) continue;
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            { log.LogWarning("Image migration will retry after {ErrorType}", error.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(PollDelaySeconds), ct);
        }
    }

    internal static async Task<bool> RunOnceAsync(MistakeDbContext db, IImageObjectStore objects, ILogger log, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Database.SqlQueryRaw<ImageLocation>("""
            SELECT handle AS "Handle",target AS "Target",source AS "Source",digest AS "Digest",ready AS "Ready",retire AS "Retire"
            FROM image_location WHERE next_attempt<=clock_timestamp()
            ORDER BY next_attempt,handle LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        if (rows.Count == 0) return false;
        var row = rows[0];
        var cleanupOnly = row.Handle.StartsWith(FlatExamImages.CleanupPrefix, StringComparison.Ordinal);
        var source = row.Source ?? throw new InvalidDataException("Missing migration source.");
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({source},38))", ct);
            if (!row.Ready)
            {
                var original = await ReadBytesAsync(objects, source, ct);
                var digest = Convert.ToHexStringLower(SHA256.HashData(original));
                if (row.Digest != null && !digest.StartsWith(row.Digest, StringComparison.Ordinal)) throw new InvalidDataException("Source checksum mismatch.");
                var mime = ContentTypeFor(row.Target);
                await CopyVerifiedAsync(objects, row.Target, original, mime, ct);
                if (!AnalysisPreview.IsObjectPath(source))
                    foreach (var (size, bytes) in await ImageVariants.RenderAsync(original, ct))
                        await CopyVerifiedAsync(objects, ImageVariants.PathFor(row.Target, size), bytes, ImageVariants.ContentType, ct);
                // Publish only after every member was read back. Retirement runs after this transaction commits.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE image_location SET ready=true,digest={digest},
                        next_attempt=CASE WHEN retire THEN clock_timestamp() ELSE NULL END WHERE handle={row.Handle}
                    """, ct);
            }
            else if (await LayoutObjectStore.Locations(db).AnyAsync(l => !l.Ready && (l.Source == source ||
                (cleanupOnly && l.Target == row.Target)), ct))
                await DelayAsync(db, row.Handle, ct);
            else
            {
                if (!row.Retire || source == row.Target ||
                    !(source.StartsWith(ImageLayout.Worksheets, StringComparison.Ordinal) ||
                      source.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal) ||
                      source.StartsWith(ImageLayout.Pending, StringComparison.Ordinal) ||
                      (cleanupOnly && ImageLayout.FlatExamPage(source) == row.Target)))
                    throw new InvalidDataException("Unexpected retirement scope.");
                // Another exam/receipt may have adopted the same physical address while this row was pending.
                var stillOwned = await LayoutObjectStore.Locations(db).AnyAsync(l => l.Target == source, ct);
                if (!stillOwned && !await objects.PurgeImageFamilyAsync(source)) throw new IOException("Old image retirement failed.");
                if (cleanupOnly)
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM image_location WHERE handle={row.Handle}", ct);
                else await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE image_location SET source=NULL,next_attempt=NULL WHERE handle={row.Handle}
                    """, ct);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not DbException)
        {
            log.LogWarning("Image relocation deferred for {Target}: {ErrorType}", row.Target, error.GetType().Name);
            await DelayAsync(db, row.Handle, ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    private static string ContentTypeFor(string target) =>
        Path.GetExtension(target).ToLowerInvariant() switch
        { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };

    private static Task DelayAsync(MistakeDbContext db, string handle, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE image_location SET next_attempt=clock_timestamp()+interval '1 minute' WHERE handle={handle}
            """, ct);

    private static async Task<byte[]> ReadBytesAsync(IOssService objects, string key, CancellationToken ct)
    {
        await using var stream = await objects.DownloadAsync(key);
        return await ImageBytes.ReadAsync(stream, Array.MaxLength, ct)
            ?? throw new IOException("Invalid relocation image length.");
    }

    internal static async Task CopyVerifiedAsync(IOssService objects, string key, byte[] bytes, string mime, CancellationToken ct)
    {
        if (!await objects.ObjectExistsOrThrowAsync(key, ct))
            await LayoutObjectStore.PutAsync(objects, key, bytes, mime);
        if (!(await ReadBytesAsync(objects, key, ct)).AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Destination content differs from source.");
    }
}
