using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Mcp;

internal sealed class ExamReviewHandler(MistakeDbContext db, ExtractionService extraction,
    IMistakeDomainService mistakes, IConfiguration config) : IExamHandler
{
    public IReadOnlyCollection<string> Operations =>
        ["get_exam_review", "review_exam_mistake", "confirm_exam_mistakes"];

    public bool Authorized(ExamDelegation call)
    {
        if (call.Actor == Guid.Empty || call.Grant == Guid.Empty || !Operations.Contains(call.Operation)) return false;
        var grants = config.GetSection($"Emenda:Mcp:Reviewers:{call.Actor:D}:{call.Subject}").Get<string[]>() ?? [];
        return grants.Contains(call.Operation, StringComparer.Ordinal);
    }

    internal sealed record Pair(Guid QuestionId, Guid ItemId, string PictureSha256);
    internal sealed record Decision(int ExpectedVersion, string Scope, string DecisionType, List<Pair> Pairs,
        string? Reason = null, int Limit = 10);
    private sealed record Read(int Page = 1, int? ExpectedVersion = null, Guid? QuestionId = null, Guid? ItemId = null);
    private sealed record Entry(ExtractionQuestionView View, MistakeItemEntity Item)
    {
        internal bool Ambiguous => View.Question.Outcome == "unknown" || View.ImageWarning != null ||
            View.Supplement != null || string.IsNullOrWhiteSpace(View.Question.StudentAnswer) ||
            string.IsNullOrWhiteSpace(View.Question.ReferenceAnswer) || string.IsNullOrWhiteSpace(View.Question.Evidence) ||
            string.IsNullOrWhiteSpace(View.Question.Explanation);
        internal bool Pending => Item.ReviewStatus == (int)ReviewStatus.PendingReview;
    }

    internal static Decision Validate(JsonElement payload, bool batch)
    {
        var d = payload.Read<Decision>();
        if (d.ExpectedVersion < 1 || d.Scope != "selected" || d.DecisionType is not ("confirm" or "reject") ||
            d.Pairs is not { Count: > 0 and <= 100 } || d.Limit is < 1 or > 20 ||
            batch && d.DecisionType != "confirm" || !batch && d.Pairs.Count != 1 ||
            d.DecisionType == "reject" && (string.IsNullOrWhiteSpace(d.Reason) || d.Reason.Length > 500) ||
            d.Pairs.Any(p => p == null || p.ItemId == Guid.Empty || p.QuestionId == Guid.Empty ||
                p.PictureSha256 is not { Length: 64 } || !p.PictureSha256.All(char.IsAsciiHexDigitLower)) ||
            d.Pairs.DistinctBy(p => p.ItemId).Count() != d.Pairs.Count ||
            d.Pairs.DistinctBy(p => p.QuestionId).Count() != d.Pairs.Count)
            throw new ExtractionException("invalid_review_scope");
        return d;
    }

    public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
    {
        if (!Authorized(call)) throw new ExtractionException("review_denied", 403);
        var access = new ExtractionAccess(call.Caller, call.Actor.ToString());
        var read = call.Operation == "get_exam_review";
        var input = read ? payload.Read<Read>() : null;
        var decision = read ? null : Validate(payload, call.Operation == "confirm_exam_mistakes");
        await using var tx = read ? await db.Database.BeginTransactionAsync(ct) : null;
        var (job, snapshot) = await ExtractionService.LockExamReviewAsync(db, access, call.Student,
            call.Exam, call.Subject, !read, ct);
        if ((input?.ExpectedVersion ?? decision?.ExpectedVersion) is int expected && job.Version != expected)
            throw new ExtractionException("version_conflict", 409);

        var entries = await EntriesAsync(call, job.Id, snapshot, ct);
        if (input != null)
        {
            var result = await InspectAsync(access, job, entries, input, ct);
            await tx!.CommitAsync(ct);
            return result;
        }

        var approved = decision!;
        var selected = new List<Entry>();
        foreach (var pair in approved.Pairs)
        {
            var entry = Find(entries, pair.QuestionId, pair.ItemId);
            if (!entry.Pending) throw new ExtractionException("review_conflict", 409);
            if (entry.View.PrimaryImage?.Sha256 != pair.PictureSha256)
                throw new ExtractionException("picture_conflict", 409);
            await PictureAsync(access, job, entry, ct);
            selected.Add(entry);
        }

        var status = approved.DecisionType == "confirm" ? ReviewStatus.Confirmed : ReviewStatus.Rejected;
        var completed = new List<Guid>();
        foreach (var entry in selected.Where(e => !e.Ambiguous).Take(approved.Limit))
        {
            ct.ThrowIfCancellationRequested();
            var request = new ExtractionReviewRequest(job.Version, entry.Item.Id, (int)status, access.Actor,
                status == ReviewStatus.Rejected ? approved.Reason : null);
            await ExtractionService.ApplyReviewAsync(db, job, snapshot, entry.View.Question.Id, request,
                access.Actor, mistakes, ct);
            completed.Add(entry.Item.Id);
        }
        var archived = completed.Count > 0 && await ExtractionService.ArchiveIfReviewedAsync(db, job, ct);
        return new
        {
            version = job.Version, archived, completed,
            pending = entries.Count(e => e.Pending) - completed.Count,
            decisions = selected.Select(e => new
            {
                questionId = e.View.Question.Id, itemId = e.Item.Id,
                outcome = completed.Contains(e.Item.Id) ? approved.DecisionType : e.Ambiguous ? "ambiguous" : "pending"
            }).ToArray()
        };
    }

    private async Task<List<Entry>> EntriesAsync(ExamDelegation call, Guid job, ExtractionSnapshot snapshot, CancellationToken ct)
    {
        var active = await db.ExtractionQuestions.AsNoTracking().Where(q => q.JobId == job && q.Active)
            .ToDictionaryAsync(q => q.Id, ct);
        var items = await db.MistakeItems.FromSqlInterpolated($"""
            SELECT * FROM mistake_item WHERE student_id={call.Student} AND source_exam_id={call.Exam}
              AND subject={call.Subject} AND source_upload_id={($"extract:{job:N}")} ORDER BY id FOR UPDATE
            """).AsNoTracking().ToDictionaryAsync(i => i.Id, ct);
        var entries = new List<Entry>();
        foreach (var view in snapshot.Questions.Where(v => v.ItemId != null && !v.ItemDeleted && Rules.Collected(v.Question)))
        {
            if (view.Question.Subject != call.Subject || !active.TryGetValue(view.Question.Id, out var row) ||
                row.ItemId != view.ItemId || !items.TryGetValue(view.ItemId!.Value, out var item))
                throw new ExtractionException("item_binding_conflict", 409);
            if (item.ReviewStatus == (int)ReviewStatus.PendingReview && !MatchesEvidence(item, view.Question))
                throw new ExtractionException("evidence_changed", 409);
            entries.Add(new(view, item));
        }
        return entries;
    }

    private static bool MatchesEvidence(MistakeItemEntity item, ExtractionQuestionDraft question)
    {
        using var source = JsonDocument.Parse(item.SourceDetail ?? "{}");
        using var content = JsonDocument.Parse(item.Content);
        string? Field(string name) => content.RootElement.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return source.RootElement.TryGetProperty("questionId", out var id) && id.ValueKind == JsonValueKind.String &&
            id.TryGetGuid(out var key) && key == question.Id && Field("statement") == question.Statement &&
            Field("studentAnswer") == question.StudentAnswer && Field("referenceAnswer") == question.ReferenceAnswer &&
            Field("explanation") == question.Explanation && Field("evidence") == question.Evidence;
    }

    private static Entry Find(List<Entry> entries, Guid question, Guid item) =>
        entries.SingleOrDefault(e => e.View.Question.Id == question && e.Item.Id == item)
            ?? throw new ExtractionException("item_binding_conflict", 409);

    private async Task<byte[]> PictureAsync(ExtractionAccess access, ExtractionJobEntity job, Entry entry, CancellationToken ct)
    {
        if (entry.View.PrimaryImage is not { } image || entry.View.Images.Count != 0 ||
            entry.Item.SourceRegions.Count != 1 || entry.Item.SourceRegions[0].SourceImagePath != image.Path)
            throw new ExtractionException("picture_not_ready", 409);
        try
        {
            var picture = await extraction.ReadCropAsync(access, job.Id, entry.View.Question.Id, job.Version, 0, ct);
            if (picture.ContentType == "image/png" && ExamDelegation.Hash(picture.Bytes) == image.Sha256)
                return picture.Bytes;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { throw new ExtractionException("picture_not_ready", 409); }
        throw new ExtractionException("picture_not_ready", 409);
    }

    private async Task<object> InspectAsync(ExtractionAccess access, ExtractionJobEntity job, List<Entry> entries,
        Read input, CancellationToken ct)
    {
        if (input.QuestionId.HasValue || input.ItemId.HasValue)
        {
            if (input.ExpectedVersion == null || input.QuestionId is not Guid q || input.ItemId is not Guid id)
                throw new ExtractionException("invalid_review_scope");
            var item = Find(entries, q, id);
            if (!item.Pending) throw new ExtractionException("review_conflict", 409);
            var bytes = await PictureAsync(access, job, item, ct);
            var question = item.View.Question;
            return new ExamImage(new { version = job.Version, questionId = q, itemId = id, item.Ambiguous,
                question.Statement, question.StudentAnswer, question.ReferenceAnswer, question.Evidence,
                question.Explanation, question.Outcome, pictureSha256 = ExamDelegation.Hash(bytes) }, bytes, "image/png");
        }
        if (input.Page is < 1 or > 100000) throw new ExtractionException("invalid_page");
        return new { version = job.Version, archived = job.Status == "Archived", pending = entries.Count(e => e.Pending),
            hasMore = entries.Count > input.Page * 20,
            items = entries.Skip((input.Page - 1) * 20).Take(20).Select(e => new
            {
                questionId = e.View.Question.Id, itemId = e.Item.Id, e.Ambiguous,
                status = ((ReviewStatus)e.Item.ReviewStatus).ToString()
            }).ToArray() };
    }
}
