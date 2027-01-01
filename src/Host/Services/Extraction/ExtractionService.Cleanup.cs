using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>Emenda: the jobs one cleanup pass claims.</summary>
    private const int CleanupJobBatchSize = 20;

    /// <summary>Emenda: the storage objects one job cleanup claims.</summary>
    private const int CleanupObjectBatchSize = 100;

    /// <summary>Emenda: the minutes a deferred cleanup entry waits before its next attempt.</summary>
    private const int CleanupRetryDelayMinutes = 1;

    /// <summary>Emenda: the most attempts a cleanup entry records before its delay stops growing.</summary>
    private const int MaxCleanupAttempts = 20;

    /// <summary>Emenda: the longest delay a failing cleanup entry waits before its next attempt, in seconds.</summary>
    private const int MaxCleanupRetryDelaySeconds = 3600;

    /// <summary>Emenda: the base of the exponential cleanup retry delay, in seconds.</summary>
    private const int CleanupRetryDelayBaseSeconds = 5;

    /// <summary>Emenda: the highest exponent the cleanup retry delay is scaled by.</summary>
    private const int MaxCleanupRetryDelayExponent = 9;

    private async Task<IAsyncDisposable> SerializeJobAsync(Guid id, CancellationToken ct)
    {
        var db = Open();
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            var key = Payload.LockKey("extraction-storage:" + id);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock({key})", ct);
            return new JobLock(db, key);
        }
        catch { await db.DisposeAsync(); throw; }
    }

    private sealed class JobLock(MistakeDbContext db, long key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({key})"); }
            finally { await db.DisposeAsync(); }
        }
    }

    private async Task TrackObjectAsync(Guid jobId, string path, CancellationToken ct, string? stagingStudent = null)
    {
        // Commit the cleanup intent before a PUT; an interrupted publisher cannot leave an untracked object.
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (stagingStudent != null)
            await Images.ImageLayout.RegisterCropForStudentAsync(db, stagingStudent, path, ct);
        else if (path.Contains("/versions/", StringComparison.Ordinal))
            await Images.ImageLayout.RegisterCropAsync(db, jobId, path, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO extraction_object(path,job_id,pending,legacy,attempts,next_attempt) VALUES ({path},{jobId},true,false,0,clock_timestamp()) ON CONFLICT(path) DO NOTHING", ct);
        await tx.CommitAsync(ct);
    }

    public async Task RunCleanupAsync(CancellationToken ct = default)
    {
        await using var db = Open();
        var now = await NowAsync(db, ct);
        var jobs = await db.ExtractionObjects.Where(o => o.NextAttempt <= now && !o.Legacy)
            .GroupBy(o => o.JobId).OrderBy(g => g.Min(o => o.NextAttempt)).Select(g => g.Key).Take(CleanupJobBatchSize).ToListAsync(ct);
        foreach (var id in jobs) await CollectJobAsync(id, ct);
    }

    private static IEnumerable<string> StorageFamily(string path) => StudentOriginalReference.From(path) is not null || AnalysisPreview.IsObjectPath(path)
        ? [path] : ThumbnailHelper.GetAllThumbnailPaths(path).Prepend(path);

    private static Task<List<string>> RetainedReferencesAsync(MistakeDbContext db, string[] paths, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT r->>'sourceImagePath' AS "Value" FROM mistake_item_images m, jsonb_array_elements(m.source_regions) r
                WHERE r->>'sourceImagePath'=ANY({paths})
            """).ToListAsync(ct);

    private static string JobStoragePrefix(Guid id) => $"mistakes/extractions/{id:N}/";

    private static Task<List<string>> WithdrawalPathsAsync(MistakeDbContext db, Guid jobId, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT DISTINCT image->>'path' AS "Value" FROM extraction_revision_images r,
                jsonb_array_elements((r.withdrawal_json->'images') ||
                    CASE WHEN jsonb_typeof(r.withdrawal_json->'primaryImage') = 'object'
                         THEN jsonb_build_array(r.withdrawal_json->'primaryImage') ELSE '[]'::jsonb END) image
            WHERE r.job_id={jobId} AND r.withdrawal_json IS NOT NULL
            """).ToListAsync(ct);

    private async Task CollectJobAsync(Guid id, CancellationToken ct, string[]? requestedPaths = null)
    {
        await using var jobLock = await SerializeJobAsync(id, ct);
        await using var db = Open();
        var job = await db.ExtractionJobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        var deleted = job is null && await db.ExtractionDeletions.AnyAsync(d => d.JobId == id, ct);
        // A transaction may have staged pictures and rolled back its first exam job. Only
        // the dedicated pending namespace is reclaimable without a job or deletion receipt.
        var abandoned = job is null && !deleted;
        if (deleted) await InventoryObjectsAsync(db, id, ct);
        var snapshot = job is null || job.Version == 0 ? new ExtractionSnapshot([]) : Payload.Read<ExtractionSnapshot>(
            (await db.ExtractionRevisions.AsNoTracking().SingleAsync(r => r.JobId == id && r.Version == job.Version, ct)).SnapshotJson);
        var itemIds = snapshot.Questions.Where(q => q.ItemId.HasValue).Select(q => q.ItemId!.Value).ToArray();
        var existing = await db.MistakeItems.AsNoTracking().Where(i => itemIds.Contains(i.Id)).Select(i => i.Id).ToListAsync(ct);
        if (job is not null && job.Status != "Archived" && snapshot.Questions.Any(q => q.HasImage() && q.ItemId.HasValue && !existing.Contains(q.ItemId.Value)))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(db, id.ToString(), ct);
            var pruned = new ExtractionSnapshot(snapshot.Questions.Select(q => q.ItemId.HasValue && !existing.Contains(q.ItemId.Value)
                ? q with { Images = [], PrimaryImage = null, ImageWarning = null, ItemDeleted = true } : q).ToList());
            await PublishRevisionAsync(db, job, pruned, snapshot, Guid.NewGuid(), "deleted_item_cleanup",
                "cleanup", "retire_deleted_item_crops", "cleanup", ct);
            await tx.CommitAsync(ct);
            snapshot = pruned;
        }
        var referenced = snapshot.Questions.SelectMany(q => q.StoredImagePaths())
            .Concat(job is null ? [] : SourceAndAnalysisPaths(job)).ToHashSet(StringComparer.Ordinal);
        if (job is not null) referenced.UnionWith(await WithdrawalPathsAsync(db, id, ct));
        var prefix = JobStoragePrefix(id);
        var now = await NowAsync(db, ct);
        var eligible = db.ExtractionObjects.Where(o => o.JobId == id && !o.Legacy);
        if (abandoned)
        {
            var staging = $"{prefix}versions/{StagingKey(id):N}/";
            eligible = eligible.Where(o => o.Pending && o.Path.StartsWith(staging));
        }
        var objects = requestedPaths is null
            ? await eligible.Where(o => o.NextAttempt <= now).OrderBy(o => o.NextAttempt).ThenBy(o => o.Path).Take(CleanupObjectBatchSize).ToListAsync(ct)
            : await eligible.Where(o => requestedPaths.Contains(o.Path)).ToListAsync(ct);
        var retiring = job is null ? [] : Sources(job).Select(s => s.UploadRotation?.PreviousPath).OfType<string>().ToHashSet();
        var unresolvedAttach = job is not null && Sources(job).Any(s => s.PendingTurn.HasValue && StudentOriginalReference.From(s.Path) is not null);
        if (job is not null && objects.Any(o => StudentOriginalReference.From(o.Path) is not null))
        {
            // Interrupted supplement uploads can have acquired the same hold before their response was saved.
            var stages = await db.ExtractionSupplements.AsNoTracking().Where(s => s.JobId == id && s.Status == "Staging")
                .Select(s => s.SourcesJson).ToListAsync(ct);
            foreach (var page in stages.SelectMany(json => Sources(job, json)))
            {
                if (StudentOriginalReference.From(page.Path) is not { } shared) continue;
                unresolvedAttach |= shared.Image == Guid.Empty;
                referenced.Add(page.Path);
            }
        }
        if (objects.Count == 0) return;
        // One reference scan covers every object in the batch. Object advisory locks are taken first
        // in path order so a concurrent writer cannot add a reference between the scan and the
        // pending checkpoint that fences the later storage delete.
        var families = objects.ToDictionary(o => o.Path, o => StorageFamily(o.Path).ToArray(), StringComparer.Ordinal);
        var candidatePaths = families.Values.SelectMany(p => p).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var lockPaths = objects.Select(o => o.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var retained = new HashSet<string>(StringComparer.Ordinal);
        var deletions = new List<ExtractionObjectEntity>();
        await using (var decision = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT pg_advisory_xact_lock(hashtextextended(p,0)) FROM unnest({lockPaths}::text[]) p
                """, ct);
            if (candidatePaths.Length != 0)
                retained.UnionWith(await RetainedReferencesAsync(db, candidatePaths, ct));
            // The database triggers fence new references against this final check and deletion.
            foreach (var entry in objects)
            {
                ct.ThrowIfCancellationRequested();
                if (unresolvedAttach && StudentOriginalReference.From(entry.Path) is not null)
                {
                    entry.Pending = true;
                    entry.NextAttempt = now.AddMinutes(CleanupRetryDelayMinutes);
                    continue;
                }
                if (referenced.Contains(entry.Path) || families[entry.Path].Any(retained.Contains))
                {
                    if (job?.Status != "Staging") entry.Pending = false;
                    entry.Attempts = 0;
                    entry.NextAttempt = entry.Pending ? now.AddMinutes(CleanupRetryDelayMinutes) : DateTimeOffset.MaxValue;
                    continue;
                }
                entry.Pending = true;
                deletions.Add(entry);
            }
            // Persist rejection of new references BEFORE an irreversible storage delete.
            // Cancellation or a failed final receipt can then leave only a retryable pending row.
            await db.SaveChangesAsync(ct);
            await decision.CommitAsync(ct);
        }
        foreach (var entry in deletions)
        {
            ct.ThrowIfCancellationRequested();
            var suffix = entry.Path.StartsWith(prefix, StringComparison.Ordinal) ? entry.Path[prefix.Length..] : "";
            var original = (deleted || retiring.Contains(entry.Path)) && suffix.StartsWith("originals/", StringComparison.Ordinal);
            // This is a queue of known object keys, never an instruction to purge an arbitrary prefix.
            var safe = IsJobObjectPath(id, entry.Path);
            var derived = suffix.StartsWith("versions/", StringComparison.Ordinal) || suffix.StartsWith("supplements/", StringComparison.Ordinal);
            var removed = false;
            try
            {
                if (StudentOriginalReference.From(entry.Path) is { } shared && shared.Job == id && shared.Image != Guid.Empty &&
                    (deleted || job?.StudentId == shared.Student))
                {
                    await SharedOriginals.ReleaseAsync(shared.Student, id, shared.Image, ct);
                    removed = true;
                }
                else if (safe && original) removed = await oss.DeleteExtractionOriginalAsync(entry.Path);
                else if ((safe && derived) || AnalysisPreview.IsObjectPath(id, entry.Path)) removed = await oss.DeleteDerivedAsync(entry.Path);
                else logger.LogWarning("Extraction cleanup refused an out-of-scope object for {JobId}", id);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { logger.LogWarning("Extraction cleanup failed {JobId} {ErrorType}", id, error.GetType().Name); }
            if (removed) db.ExtractionObjects.Remove(entry);
            else
            {
                entry.Attempts = Math.Min(entry.Attempts + 1, MaxCleanupAttempts);
                entry.NextAttempt = (await NowAsync(db, ct)).AddSeconds(Math.Min(MaxCleanupRetryDelaySeconds,
                    CleanupRetryDelayBaseSeconds * (1 << Math.Min(entry.Attempts, MaxCleanupRetryDelayExponent))));
            }
            await db.SaveChangesAsync(ct);
        }
    }
}
