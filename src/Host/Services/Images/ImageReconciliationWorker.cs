using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal sealed class ImageReconciliationWorker(IServiceScopeFactory scopes, IConfiguration config,
    ILogger<ImageReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        const string setting = "Emenda:ImageReconciliation:Mode";
        var mode = config[setting] ?? "Audit";
        if (mode == "Off") return;
        if (mode is not ("Audit" or "Automatic"))
        {
            logger.LogWarning("Invalid image reconciliation mode. Automatic cleanup is disabled");
            mode = "Audit";
        }
        // Run outside startup and readiness. A restart never bypasses the database observation window.
        await Task.Delay(TimeSpan.FromMinutes(2), ct);
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetRequiredService<IOssService>() is not LayoutObjectStore ||
                    scope.ServiceProvider.GetRequiredService<IImageObjectStore>() is not IExtractionInventory files) return;
                var db = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                await new ExtractionReconciler(db, files, logger).RunAsync(mode == "Automatic", timeout.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Image reconciliation incomplete ({ErrorType}); retry on next scan", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

internal sealed partial class ExtractionReconciler(MistakeDbContext db, IExtractionInventory files, ILogger log)
{
    internal static readonly TimeSpan Observation = TimeSpan.FromDays(7);
    private const int MaxFiles = 40;
    private const int ReconciliationChunkSize = 500;
    private const long MaxImageBytes = 12 * 1024 * 1024;
    private const long MaxPassBytes = 32 * 1024 * 1024;
    private const string Physical = "emenda/analysis-jobs/";
    private static readonly long ScanLock = Payload.LockKey("emenda:extraction-image-inventory");

    // Only service-generated names can be removed. Report unknown filenames in a job directory for review.
    internal static (Guid Job, bool Recognized)? Identify(string key)
    {
        if (key.Length > 512 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '.' or '-' or '_')) ||
            key.Contains("..", StringComparison.Ordinal) || key.Contains("//", StringComparison.Ordinal)) return null;
        var logical = key.StartsWith(Physical, StringComparison.Ordinal)
            ? ImageLayout.Jobs + key[Physical.Length..] : key;
        if (!logical.StartsWith(ImageLayout.Jobs, StringComparison.Ordinal)) return null;
        var parts = logical.Split('/');
        if (parts.Length < 5 || !Guid.TryParseExact(parts[2], "N", out var job) ||
            job == Guid.Empty || job.ToString("N") != parts[2]) return null;
        ImageLayout.Variant(logical, out var parents, out _);
        return (job, parents.Any(p => ExtractionService.IsJobObjectPath(job, p)));
    }

    internal async Task<int> RunAsync(bool automatic, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({ScanLock}) AS \"Value\"").SingleAsync(ct))
                return 0;
            try { return await ScanAsync(automatic, ct); }
            finally { await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({ScanLock})", CancellationToken.None); }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private sealed record ObservationRow(Guid Id, string Path, string ETag, long Length, DateTimeOffset Modified,
        DateTimeOffset FirstSeen, string Status, bool Saved);

    private sealed record Receipt(Guid Job, DateTimeOffset Deleted);

    private sealed record InsertRow(Guid Id, Guid Job, string Path, string ETag, long Length,
        DateTimeOffset Modified, DateTimeOffset FirstSeen, string Status);

    private async Task<int> ScanAsync(bool automatic, CancellationToken ct)
    {
        var listed = await files.ListAsync(ct);
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var previous = await db.Database.SqlQuery<ObservationRow>($"""
            SELECT id AS "Id", path AS "Path", etag AS "ETag", length AS "Length", modified AS "Modified",
                first_seen AS "FirstSeen", status AS "Status", backup IS NOT NULL AS "Saved"
            FROM image_reconciliation WHERE scope={files.Scope} AND status IN ('review','waiting')
            """).ToDictionaryAsync(r => r.Path, ct);
        var protectedJobs = await ReferencedAsync(ct);
        var deleted = await db.Database.SqlQueryRaw<Receipt>("""
            SELECT job_id AS "Job", deleted_at AS "Deleted" FROM extraction_deletion WHERE retained_confirmed=0
            """).ToDictionaryAsync(d => d.Job, ct);

        var review = 0;
        var waiting = 0;
        var removed = 0;
        var attempts = 0;
        long budget = MaxPassBytes;
        var due = new List<(ObservationRow Row, ExtractionFile File, Guid Job)>();
        foreach (var chunk in listed.Chunk(ReconciliationChunkSize))
        {
            var forgets = new List<ObservationRow>();
            var inserts = new List<InsertRow>();
            var touches = new List<Guid>();
            foreach (var file in chunk)
            {
                ct.ThrowIfCancellationRequested();
                if (Identify(file.Key) is not { } owner || protectedJobs.Contains(owner.Job)) continue;
                var eligible = owner.Recognized && deleted.TryGetValue(owner.Job, out var receipt) &&
                    file.Modified <= receipt.Deleted &&
                    file.Length is > 0 and <= MaxImageBytes && file.Modified <= now;
                var status = eligible ? "waiting" : "review";
                if (eligible) waiting++; else review++;
                if (!previous.Remove(file.Key, out var row) || row.Status != status || row.ETag != file.ETag ||
                    row.Modified != file.Modified || row.Length != file.Length)
                {
                    if (row != null) forgets.Add(row);
                    inserts.Add(new(Guid.NewGuid(), owner.Job, file.Key, file.ETag, file.Length, file.Modified, now, status));
                    continue;
                }
                touches.Add(row.Id);
                if (automatic && eligible && now - row.FirstSeen >= Observation && now - file.Modified >= Observation)
                    due.Add((row, file, owner.Job));
            }
            await ApplyChunkAsync(forgets, inserts, touches, now, ct);
        }
        foreach (var stale in previous.Values.Chunk(ReconciliationChunkSize)) await ForgetAsync(stale, ct);

        foreach (var (row, file, job) in due.OrderBy(d => d.Row.FirstSeen))
        {
            if (attempts >= MaxFiles) break;
            if (budget < file.Length) continue;
            attempts++;
            budget -= file.Length;
            try
            {
                if (await RetireAsync(row, file, job, ct)) removed++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Deferred extraction image candidate {Id} ({ErrorType})", row.Id, ex.GetType().Name);
            }
        }
        log.LogInformation("Image inventory: {Listed} listed, {Review} need review, {Waiting} tracked, {Removed} removed",
            listed.Count, review, waiting, removed);
        return removed;
    }

    private async Task ApplyChunkAsync(List<ObservationRow> forgets, List<InsertRow> inserts, List<Guid> touches,
        DateTimeOffset now, CancellationToken ct)
    {
        await ForgetAsync(forgets, ct);
        if (inserts.Count != 0)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO image_reconciliation(id,scope,path,job_id,etag,length,modified,first_seen,last_seen,status)
                SELECT x.id,{files.Scope},x.path,x.job_id,x.etag,x.length,x.modified,x.first_seen,x.first_seen,x.status
                FROM unnest({inserts.Select(r => r.Id).ToArray()}::uuid[],
                            {inserts.Select(r => r.Job).ToArray()}::uuid[],
                            {inserts.Select(r => r.Path).ToArray()}::text[],
                            {inserts.Select(r => r.ETag).ToArray()}::text[],
                            {inserts.Select(r => r.Length).ToArray()}::bigint[],
                            {inserts.Select(r => r.Modified).ToArray()}::timestamptz[],
                            {inserts.Select(r => r.FirstSeen).ToArray()}::timestamptz[],
                            {inserts.Select(r => r.Status).ToArray()}::text[])
                    AS x(id,job_id,path,etag,length,modified,first_seen,status)
                """, ct);
        if (touches.Count != 0)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE image_reconciliation r SET last_seen={now}
                FROM unnest({touches.ToArray()}::uuid[]) AS x(id)
                WHERE r.id=x.id
                """, ct);
    }

    private async Task ForgetAsync(IReadOnlyCollection<ObservationRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var saved = rows.Where(r => r.Saved).Select(r => r.Id).ToArray();
        var unsaved = rows.Where(r => !r.Saved).Select(r => r.Id).ToArray();
        if (saved.Length != 0)
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE image_reconciliation SET status='preserved' WHERE id=ANY({saved})", ct);
        if (unsaved.Length != 0)
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM image_reconciliation WHERE id=ANY({unsaved}) AND backup IS NULL", ct);
    }
}
