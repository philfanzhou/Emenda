using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Service.Intake;
using Emenda.Service.Dtos;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal async Task<ReviewMistakeItemResponse> ReviewAsync(ExtractionAccess access, Guid id, Guid questionId,
        ExtractionReviewRequest request, string reviewer, MistakeDbContext db, IMistakeDomainService mistakes, CancellationToken ct)
    {
        await using var storage = await SerializeJobAsync(id, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var job = await FindAsync(db, access, id, ct);
        await LockForDeletionAsync(db, job, ct);
        await db.Entry(job).ReloadAsync(ct);
        if (db.Entry(job).State == EntityState.Detached) throw new ExtractionException("not_found", 404);
        await RequireIdleAsync(db, id, ct);
        if (job.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
        var snapshot = await CurrentSnapshotAsync(db, job, ct);
        var question = snapshot.Questions.SingleOrDefault(view => view.Question.Id == questionId);
        if (question is null || question.ItemDeleted || question.ItemId != request.ItemId)
            throw new ExtractionException("question_not_found", 404);
        // A correct question the user asked to collect is confirmed like a mistake; its judgment stays correct.
        if (!Rules.Collected(question.Question)) throw new ExtractionException("review_conflict", 409);
        var item = await mistakes.GetMistakeItemAsync(request.ItemId);
        if (item is null) throw new ExtractionException("question_not_found", 404);
        if (item.StudentId != job.StudentId || item.SourceUploadId != $"extract:{job.Id:N}" ||
            item.Subject != question.Question.Subject ||
            !await db.ExtractionQuestions.AnyAsync(q => q.JobId == id && q.Id == questionId && q.ItemId == item.Id && q.Active, ct))
            throw new ExtractionException("item_binding_conflict", 409);
        if (item.ReviewStatus != (int)ReviewStatus.PendingReview) throw new ExtractionException("review_conflict", 409);
        try
        {
            item = await mistakes.ReviewMistakeItemAsync(item.Id, request.ReviewStatus, reviewer, item.RootCause)
                ?? throw new ExtractionException("question_not_found", 404);
        }
        catch (MistakeValidationException) { throw new ExtractionException("review_conflict", 409); }
        if (request.ReviewStatus == (int)ReviewStatus.Rejected)
        {
            // The domain's new review log is tracked in this same scoped context and transaction.
            var reviewLog = db.ProcessLogs.Local.Single(log => log.MistakeItemId == item.Id && log.Action == (int)ProcessAction.ReviewRejected);
            reviewLog.Details = JsonSerializer.Serialize(new { operation = "extraction_review_rejected",
                version = job.Version, actor = reviewer, returnReason = request.ReturnReason });
            await db.SaveChangesAsync(ct);
        }
        var deleted = false;
        if (request.ReviewStatus == (int)ReviewStatus.Confirmed)
        {
            var ids = snapshot.Questions.Where(q => !q.ItemDeleted && Rules.Collected(q.Question))
                .Select(q => q.ItemId).ToArray();
            var confirmed = await db.MistakeItems.CountAsync(i => ids.Contains(i.Id)
                && i.ReviewStatus == (int)ReviewStatus.Confirmed, ct);
            if (confirmed == ids.Length)
            {
                await InventoryObjectsAsync(db, id, ct);
                await DeleteJobRowsAsync(db, job, ct);
                deleted = true;
            }
        }
        await transaction.CommitAsync(ct);
        return new ReviewMistakeItemResponse { Success = true, JobDeleted = deleted, StudentId = job.StudentId, SourceUploadId = $"extract:{job.Id:N}" };
    }
}
