using System.Text.Json;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Microsoft.EntityFrameworkCore;
using ReviewWork;

namespace Emenda.Host;

internal sealed partial class MaterialReview
{
    private async Task<IResult> WorkAsync(Input q, string op, ReviewQueueStore queue, string revision,
        MistakeItemEntity? item, int subject, Source[] pages, string caller, Func<int, Task<byte[]>> image, CancellationToken ct)
    {
        var work = q.Work ?? new Ticket();
        if (op is not ("feedback" or "withdraw" or "status") && q.Grant == Guid.Empty)
            throw new WorkConflict("Grant required.");
        var student = q.Student.ToString();
        var located = item == null ? null : await ExtractionService.LocateAsync(db, item, ct);
        var report = q.Kind == "exam" ? await db.Database.SqlQuery<int?>($"""
            SELECT published_revision AS "Value" FROM exam_report WHERE student_id={student} AND exam_id={q.Id}
            """).SingleOrDefaultAsync(ct) : null;
        if (op == "feedback" && (work.Page > pages.Length ||
            work.EditToken.HasValue && (work.Page < 1 || pages[work.Page-1].EditToken != work.EditToken) ||
            work.Question.HasValue && work.Question != located?.Target.Question.Id ||
            work.Job.HasValue && work.Job != located?.Job.Id ||
            ReviewQueueStore.Suggestion(work.Category ?? "") && (q.Kind != "exam" || work.Revision < 1 ||
                !await db.Database.SqlQuery<int>($"""
                    SELECT 1 AS "Value" FROM exam_report h JOIN exam_publication p ON p.report_id=h.id
                    WHERE h.student_id={student} AND h.exam_id={q.Id} AND p.revision={work.Revision}
                    """).AnyAsync(ct))))
            throw new WorkConflict("Stale feedback target.");
        var images = new List<string>();
        object? context = null;
        if (op == "feedback-context")
        {
            var ticket = await queue.Lock(ct);
            queue.RequireContext(ticket, revision);
            var target = ReviewQueueStore.Target(ticket!);
            if (located != null)
            {
                if (target.Category == "mistakeAudit")
                {
                    if (located.Target.ItemId != q.Id || located.Job.Id != target.Job ||
                        located.Target.Question.Id != target.Question || q.Position != 0)
                        throw new WorkConflict("Invalid audit target.");
                    images.Add(Convert.ToBase64String(await image(0)));
                }
                else if (q.Position > 0)
                    images.Add(Convert.ToBase64String(await extraction.OriginalAsync(located, q.Position, ct)));
                var marking = item?.SourceDetail == null ? null :
                    System.Text.Json.Nodes.JsonNode.Parse(item.SourceDetail)?["marking"];
                context = new { located.Job.Version, located.Target.Question, located.Target.ItemId, marking,
                    sources = located.Pages.Select((p,i) => new { position = i+1, p.Id, p.Width, p.Height, p.Sha256 }) };
            }
            else if (q.Kind == "exam" && ReviewQueueStore.Suggestion(target.Category!))
            {
                CheckEditor(caller);
                var access = new ExamReportStore.Access(student, q.Id, subject, q.Actor.ToString(), true);
                var draft = await reports.ReadDraftAsync(access, null, ct);
                var original = await reports.ReadDraftAsync(access, target.Revision, ct);
                context = new { published = report, original = original?.Body, latest = draft?.Number,
                    changed = report != target.Revision || report != draft?.Number };
            }
        }
        async Task<object> Apply(ReviewQueueStore.Row row)
        {
            var target = ReviewQueueStore.Target(row);
            if (work.Decision == "publish" && q.Kind == "exam" && ReviewQueueStore.Suggestion(target.Category!))
            {
                CheckEditor(caller);
                var access = new ExamReportStore.Access(student, q.Id, subject, q.Actor.ToString(), true);
                var prior = await reports.ReadDraftAsync(access, null, ct);
                if (report != target.Revision || prior == null || prior.Number != report ||
                    string.IsNullOrWhiteSpace(work.Body) || work.Body.Trim() == prior.Body.Trim() || work.Reason!.Length > 512)
                    throw new WorkConflict("Protect the latest draft. Reload the published report.");
                var saved = await reports.SaveDraftAsync(access, new(prior.Number, Guid.NewGuid(), 1, work.Body, work.Reason!), ct);
                var preview = await publications.PreviewAsync(access, ct);
                if (!preview.Ready || preview.Revision != saved.Number) throw new WorkConflict("Report validation failed.");
                var result = await publications.PublishAsync(access, new(saved.Number, report, preview.Fingerprint, Guid.NewGuid()), ct);
                return new { result.Revision, result.PublishedAt, verified = true };
            }
            if (item == null || item.ReviewStatus is not (1 or 2)) throw new WorkConflict("Invalid mistake scope.");
            if (work.Decision == "recrop" && target.Category is "crop" or "wrongCrop" && located != null &&
                work.Revision == located.Job.Version)
                return await extraction.RecropAsync(db, located, q.Actor, work, ct);
            if (work.Decision != "reject" || target.Category != "misjudged" || string.IsNullOrWhiteSpace(work.Reason))
                throw new WorkConflict("Wrong correction type.");
            if (item.SourceDetail != null && System.Text.Json.Nodes.JsonNode.Parse(item.SourceDetail)?["marking"] != null)
                throw new WorkConflict("Correct the original response through marking-submit before resolving this feedback.");
            ExamPilot.Require(settings, student, ExamPilot.Capability.Review);
            // A rejected item retains its picture, review history and question association.
            if (located != null)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM extraction_job WHERE id={located.Job.Id} FOR UPDATE", ct);
                if (!await db.ExtractionJobs.AsNoTracking().AnyAsync(x => x.Id == located.Job.Id &&
                    x.Version == located.Job.Version && x.Status == located.Job.Status, ct))
                    throw new WorkConflict("The extraction changed.");
            }
            var record = await db.MistakeItems.SingleAsync(m => m.Id == item.Id, ct);
            var old = record.ReviewStatus;
            record.ReviewStatus = (int)ReviewStatus.Rejected;
            record.ReviewerId = q.Actor.ToString();
            record.ReviewedAt = record.UpdatedAt = DateTimeOffset.UtcNow;
            db.ProcessLogs.Add(new() { Id = Guid.NewGuid(), MistakeItemId = item.Id, StudentId = student,
                Action = (int)ProcessAction.ReviewRejected, CreatedAt = DateTimeOffset.UtcNow,
                Details = JsonSerializer.Serialize(new { operation = "feedback_rejected", actor = q.Actor, previous = old,
                    task = row.Id, returnReason = work.Reason }) });
            await db.SaveChangesAsync(ct);
            if (located?.Job.Status == "Succeeded")
                await ExtractionService.ArchiveIfReviewedAsync(db, located.Job, ct);
            return new { item.Id, record.ReviewStatus, verified = true };
        }
        if (op == "resolve" && work.Decision == "confirmed")
        {
            var row = await queue.Lock(ct);
            if (row != null && row.State != "completed" && ReviewQueueStore.Target(row).Category == "mistakeAudit" &&
                (located == null || located.Job.Version != work.Revision || located.Job.Id != ReviewQueueStore.Target(row).Job ||
                 located.Target.ItemId != q.Id || item?.ReviewStatus != (int)ReviewStatus.Confirmed))
                throw new WorkConflict("The audited picture changed.");
        }
        var result = await queue.Execute(op, subject, revision, ct, Apply, context,
            canStart: item == null && pages.All(p => p.EditToken == null));
        return Results.Json(new { data = result, images });
    }

    private void CheckEditor(string caller)
    {
        if (caller != settings["Emenda:ExamReports:EvidenceCaller"])
            throw new WorkConflict("Report access denied.");
    }
}
