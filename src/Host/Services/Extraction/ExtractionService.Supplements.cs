using Emenda.Database;
using Emenda.Common.Oss;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private static ExtractionSupplementView SupplementView(ExtractionSupplementEntity row) =>
        // Keep the original acceptance response for receipts from older writers.
        new(row.Id, row.QuestionId, row.ItemId, row.Status == "Queued" ? "Completed" : row.Status, row.Note, row.AcceptedVersion ?? row.ExpectedVersion,
            Payload.Read<List<ExtractionSource>>(row.SourcesJson));

    private static async Task<ExtractionSnapshot> CurrentSnapshotAsync(MistakeDbContext db, ExtractionJobEntity job,
        CancellationToken ct, bool includeSupplements = false, bool includeWithdrawn = true)
    {
        if (job.Version == 0) return new([]);
        var json = await db.ExtractionRevisions.AsNoTracking()
            .Where(r => r.JobId == job.Id && r.Version == job.Version)
            .Select(r => r.SnapshotJson).SingleAsync(ct);
        return await WithDeletionStateAsync(db, Payload.Read<ExtractionSnapshot>(json), ct, includeSupplements, includeWithdrawn);
    }

    private static ExtractionQuestionView Target(ExtractionSnapshot snapshot, Guid questionId, Guid itemId)
    {
        var target = snapshot.Questions.SingleOrDefault(q => q.Question.Id == questionId);
        if (target is null || target.ItemDeleted || target.ItemId != itemId) throw new ExtractionException("not_found", 404);
        if (!Rules.Collected(target.Question)) throw new ExtractionException("item_binding_conflict", 409);
        return target;
    }

    private static async Task EnsureKeyAvailableAsync(MistakeDbContext db, Guid id, Guid key, CancellationToken ct)
    {
        if (await db.ExtractionRevisions.AnyAsync(r => r.JobId == id && r.RequestKey == key, ct)
            || await db.ExtractionSupplements.AnyAsync(r => r.JobId == id && r.RequestKey == key, ct)
            || await db.ExtractionProposals.AnyAsync(r => r.JobId == id && r.RequestKey == key, ct))
            throw new ExtractionException("request_payload_conflict", 409);
    }

    public async Task<ExtractionSupplementView> RequestSupplementAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionSupplementRequest request, CancellationToken ct = default)
    {
        if (request is null || request.RequestKey == Guid.Empty || request.ExpectedVersion < 1 || request.ItemId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Note) || request.Note.Length > 2000)
            throw new ExtractionException("invalid_request");
        var hash = Payload.HashJson(new { questionId, request, operation = "request_supplement" });
        await using var jobLock = await SerializeJobAsync(id, ct);
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, id.ToString(), ct);
        var job = await FindAsync(db, access, id, ct);
        var replay = await db.ExtractionSupplements.SingleOrDefaultAsync(r => r.JobId == id && r.RequestKey == request.RequestKey, ct);
        if (replay is not null)
        {
            if (replay.PayloadHash != hash) throw new ExtractionException("request_payload_conflict", 409);
            return SupplementView(replay);
        }
        await RequireIdleAsync(db, id, ct);
        await EnsureKeyAvailableAsync(db, id, request.RequestKey, ct);
        if (job.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
        var snapshot = await CurrentSnapshotAsync(db, job, ct);
        Target(snapshot, questionId, request.ItemId);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_supplement SET status='Superseded' WHERE job_id={id} AND question_id={questionId} AND status='Requested'", ct);
        var row = new ExtractionSupplementEntity { Id = Guid.NewGuid(), JobId = id, QuestionId = questionId,
            ItemId = request.ItemId, RequestKey = request.RequestKey, PayloadHash = hash, ExpectedVersion = job.Version,
            AcceptedVersion = job.Version + 1, Note = request.Note, CreatedAt = await NowAsync(db, ct) };
        db.ExtractionSupplements.Add(row);
        await RequireActiveItemAsync(db, job, snapshot, questionId, request.ItemId, ct);
        await PublishRevisionAsync(db, job, snapshot, snapshot, request.RequestKey, hash, access.Actor, request.Note, "supplement_request", ct);
        await tx.CommitAsync(ct);
        return SupplementView(row);
    }

    public async Task<ExtractionSupplementView> AppendSupplementAsync(ExtractionAccess access, Guid id, Guid questionId,
        Guid supplementId, ExtractionSupplementUpload request, CancellationToken ct = default)
    {
        if (request is null || request.RequestKey == Guid.Empty || request.ExpectedVersion < 1 || request.ItemId == Guid.Empty)
            throw new ExtractionException("invalid_request");
        Rules.ValidateImages(request.Images);
        var hash = Payload.HashJson(new { questionId, supplementId, request.ExpectedVersion, request.ItemId,
            images = request.Images.Select(i => new { i.ContentType, sha256 = Payload.HashBytes(i.Content) }).ToList() });
        var prepared = new Dictionary<string,ExtractionImage>();
        var turns = new Dictionary<string,int>();
        if (orientation != null)
        {
            await using var lookup = Open();
            var parentJob = await FindAsync(lookup, access, id, ct);
            var published = Sources(parentJob);
            if (!published.Any(s => StudentOriginalReference.From(s.Path) is not null))
            {
                foreach (var image in request.Images)
                {
                    var key = Payload.HashBytes(image.Content);
                    if (prepared.ContainsKey(key) || published.Any(s => MatchesInput(s, key, image.ContentType)))
                        continue;
                    prepared[key] = await orientation.PrepareAsync($"supplement:{id}", image, ct, d => turns[key] = d);
                }
            }
        }
        await using var jobLock = await SerializeJobAsync(id, ct);
        ExtractionSupplementEntity staged;
        await using (var db = Open())
        {
            var job = await FindAsync(db, access, id, ct);
            var existing = await db.ExtractionSupplements.SingleOrDefaultAsync(r => r.JobId == id && r.RequestKey == request.RequestKey, ct);
            if (existing is not null && existing.PayloadHash != hash) throw new ExtractionException("request_payload_conflict", 409);
            if (existing?.Status is "Completed" or "Queued") return SupplementView(existing);
            await RequireIdleAsync(db, id, ct);
            if (job.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
            Target(await CurrentSnapshotAsync(db, job, ct), questionId, request.ItemId);
            var parent = await db.ExtractionSupplements.SingleOrDefaultAsync(r => r.Id == supplementId && r.JobId == id
                && r.QuestionId == questionId && r.ItemId == request.ItemId, ct) ?? throw new ExtractionException("not_found", 404);
            if (parent.Status != "Requested") throw new ExtractionException("supplement_not_pending", 409);
            if (existing is null)
            {
                await EnsureKeyAvailableAsync(db, id, request.RequestKey, ct);
                staged = new() { Id = Guid.NewGuid(), JobId = id, QuestionId = questionId, ItemId = request.ItemId,
                    RequestKey = request.RequestKey, PayloadHash = hash, ExpectedVersion = job.Version,
                    ParentId = parent.Id, Status = "Staging", CreatedAt = await NowAsync(db, ct) };
                var sources = new List<ExtractionSource>();
                var existingPages = Sources(job);
                var managedJob = existingPages.Any(s => StudentOriginalReference.From(s.Path) is not null);
                foreach (var image in request.Images)
                {
                    var sha = Payload.HashBytes(image.Content);
                    if (sources.Any(s => MatchesInput(s, sha, image.ContentType))) continue;
                    var original = existingPages.FirstOrDefault(s => MatchesInput(s, sha, image.ContentType));
                    if (original is not null) { sources.Add(original); continue; }
                    if (managedJob && !job.SourceKey.Contains(":pages:", StringComparison.Ordinal) && !SharedOriginals.Enrolled(job.StudentId)) throw new ExtractionException("shared_original_intake_disabled", 503);
                    string PathFor(Guid sourceId, string type) => managedJob
                        ? new StudentOriginalReference(job.StudentId, id, true, Guid.Empty).Receipt
                        : $"mistakes/extractions/{id:N}/supplements/{staged.Id:N}/originals/{sourceId:N}.{(type == "image/png" ? "png" : "jpg")}";
                    if (prepared.TryGetValue(sha,out var normalized))
                    {
                        var digest = Payload.HashBytes(normalized.Content);
                        sources.Add(DescribeUpload(normalized,digest,PathFor) with { OrientationChecked=true,
                            UploadRotation = digest == sha ? null : new(sha,image.ContentType,turns[sha]) });
                    }
                    else sources.Add(DescribeUpload(image, sha, PathFor, managedJob && orientation != null));
                }
                staged.SourcesJson = Payload.Serialize(sources);
                db.ExtractionSupplements.Add(staged);
                await db.SaveChangesAsync(ct);
            }
            else staged = existing;
            var pages = Sources(job, staged.SourcesJson);
            for (var i = 0; i < pages.Count; i++)
            {
                var source = pages[i];
                if (Sources(job).Any(s => s.Id == source.Id)) continue;
                if (StudentOriginalReference.From(source.Path) is null)
                    await TrackObjectAsync(id, source.Path, ct);
                var image = request.Images.First(input => MatchesInput(source, Payload.HashBytes(input.Content), input.ContentType));
                pages[i] = await StoreSourceAsync(source, prepared.GetValueOrDefault(Payload.HashBytes(image.Content),image).Content, ct);
                if (pages[i] != source)
                {
                    staged.SourcesJson = Payload.Serialize(pages);
                    await db.SaveChangesAsync(ct);
                }
            }
        }
        await using var publish = Open();
        await using var tx = await publish.Database.BeginTransactionAsync(ct);
        await LockAsync(publish, id.ToString(), ct);
        var current = await FindAsync(publish, access, id, ct);
        await RequireIdleAsync(publish, id, ct);
        if (current.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
        var pending = await publish.ExtractionSupplements.SingleAsync(r => r.Id == supplementId, ct);
        if (pending.Status != "Requested") throw new ExtractionException("supplement_not_pending", 409);
        var snapshotNow = await CurrentSnapshotAsync(publish, current, ct);
        Target(snapshotNow, questionId, request.ItemId);
        var accepted = await publish.ExtractionSupplements.SingleAsync(r => r.Id == staged.Id, ct);
        var added = Sources(current, accepted.SourcesJson);
        // New pages have already gone through their owner's upload pipeline.
        RequirePublishedSources(added);
        accepted.Status = "Completed";
        accepted.AcceptedVersion = current.Version + 1;
        pending.Status = "Fulfilled";
        current.SourcesJson = Payload.Serialize(Sources(current).Concat(added).DistinctBy(s => s.Id).ToList());
        await ImageVariantSchema.EnqueueAsync(publish, added.Select(s => s.Path), ct);
        await RequireActiveItemAsync(publish, current, snapshotNow, questionId, request.ItemId, ct);
        await PublishRevisionAsync(publish, current, snapshotNow, snapshotNow, request.RequestKey, hash,
            access.Actor, "append_supplement", "supplement_upload", ct);
        await tx.CommitAsync(ct);
        return SupplementView(accepted);
    }

    public async Task<ExtractionSupplementView> GetSupplementAsync(ExtractionAccess access, Guid id, Guid questionId,
        Guid supplementId, CancellationToken ct = default)
    {
        await using var db = Open();
        await FindAsync(db, access, id, ct, readArchived: true);
        var row = await db.ExtractionSupplements.AsNoTracking().SingleOrDefaultAsync(r => r.Id == supplementId
            && r.JobId == id && r.QuestionId == questionId, ct) ?? throw new ExtractionException("not_found", 404);
        return SupplementView(row);
    }
}
