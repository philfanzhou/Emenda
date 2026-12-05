using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    // These command receipts share the job-scoped key ledger with proposals and no-change revisions.
    private const string ReanalysisPrefix = "Reanalysis";
    private const string QueuedReanalysis = ReanalysisPrefix + "Queued";
    private const string RunningReanalysis = ReanalysisPrefix + "Running";
    private const string FailedReanalysis = ReanalysisPrefix + "Failed";
    private const string CompletedReanalysis = ReanalysisPrefix + "Succeeded";
    private sealed record QueuedInstruction(ExtractionAccess Access, ExtractionReanalysisRequest Request);

    private static async Task<string?> LatestReanalysisStatusAsync(MistakeDbContext db, Guid jobId, CancellationToken ct)
    {
        var status = await db.ExtractionProposals.AsNoTracking()
            .Where(p => p.JobId == jobId && p.Status.StartsWith(ReanalysisPrefix))
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Select(p => p.Status).FirstOrDefaultAsync(ct);
        return status?[ReanalysisPrefix.Length..];
    }

    public async Task<ExtractionReanalysisAdmission> QueueReanalysisAsync(ExtractionAccess access, Guid id,
        ExtractionReanalysisRequest request, CancellationToken ct = default)
    {
        request = NormalizeReanalysis(request);
        var hash = Payload.HashJson(new { operation = "queue-reanalysis", request });
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, id.ToString(), ct);
        var job = await FindAsync(db, access, id, ct);
        var entries = db.ExtractionProposals.Where(p => p.JobId == id);
        var prior = await entries.SingleOrDefaultAsync(p => p.RequestKey == request.RequestKey, ct);
        if (prior is not null)
        {
            if (prior.PayloadHash != hash || !prior.Status.StartsWith(ReanalysisPrefix, StringComparison.Ordinal))
                throw new ExtractionException("request_payload_conflict", 409);
            return new(id, job.StudentId, request.RequestKey, prior.Status[ReanalysisPrefix.Length..]);
        }
        await EnsureKeyAvailableAsync(db, id, request.RequestKey, ct);
        if (!options.Value.Enabled) throw new ExtractionException("extraction_disabled", 503);
        if (job.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
        if (job.Status != "Succeeded" || await entries.AnyAsync(p => p.Status == QueuedReanalysis || p.Status == RunningReanalysis, ct))
            throw new ExtractionException("processing_in_progress", 409);
        if (Sources(job).Count == 0) throw new ExtractionException("sources_missing", 409);
        var now = await NowAsync(db, ct);
        // Give execution its own stable revision key. Recovery can replay a committed revision without running inference again.
        var operationId = Guid.NewGuid();
        db.ExtractionProposals.Add(new()
        {
            Id = operationId, JobId = id, RequestKey = request.RequestKey, ExpectedVersion = request.ExpectedVersion,
            PayloadHash = hash, Status = QueuedReanalysis, CreatedAt = now,
            RequestJson = Payload.Serialize(new QueuedInstruction(access, request with { RequestKey = operationId }))
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(id, job.StudentId, request.RequestKey, "Queued");
    }

    public async Task RunQueuedReanalysisAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) return;
        await using var db = Open();
        var pending = db.ExtractionProposals.Where(p => p.Status == QueuedReanalysis || p.Status == RunningReanalysis);
        var candidates = await pending.OrderBy(p => p.CreatedAt).Select(p => p.Id).Take(32).ToListAsync(ct);
        foreach (var id in candidates)
        {
            // Only this operation is locked during inference. PostgreSQL releases the lock on worker disconnect.
            await using var ownership = Open();
            await using var tx = await ownership.Database.BeginTransactionAsync(ct);
            var lockKey = Payload.LockKey($"reanalysis-worker:{id:N}");
            if (!await ownership.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({lockKey}) AS \"Value\"").SingleAsync(ct)) continue;
            var row = await pending.SingleOrDefaultAsync(p => p.Id == id, ct);
            if (row is null) continue;
            var work = Payload.Read<QueuedInstruction>(row.RequestJson!);
            row.Status = RunningReanalysis;
            row.Attempts++;
            await db.SaveChangesAsync(ct);
            try
            {
                await ReanalyzeAsync(work.Access, row.JobId, work.Request, ct);
                row.Status = CompletedReanalysis;
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                // A failure after publication (for example reclaiming an old crop) cannot undo a committed revision.
                var job = await db.ExtractionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == row.JobId, ct);
                if (job is null) return;
                var hash = Payload.HashJson(new { operation = "reanalyze", request = work.Request });
                var receipt = await ReanalysisReplayAsync(db, job, work.Request.RequestKey, hash, ct);
                row.Status = receipt is null ? FailedReanalysis : CompletedReanalysis;
                row.ErrorCode = receipt is null ? (error as ExtractionException)?.Code ?? "analysis_failed" : null;
                logger.LogWarning("Queued reanalysis {OperationId} ended with {ErrorType}", id, error.GetType().Name);
            }
            row.RequestJson = null;
            await db.SaveChangesAsync(ct);
            return;
        }
    }
}
