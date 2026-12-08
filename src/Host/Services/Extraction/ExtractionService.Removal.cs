using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>
    /// Withdraws a pending item and closes the upload when no active item still needs review.
    /// </summary>
    public async Task<ExtractionMistakeRemovalView> RemoveMistakeAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionMistakeRemovalRequest request, CancellationToken ct = default)
    {
        if (request is null || request.ExpectedVersion < 1 || request.ItemId == Guid.Empty || questionId == Guid.Empty
            || request.ExpectedReviewStatus != (int)ReviewStatus.PendingReview)
            throw new ExtractionException("invalid_request");
        // The caller sends no request key; the inspected state is the key, so a retry after a lost
        // response or an interrupted cleanup replays this removal instead of conflicting with it.
        var key = Payload.Identity($"remove-mistake:{id:N}:{questionId:N}:{request.ItemId:N}:{request.ExpectedVersion}");
        var hash = Payload.HashJson(new { operation = "remove_mistake", questionId, request });
        string studentId;
        int version;
        bool deleted = false;
        bool jobArchived = false;
        await using (var jobLock = await SerializeJobAsync(id, ct))
        await using (var db = Open())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var ownerHash = Payload.HashJson(Owner(access));
            var historicalRemoval = await db.ExtractionDeletions.Where(d => d.JobId == id && (access.Administrator || d.OwnerHash == ownerHash))
                .Select(d => d.FinalRemoval).SingleOrDefaultAsync(ct);
            if (historicalRemoval != null)
            {
                var receipt = Payload.Read<ExtractionMistakeRemovalView>(historicalRemoval);
                if (receipt.QuestionId != questionId || receipt.ItemId != request.ItemId || receipt.Version - 1 != request.ExpectedVersion)
                    throw new ExtractionException("not_found", 404);
                await ExpediteRemovalCleanupAsync(db, id, ct);
                studentId = receipt.StudentId;
                version = receipt.Version;
                deleted = true;
            }
            else
            {
                var owner = Owner(access);
                var job = await db.ExtractionJobs.SingleOrDefaultAsync(j => j.Id == id && (access.Administrator || j.Caller == owner), ct)
                    ?? throw new ExtractionException("not_found", 404);
                await LockForDeletionAsync(db, job, ct);
                studentId = job.StudentId;
                var replay = await db.ExtractionRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.JobId == id && r.RequestKey == key, ct);
                if (replay is not null)
                {
                    if (replay.PayloadHash != hash) throw new ExtractionException("request_payload_conflict", 409);
                    version = replay.Version;
                    jobArchived = job.ArchiveRequestKey == key;
                    // Expedite only queued deletions; the collector rechecks every reference before deleting.
                    await ExpediteRemovalCleanupAsync(db, id, ct);
                }
                else
                {
                    if (job.Status == "Archived") throw new ExtractionException("not_found", 404);
                    await RequireIdleAsync(db, id, ct);
                    await EnsureKeyAvailableAsync(db, id, key, ct);
                    if (job.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
                    if (job.Status != "Succeeded") throw new ExtractionException("processing_in_progress", 409);
                    var snapshot = await CurrentSnapshotAsync(db, job, ct);
                    // Locks the item row: a confirmation committed before this point is seen, a later one cannot confirm the withdrawn item.
                    await RequirePendingAsync(db, job, snapshot, questionId, request.ItemId, ct);
                    var target = snapshot.Questions.Single(q => q.Question.Id == questionId);
                    var others = new ExtractionSnapshot(snapshot.Questions.Where(q => q.Question.Id != questionId).ToList());
                    var sources = await RemainingSourcesAsync(db, job, questionId, others, ct);
                    var sourceIds = sources.Select(s => s.Id).ToHashSet();
                    var retainedRegions = target.Question.Regions.Where(r => sourceIds.Contains(r.SourceId)).ToList();
                    // A correction may have moved every region onto a supplement. Keep pages still needed for restoration.
                    if (retainedRegions.Count == 0)
                    {
                        retainedRegions = target.Question.Regions;
                        var required = retainedRegions.Select(r => r.SourceId).ToHashSet();
                        sources = Sources(job).Where(s => sourceIds.Contains(s.Id) || required.Contains(s.Id)).ToList();
                    }
                    var retained = target.Question with { IncludedByRequest = false,
                        Dismissed = target.Question.Outcome != "correct", Regions = retainedRegions,
                        Composition = retainedRegions.Count == target.Question.Regions.Count ? target.Question.Composition : null };
                    var remaining = new ExtractionSnapshot(snapshot.Questions.Select(q => q.Question.Id == questionId
                        ? new ExtractionQuestionView(retained, null, false, []) : q).ToList());
                    var removedPages = (await db.ExtractionSupplements.Where(s => s.JobId == id && s.QuestionId == questionId)
                        .Select(s => s.SourcesJson).ToListAsync(ct)).SelectMany(json => Sources(job, json));
                    var releases = CleanupSourcePaths(removedPages.Where(s => StudentOriginalReference.From(s.Path) is not null))
                        .Except(sources.Select(s => s.Path), StringComparer.Ordinal).ToArray();
                    await RegisterJobObjectsAsync(db, id, releases, ct);
                    job.SourcesJson = Payload.Serialize(sources);
                    await db.ExtractionSupplements.Where(s => s.JobId == id && s.QuestionId == questionId).ExecuteDeleteAsync(ct);
                    await db.MistakeItems.Where(i => i.Id == request.ItemId).ExecuteDeleteAsync(ct);
                    // A later collection of the same question receives a fresh item.
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT set_config('emenda.withdraw_item', {request.ItemId.ToString("D")}, true)", ct);
                    await db.ExtractionQuestions.Where(q => q.Id == questionId && q.JobId == id && q.ItemId == request.ItemId)
                        .ExecuteUpdateAsync(s => s.SetProperty(q => q.ItemId, (Guid?)null), ct);
                    await PublishRevisionAsync(db, job, remaining, snapshot, key, hash, access.Actor, "remove_mistake", "mistake_removal", ct, withdrawal: target);
                    jobArchived = await ArchiveIfReviewedAsync(db, job, ct, key);
                    version = job.Version;
                }
            }
            await tx.CommitAsync(ct);
        }
        await CollectJobAsync(id, ct);
        if (deleted)
        {
            if ((await GetDeletionCoreAsync(id, ct)).PendingObjects != 0) throw new ExtractionException("cleanup_pending", 503);
        }
        else
        {
            await using var db = Open();
            // Supplement pages still being uploaded are not this removal's cleanup.
            var staging = (await db.ExtractionSupplements.AsNoTracking().Where(s => s.JobId == id && s.Status == "Staging")
                .Select(s => s.SourcesJson).ToListAsync(ct))
                .SelectMany(s => Payload.Read<List<ExtractionSource>>(s).Select(p => p.Path)).ToArray();
            if (await db.ExtractionObjects.AnyAsync(o => o.JobId == id && o.Pending && !o.Legacy && !staging.Contains(o.Path), ct))
                throw new ExtractionException("cleanup_pending", 503);
        }
        return new(id, studentId, questionId, request.ItemId, version, CleanupComplete: true, JobDeleted: deleted, JobArchived: jobArchived);
    }

    private static Task ExpediteRemovalCleanupAsync(MistakeDbContext db, Guid id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE extraction_object SET next_attempt=clock_timestamp() WHERE job_id={id} AND pending AND NOT legacy", ct);

    /// <summary>
    /// Supplement pages uploaded for this question leave the job unless a remaining question uses them or another
    /// question's supplement reused them. Upload originals are never removed.
    /// </summary>
    private static async Task<List<ExtractionSource>> RemainingSourcesAsync(MistakeDbContext db,
        ExtractionJobEntity job, Guid questionId, ExtractionSnapshot remaining, CancellationToken ct)
    {
        var rows = await db.ExtractionSupplements.AsNoTracking().Where(s => s.JobId == job.Id)
            .Select(s => new { s.QuestionId, s.SourcesJson }).ToListAsync(ct);
        var prefix = $"{JobStoragePrefix(job.Id)}supplements/";
        var owned = rows.Where(r => r.QuestionId == questionId)
            .SelectMany(r => Payload.Read<List<ExtractionSource>>(r.SourcesJson))
            .Where(s => s.Path.StartsWith(prefix, StringComparison.Ordinal) || StudentOriginalReference.From(s.Path)?.Supplement == true)
            .Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
        owned.ExceptWith(rows.Where(r => r.QuestionId != questionId)
            .SelectMany(r => Payload.Read<List<ExtractionSource>>(r.SourcesJson)).Select(s => s.Path));
        var used = remaining.Questions.SelectMany(q => q.Question.Regions).Select(r => r.SourceId).ToHashSet();
        return Sources(job).Where(s => !owned.Contains(s.Path) || used.Contains(s.Id)).ToList();
    }
}
