using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using ReviewWork;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal sealed record Located(ExtractionJobEntity Job, ExtractionSnapshot Snapshot, ExtractionQuestionView Target,
        List<ExtractionSource> Pages);

    internal static async Task<Located?> LocateAsync(MistakeDbContext db, MistakeItemEntity item, CancellationToken ct)
    {
        var job = await (from link in db.ExtractionQuestions
                         join j in db.ExtractionJobs on link.JobId equals j.Id
                         where link.Active && link.ItemId == item.Id && j.StudentId == item.StudentId
                             && j.Caller == "caller:" + db.CallerScope && (j.Status == "Succeeded" || j.Status == "Archived")
                         select j).SingleOrDefaultAsync(ct);
        if (job == null || item.SourceUploadId != $"extract:{job.Id:N}") return null;
        var snapshot = await CurrentSnapshotAsync(db, job, ct);
        var target = snapshot.Questions.SingleOrDefault(x => x.ItemId == item.Id && !x.ItemDeleted);
        if (target == null || target.Question.Subject != item.Subject) return null;
        return new(job, snapshot, target, Sources(job));
    }

    internal async Task<byte[]> OriginalAsync(Located current, int position, CancellationToken ct)
    {
        if (position < 1 || position > current.Pages.Count) throw new WorkConflict("Invalid original position.");
        return await VerifiedSourceAsync(current.Pages[position-1], ct);
    }

    internal async Task<object> RecropAsync(MistakeDbContext db, Located current, Guid actor, Ticket input, CancellationToken ct)
    {
        var (job, prior, target, sources) = current;
        await TryLockAsync(db, "extraction-storage:" + job.Id, ct);
        await LockAsync(db, job.Id.ToString(), ct);
        await RequireIdleAsync(db, job.Id, ct);
        await RequireOrientedSupplementsAsync(db, job.Id, ct);
        if (input.Regions is not { Length: >= 1 and <= 12 } regions ||
            !await db.ExtractionJobs.AsNoTracking().AnyAsync(j => j.Id == job.Id && j.Version == job.Version &&
                j.Status == job.Status, ct)) throw new WorkConflict("Reload original pages and supply the complete ordered regions.");
        var question = target.Question with
        {
            Regions = regions.Select(r => new ExtractionRegion(r.SourceId, r.X0, r.Y0, r.X1, r.Y1)).ToList(),
            Composition = null
        };
        if (question.Regions.SequenceEqual(target.Question.Regions)) throw new WorkConflict("No crop changed.");
        if (job.SourceKey.StartsWith(MarkingPrefix,StringComparison.Ordinal))
        {
            // A confirmed blank or image-only question has no mandatory text to validate.
            if (question.Regions.Distinct().Count() != question.Regions.Count ||
                question.Regions.Any(r => !sources.Any(s => s.Id == r.SourceId) ||
                    !(r.X0 >= 0 && r.X0 < r.X1 && r.X1 <= 1 && r.Y0 >= 0 && r.Y0 < r.Y1 && r.Y1 <= 1)))
                throw new WorkConflict("Invalid marking crop.");
        }
        else Rules.ValidateQuestions([question], sources, automatic: false);
        var key = Guid.NewGuid();
        var drafts = prior.Questions.Select(q => q.Question.Id == question.Id ? question : q.Question).ToList();
        var other = drafts.Where(q => q.Id != question.Id).Select(q => q.Id).ToHashSet();
        var next = await BuildSnapshotAsync(job.Id, key, drafts, sources, prior, ct, other);
        var image = next.Questions.Single(q => q.Question.Id == question.Id).PrimaryImage ??
            throw new WorkConflict("Missing rebuilt image.");
        var state = job.Status;
        await PublishRevisionAsync(db, job, next, prior, key, Payload.HashJson(question), actor.ToString(),
            input.Reason!, "feedback", ct, geometryOnly: true, retainedQuestions: other);
        // Archived items are read through a private integrity manifest. Publish the new
        // primary image and its metadata in the same transaction as the revision.
        var changed = await db.MistakeItems.SingleAsync(m => m.Id == target.ItemId, ct);
        if (changed.SourceRegions.Count != 1 || changed.SourceRegions[0].SourceImagePath != image.Path)
            throw new WorkConflict("The revised crop is not the current item image.");
        MistakeSource.SetRetainedFiles(changed, System.Text.Json.JsonSerializer.SerializeToNode(
            new[] { new RetainedFile(image.Path, "image/png", image.Length, image.Sha256) }, Payload.Json)!);
        job.Status = state;
        await db.SaveChangesAsync(ct);
        await ReadRetainedFileAsync(changed, job.Id, image.Path, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM student_material_annotation WHERE student_id={job.StudentId} AND caller={db.CallerScope}
                AND source_kind='mistake' AND source_id={target.ItemId}
            """, ct);
        return new { job.Version, target.ItemId, image.Width, image.Height, image.Sha256 };
    }
}
