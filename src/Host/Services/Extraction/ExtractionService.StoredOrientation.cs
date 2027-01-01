using Emenda.Common.Oss;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal async Task RunQueuedSupplementOrientationAsync(CancellationToken ct)
    {
        if (!options.Value.IsConfigured) return;
        await using var db = Open();
        var jobs = await db.ExtractionSupplements.Where(s => s.Status == "Queued" &&
                db.ExtractionJobs.Any(j => j.Id == s.JobId && j.Status != "Archived"))
            .GroupBy(s => s.JobId).OrderBy(g => g.Min(s => s.CreatedAt)).Select(g => g.Key).ToListAsync(ct);
        foreach (var id in jobs)
        {
            var version = await db.ExtractionJobs.Where(j => j.Id == id).Select(j => (int?)j.Version).SingleOrDefaultAsync(ct);
            if (version == null) continue;
            try { await CorrectStoredOrientationAsync(id, version.Value, null, ct, supplementWork: true); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Supplement orientation deferred for {JobId} ({ErrorType})", id, e.GetType().Name); }
        }
    }

    // Offline, one named job at a time. The stable source IDs keep caller links valid.
    public async Task<int> CorrectStoredOrientationAsync(Guid id, int expectedVersion, CancellationToken ct) =>
        (await CorrectStoredOrientationAsync(id, expectedVersion, null, ct)).Retired;

    private sealed record RevisionOrientation(ExtractionAccess Access, Guid Key, string Hash, Guid? Executing,
        Guid? QuestionId = null, Guid? ItemId = null);

    private async Task<int> PrepareRevisionPagesAsync(Guid id, int version, RevisionOrientation revision, CancellationToken ct)
    {
        if (!options.Value.IsConfigured) return version;
        return (await CorrectStoredOrientationAsync(id, version, null, ct, revision: revision)).Version;
    }

    private async Task<(int Retired, int Version)> CorrectStoredOrientationAsync(Guid id, int expectedVersion, JobLease? lease,
        CancellationToken ct, bool supplementWork = false, RevisionOrientation? revision = null)
    {
        bool Allowed(ExtractionJobEntity job) => lease is null ? job.Status is "Succeeded" or "Failed"
            : job.Status == "Running" && job.OwnerId == lease.Owner && job.Fence == lease.Fence;
        var request = revision is null ? Payload.Identity($"{id:N}:orientation:{expectedVersion}")
            : Payload.Identity($"{id:N}:orientation:{revision.Key:N}:{revision.Hash}");
        var resultVersion = expectedVersion;
        string[] retiring;
        Guid[] completedReceipts = [];
        await using (var jobLock = await SerializeJobAsync(id, ct))
        await using (var db = Open())
        {
            var job = revision is null
                ? await db.ExtractionJobs.SingleOrDefaultAsync(j => j.Id == id, ct) ?? throw new ExtractionException("not_found", 404)
                : await FindAsync(db, revision.Access, id, ct);
            var replay = !supplementWork && await db.ExtractionRevisions.AnyAsync(r => r.JobId == id && r.RequestKey == request
                && r.Reason == "correct_source_orientation", ct);
            HashSet<Guid>? revisionPages = null;
            if (revision != null)
            {
                // The analysis receipt replays before any image work, even if the job has advanced.
                if (await ReanalysisReplayAsync(db, job, revision.Key, revision.Hash, ct) is { } finished)
                    return (0, finished.Version);
                if (job.Version != expectedVersion + (replay ? 1 : 0)) throw new ExtractionException("version_conflict", 409);
                if (job.Status != "Succeeded") throw new ExtractionException("processing_in_progress", 409);
                await RequireIdleAsync(db, id, ct, revision.Executing);
                await EnsureKeyAvailableAsync(db, id, revision.Key, ct);
                await RequireOrientedSupplementsAsync(db, id, ct);
                if (revision.QuestionId is null && Sources(job).Count > Rules.MaxWorksheetPages)
                    throw new ExtractionException("analysis_request_too_large", 413);
                if (revision.QuestionId is { } question)
                {
                    var current = await CurrentSnapshotAsync(db, job, ct);
                    await RequireActiveItemAsync(db, job, current, question, revision.ItemId!.Value, ct);
                    revisionPages = AdjustmentPages(Sources(job), current.Questions.Single(q => q.Question.Id == question).Question)
                        .Select(s => s.Id).ToHashSet();
                }
            }
            if (!replay)
            {
                if (job.Version != expectedVersion) throw new ExtractionException("version_conflict", 409);
                if (!Allowed(job)) throw new ExtractionException("processing_in_progress", 409);
                if (!supplementWork && revision == null) await RequireIdleAsync(db, id, ct);
                if (!supplementWork && await db.ExtractionSupplements.AnyAsync(s => s.JobId == id && s.Status == "Staging", ct))
                    throw new ExtractionException("supplement_upload_pending", 409);

                var queued = supplementWork ? await db.ExtractionSupplements.Where(s => s.JobId == id && s.Status == "Queued").ToListAsync(ct) : [];
                completedReceipts = queued.Select(s => s.Id).ToArray();
                var selected = queued.SelectMany(s => Sources(job, s.SourcesJson)).Select(s => s.Id).ToHashSet();
                var sources = Sources(job);
                var replacements = new Dictionary<Guid, ExtractionSource>();
                for (var i = 0; i < sources.Count; i++)
                {
                    var old = sources[i];
                    if (revision == null && old.UploadRotation != null && old.PendingTurn == null || supplementWork && !selected.Contains(old.Id)
                        || revisionPages != null && !revisionPages.Contains(old.Id)) continue;
                    if ((lease != null || supplementWork) && old.PendingTurn == null && old.OrientationChecked) continue;
                    var shared = StudentOriginalReference.From(old.Path);
                    if (shared != null && old.PendingTurn.HasValue && old.PendingDigest != null)
                    {
                        // Recover the exact publication after a lost PUT response, without rotating twice.
                        var latest = await SharedOriginals.CurrentAsync(shared.Student, id, shared.Image, ct);
                        if (latest.Revision != (old.ImageRevision ?? 1))
                        {
                            if (latest.ContentSha256 != old.PendingDigest || latest.Revision != (old.ImageRevision ?? 1) + 1)
                                throw new ExtractionException("revision_conflict", 409);
                            var recovered = new ExtractionSource(old.Id, old.Path, latest.MimeType, latest.ByteLength,
                                latest.ContentSha256, latest.Width, latest.Height, null)
                            {
                                ImageRevision = latest.Revision,
                                UploadRotation = new(old.UploadRotation?.InputSha256 ?? old.Sha256,
                                    old.UploadRotation?.InputContentType ?? old.ContentType, old.PendingTurn.Value)
                            };
                            await VerifiedSourceAsync(recovered, ct);
                            replacements.Add(old.Id, recovered);
                            continue;
                        }
                    }
                    var fileId = Payload.Identity($"{id:N}:{old.Id:N}:{old.Sha256}:orientation");
                    var directory = shared != null ? "" : IsWorksheetPath(old.Path) ? JobStoragePrefix(id) + "originals" : old.Path[..old.Path.LastIndexOf('/')];
                    string Destination(string type) => shared is null
                        ? $"{directory}/{fileId:N}.{(type == "image/png" ? "png" : "jpg")}"
                        : old.Path;
                    var corrected = await OrientStoredPageAsync(db, old, requireDetector: lease is null && !supplementWork && revision == null, ct);
                    if (corrected is not { } turn)
                    {
                        sources[i] = old with { OrientationChecked = true };
                        continue;
                    }
                    // Never discard an outstanding retirement receipt.
                    if (old.UploadRotation?.PreviousPath is { } retired &&
                        await db.ExtractionObjects.AnyAsync(o => o.JobId == id && o.Path == retired, ct))
                        throw new ExtractionException("source_cleanup_pending", 409);
                    var next = new ExtractionSource(old.Id, Destination(turn.Type), turn.Type, turn.Bytes.LongLength,
                        Payload.HashBytes(turn.Bytes), turn.Degrees == 180 ? old.Width : old.Height,
                        turn.Degrees == 180 ? old.Height : old.Width, null)
                    { UploadRotation = new(old.UploadRotation?.InputSha256 ?? old.Sha256,
                        old.UploadRotation?.InputContentType ?? old.ContentType, turn.Degrees, shared == null ? old.Path : null) };
                    sources[i] = old with { PendingTurn = turn.Degrees, PendingDigest = shared == null ? null : next.Sha256 };
                    job.SourcesJson = Payload.Serialize(sources);
                    await db.SaveChangesAsync(ct);
                    if (shared is null)
                    {
                        await TrackObjectAsync(id, next.Path, ct);
                        next = await StoreSourceAsync(next, turn.Bytes, ct);
                    }
                    else
                    {
                        var published = await SharedOriginals.ReplaceAsync(shared.Student, id, shared.Image,
                            old.ImageRevision ?? 1, turn.Bytes, turn.Type, ct);
                        next = next with { ImageRevision = published.Revision };
                        await VerifiedSourceAsync(next, ct);
                    }
                    if (shared is null && !(await ImageVariants.StoreAsync(oss, next.Path, turn.Bytes, ct)).Stored)
                        throw new ExtractionException("source_bytes_conflict", 503);
                    replacements.Add(old.Id, next);
                }
                job.SourcesJson = Payload.Serialize(sources);
                await db.SaveChangesAsync(ct);
                if (replacements.Count > 0)
                {
                    var prior = await CurrentSnapshotAsync(db, job, ct);
                    var snapshot = await RotateSnapshotAsync(id, request, prior,
                        sources.Select(s => replacements.GetValueOrDefault(s.Id, s)).ToDictionary(s => s.Id), replacements, ct);
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    await LockAsync(db, id.ToString(), ct);
                    await db.Entry(job).ReloadAsync(ct);
                    if (lease != null) await GetLeasedJobAsync(db, lease, ct);
                    if (job.Version != expectedVersion || !Allowed(job))
                        throw new ExtractionException("version_conflict", 409);
                    if (!supplementWork) await RequireIdleAsync(db, id, ct, revision?.Executing);
                    if (revision?.QuestionId is { } target)
                        await RequireActiveItemAsync(db, job, prior, target, revision.ItemId!.Value, ct);
                    List<ExtractionSource> Replace(List<ExtractionSource> pages) =>
                        pages.Select(s => replacements.GetValueOrDefault(s.Id, s)).ToList();
                    job.SourcesJson = Payload.Serialize(Replace(Sources(job)));
                    var supplements = await db.ExtractionSupplements.Where(s => s.JobId == id && (s.Status == "Completed" || s.Status == "Queued")).ToListAsync(ct);
                    foreach (var row in supplements)
                        row.SourcesJson = Payload.Serialize(Replace(Sources(job, row.SourcesJson)));
                    var oldPaths = replacements.Values.Select(s => s.UploadRotation!.PreviousPath).OfType<string>().Where(p => !IsWorksheetPath(p)).Distinct().ToArray();
                    foreach (var page in replacements.Values)
                        if (page.UploadRotation?.PreviousPath is { } previous && IsJobObjectPath(id, previous))
                            await Images.ImageFiles.PublishCorrectionAsync(db, previous, page.Path, ct);
                    await RegisterJobObjectsAsync(db, id, oldPaths, ct);
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_object SET legacy=false,pending=true,next_attempt=clock_timestamp() WHERE job_id={id} AND path=ANY({oldPaths})", ct);
                    var currentPaths = replacements.Values.Select(s => s.Path).ToArray();
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_object SET pending=false WHERE job_id={id} AND path=ANY({currentPaths})", ct);
                    if (job.Version > 0 && (!supplementWork || prior.Questions.Any(q => q.Question.Regions.Any(r => replacements.ContainsKey(r.SourceId)))))
                        await PublishRevisionAsync(db, job, snapshot, prior, request, Payload.HashJson(oldPaths),
                            "maintenance", "correct_source_orientation", "orientation", ct, geometryOnly: true);
                    else
                    {
                        job.LayoutJson = "[]";
                        job.CandidateJson = null;
                        await db.SaveChangesAsync(ct);
                    }
                    await tx.CommitAsync(ct);
                }
            }
            resultVersion = job.Version;
            retiring = Sources(job).Select(s => s.UploadRotation?.PreviousPath).OfType<string>().Distinct().ToArray();
        }
        if (retiring.Length > 0)
        {
            await using var check = Open();
            await CollectJobAsync(id, ct, retiring);
            if (await check.ExtractionObjects.AnyAsync(o => o.JobId == id && retiring.Contains(o.Path), ct))
                throw new ExtractionException("source_cleanup_pending", 409);
        }
        if (supplementWork)
        {
            // Finish only the receipts selected under the storage lock. Later uploads have their own check.
            await using var db = Open();
            await db.ExtractionSupplements.Where(s => completedReceipts.Contains(s.Id) && s.Status == "Queued")
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, "Completed"), ct);
        }
        return (retiring.Length, resultVersion);
    }

    private async Task<ExtractionSnapshot> RotateSnapshotAsync(Guid jobId, Guid request, ExtractionSnapshot prior,
        Dictionary<Guid, ExtractionSource> pages, Dictionary<Guid, ExtractionSource> replacements, CancellationToken ct)
    {
        ExtractionRegion Turn(ExtractionRegion r) => replacements.TryGetValue(r.SourceId, out var page)
            ? WorksheetOrientation.Turn(r, page.UploadRotation!.Degrees) : r;
        var questions = new List<ExtractionQuestionView>();
        foreach (var old in prior.Questions)
        {
            var draft = old.Question with { Regions = old.Question.Regions.Select(Turn).ToList() };
            // Only a stored picture cut from a turned page is redrawn; it replaces any older per-region images.
            if (old.Question.Regions.Any(r => replacements.ContainsKey(r.SourceId)) && old.HasImage())
            {
                var (picture, reduced) = await ComposeQuestionImageAsync(jobId, request, draft, pages, ct);
                questions.Add(old with { Question = draft, Images = [], PrimaryImage = picture,
                    ImageWarning = reduced ? PictureReduced : null });
            }
            else questions.Add(old with { Question = draft });
        }
        return new(questions);
    }
}
