using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>The seconds a running extraction job's lease is granted for.</summary>
    private const int JobLeaseSeconds = 90;

    /// <summary>The seconds between lease renewal ticks while an extraction job runs.</summary>
    private const int LeaseHeartbeatSeconds = 20;

    /// <summary>The seconds the worker waits before retrying one timed-out layout detection.</summary>
    private const int LayoutRetryDelaySeconds = 2;

    /// <summary>The longest model name an analysis provider may report.</summary>
    private const int MaxModelNameLength = 128;

    private sealed record JobLease(Guid Id, Guid Owner, long Fence);
    private sealed record AcceptedLayout(Guid SourceId, LayoutDetectionResult Result);

    public async Task RunQueuedAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.IsConfigured) return;
        JobLease lease;
        await using (var db = Open())
        await using (var tx = await db.Database.BeginTransactionAsync(stoppingToken))
        {
            var now = await NowAsync(db, stoppingToken);
            var candidate = await db.ExtractionJobs.Where(j => j.Status == "Queued" ||
                j.Status == "Running" && j.LeaseUntil < now).OrderBy(j => j.CreatedAt).FirstOrDefaultAsync(stoppingToken);
            if (candidate is null) return;
            await LockAsync(db, candidate.Id.ToString(), stoppingToken);
            await db.Entry(candidate).ReloadAsync(stoppingToken);
            if (db.Entry(candidate).State == EntityState.Detached) return;
            now = await NowAsync(db, stoppingToken);
            if (candidate.Status != "Queued" && !(candidate.Status == "Running" && candidate.LeaseUntil < now)) return;
            // A queued retry was explicitly admitted. Reclaiming an expired lease has no such authorization.
            if (candidate.Status == "Running" && candidate.Attempt >= Rules.MaxAttempts)
            {
                candidate.Status = "Failed";
                candidate.ErrorCode = "attempts_exhausted";
                candidate.LeaseUntil = null;
                await db.SaveChangesAsync(stoppingToken);
                await tx.CommitAsync(stoppingToken);
                return;
            }
            candidate.Status = "Running";
            candidate.Attempt++;
            candidate.OwnerId = Guid.NewGuid();
            candidate.Fence++;
            candidate.LeaseUntil = now.AddSeconds(JobLeaseSeconds);
            candidate.UpdatedAt = now;
            lease = new(candidate.Id, candidate.OwnerId.Value, candidate.Fence);
            await db.SaveChangesAsync(stoppingToken);
            await tx.CommitAsync(stoppingToken);
        }
        using var heartbeatStop = new CancellationTokenSource();
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = RenewLeaseAsync(lease, processing, heartbeatStop.Token);
        try { await ProcessJobAsync(lease, processing.Token); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { await FailJobAsync(lease, "lease_lost", stoppingToken); }
        catch (ExtractionException error) { await FailJobAsync(lease, error.Code, stoppingToken); }
        catch (Layout.LayoutDetectionException error)
        { await FailJobAsync(lease, "layout_" + error.Failure.ToString().ToLowerInvariant(), stoppingToken); }
        catch (Exception error)
        {
            logger.LogWarning("Extraction failed {JobId} {ErrorType}", lease.Id, error.GetType().Name);
            await FailJobAsync(lease, "processing_failed", stoppingToken);
        }
        finally
        {
            heartbeatStop.Cancel();
            await heartbeat;
        }
    }

    private async Task RenewLeaseAsync(JobLease lease, CancellationTokenSource processing, CancellationToken stop)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(LeaseHeartbeatSeconds));
            while (await timer.WaitForNextTickAsync(stop))
            {
                await using var db = Open();
                var count = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_job SET lease_until=clock_timestamp()+interval '90 seconds' WHERE id={lease.Id} AND owner_id={lease.Owner} AND fence={lease.Fence} AND status='Running' AND lease_until>clock_timestamp()", stop);
                if (count != 1) { processing.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception) { processing.Cancel(); }
    }

    private static async Task<ExtractionJobEntity> GetLeasedJobAsync(MistakeDbContext db, JobLease lease, CancellationToken ct)
    {
        await LockAsync(db, lease.Id.ToString(), ct);
        var job = await db.ExtractionJobs.SingleOrDefaultAsync(j => j.Id == lease.Id, ct);
        var now = await NowAsync(db, ct);
        if (job is null || job.Status != "Running" || job.OwnerId != lease.Owner || job.Fence != lease.Fence || job.LeaseUntil <= now)
            throw new ExtractionException("lease_lost", 409);
        return job;
    }

    private async Task CheckpointAsync(JobLease lease, Action<ExtractionJobEntity> change, CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await GetLeasedJobAsync(db, lease, ct);
        change(job);
        job.UpdatedAt = await NowAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ProcessJobAsync(JobLease lease, CancellationToken ct)
    {
        ExtractionJobEntity job;
        await using (var db = Open()) job = await db.ExtractionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == lease.Id, ct)
            ?? throw new ExtractionException("lease_lost", 409);
        var sources = Sources(job);
        if (sources.Any(s => s.PendingTurn.HasValue || s.UploadRotation?.PreviousPath != null
            || !s.OrientationChecked && s.UploadRotation == null))
        {
            await CorrectStoredOrientationAsync(job.Id, 0, lease, ct);
            await using var db = Open();
            job = await db.ExtractionJobs.AsNoTracking().SingleAsync(j => j.Id == lease.Id, ct);
            sources = Sources(job);
        }
        QuestionAnalysisResult analyzed;
        if (job.CandidateJson is not null) analyzed = Payload.Read<QuestionAnalysisResult>(job.CandidateJson);
        else
        {
            var accepted = Payload.Read<List<AcceptedLayout>>(job.LayoutJson);
            var inputs = new List<QuestionAnalysisImage>();
            foreach (var source in sources)
            {
                var retained = accepted.SingleOrDefault(a => a.SourceId == source.Id);
                var fresh = retained is null;
                if (retained is null)
                {
                    var bytes = await VerifiedSourceAsync(source, ct);
                    retained = await DetectLayoutAsync(lease.Id, source, bytes, ct);
                }
                var regions = DisplayRegions(source, retained.Result);
                if (fresh)
                {
                    accepted.Add(retained);
                    await CheckpointAsync(lease, j => j.LayoutJson = Payload.Serialize(accepted), ct);
                }

                inputs.Add(AnalysisSource(source, regions));
            }
            analyzed = await analysis.AnalyzeAsync(new(job.Grade, inputs) { ExtractionJobId = job.Id }, ct);
            if (string.IsNullOrWhiteSpace(analyzed.Model) || analyzed.Model.Length > MaxModelNameLength)
                throw new ExtractionException("invalid_analysis_response", 502);
            analyzed = analyzed with { Questions = analyzed.Questions.Select((q, index) =>
                q with { Id = Payload.Identity($"{job.Id:N}:question:{index}") }).ToList() };
            Rules.ValidateQuestions(analyzed.Questions, sources, automatic: true);
            await CheckpointAsync(lease, j => j.CandidateJson = Payload.Serialize(analyzed), ct);
        }
        Rules.ValidateQuestions(analyzed.Questions, sources, automatic: true);
        var requestKey = Payload.Identity($"{job.Id:N}:automatic");
        await using var jobLock = await SerializeJobAsync(job.Id, ct);
        await using (var check = Open())
        await using (var checkTransaction = await check.Database.BeginTransactionAsync(ct))
        {
            await GetLeasedJobAsync(check, lease, ct);
            await checkTransaction.CommitAsync(ct);
        }
        var snapshot = await BuildSnapshotAsync(job.Id, requestKey, analyzed.Questions, sources, null, ct);
        await using var publish = Open();
        await using var transaction = await publish.Database.BeginTransactionAsync(ct);
        var current = await GetLeasedJobAsync(publish, lease, ct);
        if (current.Version != 0) throw new ExtractionException("version_conflict", 409);
        await PublishRevisionAsync(publish, current, snapshot, null, requestKey,
            Payload.HashJson(analyzed), "automatic", "initial_extraction", analyzed.Model, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task<AcceptedLayout> DetectLayoutAsync(Guid jobId, ExtractionSource source, byte[] bytes, CancellationToken ct)
    {
        var image = new Layout.LayoutDetectionImage(bytes, source.ContentType);
        LayoutDetectionResult result;
        try
        {
            result = await layout.DetectLayoutAsync(image, ct);
        }
        catch (Layout.LayoutDetectionException error) when (error is
            { Failure: Layout.LayoutDetectionFailure.UpstreamTimeout, HttpStatusCode: 504, ProblemCode: "layout-timeout" })
        {
            logger.LogWarning("Retrying layout detection once for extraction {JobId}, source {SourceId}", jobId, source.Id);
            await Task.Delay(TimeSpan.FromSeconds(LayoutRetryDelaySeconds), ct);
            result = await layout.DetectLayoutAsync(image, ct);
        }
        return new(source.Id, result);
    }

    private static List<ExtractionRegion> DisplayRegions(ExtractionSource source, LayoutDetectionResult result)
    {
        var swaps = source.Orientation is >= 5 and <= 8;
        if (result.Width != (swaps ? source.Height : source.Width) || result.Height != (swaps ? source.Width : source.Height) ||
            result.Orientation.HasValue && result.Orientation != (source.Orientation ?? 1))
            throw new ExtractionException("layout_geometry_conflict", 502);
        return result.Regions.Where(r => r.Box.X0 < r.Box.X1 && r.Box.Y0 < r.Box.Y1)
            .Select(r => ToDisplayRegion(source, r)).ToList();
    }

    private static ExtractionRegion ToDisplayRegion(ExtractionSource source, LayoutRegion region)
    {
        var box = region.Box;
        var points = new[]
        {
            LayoutGeometry.StoredToDisplayPoint(source.Orientation, box.X0, box.Y0),
            LayoutGeometry.StoredToDisplayPoint(source.Orientation, box.X1, box.Y0),
            LayoutGeometry.StoredToDisplayPoint(source.Orientation, box.X0, box.Y1),
            LayoutGeometry.StoredToDisplayPoint(source.Orientation, box.X1, box.Y1)
        };
        return new(source.Id, points.Min(p => p.U), points.Min(p => p.V), points.Max(p => p.U), points.Max(p => p.V));
    }

    private async Task FailJobAsync(JobLease lease, string code, CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        ExtractionJobEntity job;
        try { job = await GetLeasedJobAsync(db, lease, ct); }
        catch (ExtractionException error) when (error.Code == "lease_lost") { return; }
        job.Status = "Failed";
        job.ErrorCode = code;
        job.OwnerId = null;
        job.LeaseUntil = null;
        job.UpdatedAt = await NowAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal async Task SubscribeAsync(WorkSignal wake, CancellationToken ct)
    {
        await using var db = Open();
        await wake.ListenAsync(db.Database.GetConnectionString()!, ct);
    }

    internal async Task<DateTimeOffset?> NextWakeAsync(CancellationToken ct)
    {
        await using var db = Open();
        var due = await db.ExtractionObjects.Where(o => !o.Legacy && o.NextAttempt < DateTimeOffset.MaxValue)
            .MinAsync(o => (DateTimeOffset?)o.NextAttempt, ct);
        if (options.Value.IsConfigured)
        {
            var lease = await db.ExtractionJobs.Where(j => j.Status == "Running").MinAsync(j => j.LeaseUntil, ct);
            if (lease.HasValue && (!due.HasValue || lease < due)) due = lease;
            if (await db.ExtractionJobs.AnyAsync(j => j.Status == "Queued", ct) ||
                await ActiveCorrections(db).AnyAsync(ct) ||
                await db.ExtractionSupplements.AnyAsync(s => s.Status == "Queued" &&
                    db.ExtractionJobs.Any(j => j.Id == s.JobId && j.Status != "Archived"), ct))
                return DateTimeOffset.UtcNow.AddSeconds(2);
        }
        return due < DateTimeOffset.UtcNow ? DateTimeOffset.UtcNow.AddSeconds(2) : due;
    }
}

public sealed class ExtractionHostedService(IServiceProvider services, ILogger<ExtractionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var wake = new WorkSignal();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                DateTimeOffset? due;
                await using (var scope = services.CreateAsyncScope())
                {
                    var service = scope.ServiceProvider.GetRequiredService<ExtractionService>();
                    await service.SubscribeAsync(wake, stoppingToken);
                    await service.RunQueuedAsync(stoppingToken);
                    await service.RunQueuedSupplementOrientationAsync(stoppingToken);
                    await service.RunQueuedReanalysisAsync(stoppingToken);
                    await service.RunCleanupAsync(stoppingToken);
                    due = await service.NextWakeAsync(stoppingToken);
                }
                await wake.WaitAsync(due, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogError(error, "Extraction worker disconnected");
                await wake.DisposeAsync();
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
