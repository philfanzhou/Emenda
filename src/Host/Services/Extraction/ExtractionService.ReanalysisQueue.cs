using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    // These command receipts share the job-scoped key ledger with proposals and no-change revisions.
    private const string ReanalysisPrefix = "Reanalysis";
    private const string AdjustmentPrefix = "QuestionAdjustment";
    private const int ReanalysisBatchSize = 32;
    private const string QueuedStatus = "Queued";
    private const string RunningStatus = "Running";
    private const string SucceededStatus = "Succeeded";
    private const string FailedStatus = "Failed";
    private static IQueryable<ExtractionProposalEntity> ActiveCorrections(MistakeDbContext db) =>
        db.ExtractionProposals.Where(p => p.Status == ReanalysisPrefix + QueuedStatus || p.Status == ReanalysisPrefix + RunningStatus
            || p.Status == AdjustmentPrefix + QueuedStatus || p.Status == AdjustmentPrefix + RunningStatus);

    private sealed record QueuedInstruction(ExtractionAccess Access, ExtractionReanalysisRequest? Request,
        Guid? QuestionId = null, ExtractionAdjustmentRequest? Adjustment = null);

    private static async Task RequirePublishedPagesAsync(MistakeDbContext db, ExtractionJobEntity job, CancellationToken ct)
    {
        var pages = Sources(job);
        RequirePublishedSources(pages);

        // A previous release acknowledged supplements before closing a separate
        // orientation receipt. Only finish receipts for the exact published pages.
        var legacy = await db.ExtractionSupplements.AsNoTracking()
            .Where(s => s.JobId == job.Id && s.Status == QueuedStatus).ToListAsync(ct);
        if (legacy.Count == 0) return;
        foreach (var receipt in legacy)
        {
            var accepted = Sources(job, receipt.SourcesJson);
            RequirePublishedSources(accepted);
            if (accepted.Count == 0 || accepted.Any(s => !pages.Any(p =>
                p.Id == s.Id && p.Path == s.Path && p.ImageRevision == s.ImageRevision && p.Sha256 == s.Sha256 &&
                (p.OrientationChecked || p.UploadRotation != null))))
                throw new ExtractionException("processing_in_progress", 409);
        }
        var ids = legacy.Select(s => s.Id).ToArray();
        await db.ExtractionSupplements.Where(s => s.JobId == job.Id && ids.Contains(s.Id) && s.Status == QueuedStatus)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, "Completed"), ct);
    }

    private static async Task RequireIdleAsync(MistakeDbContext db, Guid jobId, CancellationToken ct, Guid? executing = null)
    {
        if (await ActiveCorrections(db).AnyAsync(p => p.JobId == jobId && p.Id != executing, ct))
            throw new ExtractionException("processing_in_progress", 409);
    }

    private static async Task<(string? Status, string? Scope)> LatestReanalysisStatusAsync(MistakeDbContext db, Guid jobId, CancellationToken ct)
    {
        var status = await db.ExtractionProposals.AsNoTracking()
            .Where(p => p.JobId == jobId && (p.Status.StartsWith(ReanalysisPrefix) || p.Status.StartsWith(AdjustmentPrefix)))
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Select(p => p.Status).FirstOrDefaultAsync(ct);
        if (status is null) return (null, null);
        return status.StartsWith(AdjustmentPrefix, StringComparison.Ordinal)
            ? (status[AdjustmentPrefix.Length..], "question") : (status[ReanalysisPrefix.Length..], "upload");
    }

    public async Task<ExtractionReanalysisAdmission> QueueReanalysisAsync(ExtractionAccess access, Guid id,
        ExtractionReanalysisRequest request, CancellationToken ct = default)
    {
        request = NormalizeReanalysis(request);
        var hash = Payload.HashJson(new { operation = "queue-reanalysis", request });
        var work = new QueuedInstruction(access, request);
        return await QueueCorrectionAsync(id, request.RequestKey, request.ExpectedVersion, hash, work, ct);
    }

    public async Task<ExtractionAdjustmentAdmission> QueueAdjustmentAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionAdjustmentRequest request, CancellationToken ct = default)
    {
        request = NormalizeAdjustment(questionId, request);
        var hash = Payload.HashJson(new { operation = "queue-adjust", questionId, request });
        var work = new QueuedInstruction(access, null, questionId, request);
        var receipt = await QueueCorrectionAsync(id, request.RequestKey, request.ExpectedVersion, hash, work, ct);
        return new(id, receipt.StudentId, questionId, request.ItemId, request.RequestKey, receipt.Status);
    }

    private async Task<ExtractionReanalysisAdmission> QueueCorrectionAsync(Guid id, Guid key, int version, string hash,
        QueuedInstruction work, CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, id.ToString(), ct);
        var job = await FindAsync(db, work.Access, id, ct);
        var prefix = work.QuestionId.HasValue ? AdjustmentPrefix : ReanalysisPrefix;
        var entries = db.ExtractionProposals.Where(p => p.JobId == id);
        var prior = await entries.SingleOrDefaultAsync(p => p.RequestKey == key, ct);
        if (prior is not null)
        {
            if (prior.PayloadHash != hash || !prior.Status.StartsWith(prefix, StringComparison.Ordinal))
                throw new ExtractionException("request_payload_conflict", 409);
            return new(id, job.StudentId, key, prior.Status[prefix.Length..]);
        }
        await EnsureKeyAvailableAsync(db, id, key, ct);
        if (!options.Value.IsConfigured) throw new ExtractionException("extraction_disabled", 503);
        if (job.Version != version) throw new ExtractionException("version_conflict", 409);
        await RequireIdleAsync(db, id, ct);
        if (job.Status != SucceededStatus)
            throw new ExtractionException("processing_in_progress", 409);
        if (Sources(job).Count == 0) throw new ExtractionException("sources_missing", 409);
        await RequirePublishedPagesAsync(db, job, ct);
        if (work.Adjustment is { } target)
        {
            var snapshot = await CurrentSnapshotAsync(db, job, ct);
            await RequireActiveItemAsync(db, job, snapshot, work.QuestionId!.Value, target.ItemId, ct);
        }
        var now = await NowAsync(db, ct);
        // Give execution its own stable revision key. Recovery can replay a committed revision without running inference again.
        var operationId = Guid.NewGuid();
        db.ExtractionProposals.Add(new()
        {
            Id = operationId, JobId = id, RequestKey = key, ExpectedVersion = version,
            PayloadHash = hash, Status = prefix + QueuedStatus, CreatedAt = now,
            RequestJson = Payload.Serialize(work.Request is { } whole
                ? work with { Request = whole with { RequestKey = operationId } }
                : work with { Adjustment = work.Adjustment! with { RequestKey = operationId } })
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(id, job.StudentId, key, QueuedStatus);
    }

    public async Task RunQueuedReanalysisAsync(CancellationToken ct)
    {
        if (!options.Value.IsConfigured) return;
        await using var db = Open();
        var pending = ActiveCorrections(db);
        var candidates = await pending.OrderBy(p => p.CreatedAt).Select(p => p.Id).Take(ReanalysisBatchSize).ToListAsync(ct);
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
            var prefix = work.QuestionId.HasValue ? AdjustmentPrefix : ReanalysisPrefix;
            row.Status = prefix + RunningStatus;
            row.Attempts++;
            await db.SaveChangesAsync(ct);
            try
            {
                if (work.Adjustment is { } adjustment)
                    await AdjustQuestionCoreAsync(work.Access, row.JobId, work.QuestionId!.Value, adjustment, id, ct);
                else
                    await ReanalyzeCoreAsync(work.Access, row.JobId, work.Request!, id, ct);
                row.Status = prefix + SucceededStatus;
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                // A failure after publication (for example reclaiming an old crop) cannot undo a committed revision.
                var job = await db.ExtractionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == row.JobId, ct);
                if (job is null) return;
                var hash = work.Adjustment is { } adjustment
                    ? Payload.HashJson(new { operation = "adjust", questionId = work.QuestionId, request = adjustment })
                    : Payload.HashJson(new { operation = "reanalyze", request = work.Request });
                var receipt = await ReanalysisReplayAsync(db, job, id, hash, ct);
                row.Status = prefix + (receipt is null ? FailedStatus : SucceededStatus);
                row.ErrorCode = receipt is null ? (error as ExtractionException)?.Code ?? "analysis_failed" : null;
                logger.LogWarning("Queued reanalysis {OperationId} ended with {ErrorType}", id, error.GetType().Name);
            }
            row.RequestJson = null;
            await db.SaveChangesAsync(ct);
            return;
        }
    }
}
