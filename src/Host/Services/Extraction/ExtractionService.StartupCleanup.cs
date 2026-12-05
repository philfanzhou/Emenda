using Emenda.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal sealed record StartupJob(Guid Id, int Version);

    internal async Task<List<StartupJob>> FindStartupCleanupJobsAsync(CancellationToken ct)
    {
        await using var db = Open();
        // Freeze the list before consuming new uploads. Load only keys, not snapshots or image manifests.
        return await db.ExtractionJobs.Where(j => j.Status == "Succeeded" && j.Version > 0 &&
                !db.ExtractionQuestions.Any(q => q.JobId == j.Id && q.Active &&
                    db.MistakeItems.Any(i => i.Id == q.ItemId && i.ReviewStatus == (int)ReviewStatus.PendingReview)))
            .OrderBy(j => j.Id).Select(j => new StartupJob(j.Id, j.Version)).ToListAsync(ct);
    }

    internal async Task<List<StartupJob>> CleanStartupJobsAsync(List<StartupJob> candidates, CancellationToken ct)
    {
        var retry = new List<StartupJob>();
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var storage = await SerializeJobAsync(candidate.Id, ct);
                await using var db = Open();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var job = await db.ExtractionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == candidate.Id
                    && j.Status == "Succeeded" && j.Version == candidate.Version, ct);
                if (job is null) continue;
                await LockForDeletionAsync(db, job, ct);
                await DeleteJobRowsAsync(db, job, ct, requireCompletedReviews: true);
                await tx.CommitAsync(ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Startup cleanup deferred for {JobId}: {ErrorType}", candidate.Id, error.GetType().Name);
                retry.Add(candidate);
            }
        }
        return retry;
    }
}
