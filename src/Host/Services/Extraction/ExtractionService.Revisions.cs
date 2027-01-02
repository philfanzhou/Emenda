using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Service.Dtos;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private sealed record AnalysisRevision(Guid RequestKey, int ExpectedVersion, string Reason,
        List<ExtractionQuestionDraft> Questions, string Hash, string Model);

    /// <summary>
    /// Emenda: the preconditions every revision request shares before it may publish: the job is idle,
    /// the request key is unused, required analysis is enabled, the expected version is current, no supplement awaits
    /// orientation and the job has succeeded. Returns the job's current snapshot.
    /// </summary>
    private async Task<ExtractionSnapshot> RequireRevisionReadyAsync(MistakeDbContext db, Guid id, ExtractionJobEntity job,
        Guid requestKey, int expectedVersion, Guid? executing, CancellationToken ct, bool requiresAnalysis = true)
    {
        await RequireIdleAsync(db, id, ct, executing);
        await EnsureKeyAvailableAsync(db, id, requestKey, ct);
        if (requiresAnalysis && !options.Value.IsConfigured) throw new ExtractionException("extraction_disabled", 503);
        if (job.Version != expectedVersion) throw new ExtractionException("version_conflict", 409);
        await RequireOrientedSupplementsAsync(db, id, ct);
        if (job.Status != "Succeeded") throw new ExtractionException("processing_in_progress", 409);
        return await CurrentSnapshotAsync(db, job, ct);
    }

    private async Task<ExtractionJobView> ReviseCoreAsync(ExtractionAccess access, Guid id,
        AnalysisRevision request, Guid? questionId, CancellationToken ct, Guid? proposalId = null,
        List<(Guid QuestionId, Guid ItemId)>? targets = null, Guid? executing = null, IReadOnlySet<Guid>? retainedQuestions = null)
    {
        var hash = request.Hash;
        await using var jobLock = await SerializeJobAsync(id, ct);
        List<ExtractionQuestionDraft> drafts;
        ExtractionJobEntity initial;
        ExtractionSnapshot prior;
        await using (var db = Open())
        {
            initial = await FindAsync(db, access, id, ct);
            var replay = await db.ExtractionRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.JobId == id && r.RequestKey == request.RequestKey, ct);
            if (replay is not null)
            {
                if (replay.PayloadHash != hash) throw new ExtractionException("request_payload_conflict", 409);
                return await ViewAsync(db, initial, replay.Version, ct);
            }
            await EnsureKeyAvailableAsync(db, id, request.RequestKey, ct);
            if (initial.Version != request.ExpectedVersion) throw new ExtractionException("version_conflict", 409);
            if (initial.Status is not ("Succeeded" or "Failed")) throw new ExtractionException("processing_in_progress", 409);
            prior = await CurrentSnapshotAsync(db, initial, ct);
            if (proposalId is { } candidate)
                drafts = await ProposalRevisionAsync(db, id, initial.Version, prior, candidate, ct);
            else
            {
                if (questionId.HasValue && !prior.Questions.Any(q => q.Question.Id == questionId))
                    throw new ExtractionException("not_found", 404);
                drafts = questionId.HasValue
                    ? prior.Questions.Select(q => q.Question.Id == questionId ? request.Questions.Single() : q.Question).ToList()
                    : request.Questions;
                if (retainedQuestions is null)
                {
                    // A partial revision may omit the existing grade.
                    var priorGrades = prior.Questions.ToDictionary(q => q.Question.Id, q => q.Question.Grade);
                    drafts = drafts.Select(q => q is not null && q.Grade is null && priorGrades.GetValueOrDefault(q.Id) is { } grade
                        ? q with { Grade = grade } : q!).ToList();
                }
            }
            if (!questionId.HasValue && retainedQuestions is null)
            {
                // A whole-worksheet result may omit dismissed questions.
                var supplied = drafts.Where(q => q is not null).Select(q => q.Id).ToHashSet();
                drafts = drafts.Concat(prior.Questions.Where(q => q.Question.Dismissed && !supplied.Contains(q.Question.Id))
                    .Select(q => q.Question)).ToList();
            }
            Rules.ValidateQuestions(drafts, Sources(initial), automatic: false);
            var dismissed = prior.Questions.Where(q => q.Question.Dismissed).Select(q => q.Question.Id).ToHashSet();
            if (drafts.Any(q => q.Dismissed && !dismissed.Contains(q.Id)))
                throw new ExtractionException("invalid_questions");
        }
        var snapshot = await BuildSnapshotAsync(id, request.RequestKey, drafts, Sources(initial), prior, ct, retainedQuestions);
        await using var publish = Open();
        await using var tx = await publish.Database.BeginTransactionAsync(ct);
        await LockAsync(publish, id.ToString(), ct);
        var current = await FindAsync(publish, access, id, ct);
        var accepted = await publish.ExtractionRevisions.SingleOrDefaultAsync(r => r.JobId == id && r.RequestKey == request.RequestKey, ct);
        if (accepted is not null)
        {
            if (accepted.PayloadHash != hash) throw new ExtractionException("request_payload_conflict", 409);
            return await ViewAsync(publish, current, accepted.Version, ct);
        }
        await RequireIdleAsync(publish, id, ct, executing);
        if (current.Version != request.ExpectedVersion || current.Status is not ("Succeeded" or "Failed"))
            throw new ExtractionException("version_conflict", 409);
        // Recheck the live binding under the job lock after model inference.
        foreach (var (target, item) in targets ?? [])
            await RequireActiveItemAsync(publish, current, prior, target, item, ct);
        await PublishRevisionAsync(publish, current, snapshot, prior, request.RequestKey, hash,
            access.Actor, request.Reason, request.Model, ct, adjustedQuestionId: questionId, retainedQuestions: retainedQuestions);
        if (proposalId.HasValue)
            await publish.ExtractionProposals.Where(p => p.Id == proposalId && p.JobId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "Accepted"), ct);
        await tx.CommitAsync(ct);
        return await ViewAsync(publish, current, null, ct);
    }

    private static List<SourceRegionEntry> PublishedRegions(ExtractionQuestionView question) =>
        question.PrimaryImage is { } primary ? [new() { SourceImagePath = primary.Path }]
            : question.Images.Select(i => new SourceRegionEntry { SourceImagePath = i.Path }).ToList();

    private static async Task PublishRevisionAsync(MistakeDbContext db, ExtractionJobEntity job,
        ExtractionSnapshot snapshot, ExtractionSnapshot? prior, Guid requestKey, string payloadHash,
        string actor, string reason, string model, CancellationToken ct, Guid? adjustedQuestionId = null, bool geometryOnly = false,
        IReadOnlySet<Guid>? retainedQuestions = null, ExtractionQuestionView? withdrawal = null, Origin? markingOrigin = null)
    {
        var now = await NowAsync(db, ct);
        var current = await db.ExtractionQuestions.Where(q => q.JobId == job.Id).ToListAsync(ct);
        var incomingIds = snapshot.Questions.Select(q => q.Question.Id).ToArray();
        if (await db.ExtractionQuestions.AnyAsync(q => incomingIds.Contains(q.Id) && q.JobId != job.Id, ct))
            throw new ExtractionException("question_source_conflict", 409);
        var itemIds = current.Where(q => q.ItemId.HasValue).Select(q => q.ItemId!.Value).ToArray();
        var items = await db.MistakeItems.FromSqlInterpolated(
            $"SELECT * FROM mistake_item_images WHERE id = ANY({itemIds}) ORDER BY id FOR UPDATE").ToDictionaryAsync(i => i.Id, ct);
        // Historical jobs shared by multiple archives have no unique source exam.
        var examId = await db.Database.SqlQuery<Guid?>($"""
            SELECT CASE WHEN count(*) = 1 THEN (array_agg(id))[1] END AS "Value"
            FROM student_exam WHERE student_id={job.StudentId} AND analysis_job={job.Id}
            """).SingleAsync(ct);
        var worksheetId = await db.Database.SqlQuery<Guid?>($"""
            SELECT id AS "Value" FROM student_worksheet
            WHERE student_id={job.StudentId} AND caller={job.Caller} AND analysis_job={job.Id}
            """).SingleOrDefaultAsync(ct);
        if (examId.HasValue && worksheetId.HasValue)
            throw new ExtractionException("question_source_conflict", 409);
        var materialId = markingOrigin?.Id ?? examId ?? worksheetId;
        var kind = markingOrigin?.Kind ?? (examId.HasValue ? "exam" : "worksheet");
        var matches = materialId is Guid material && job.Version == 0
            ? await SharedMatchesAsync(db, job, snapshot, kind, material, ct) : [];
        var admissions = new List<(Guid Question, MistakeItemEntity Item)>();
        var withdrawn = new List<MistakeItemEntity>();
        var published = new List<ExtractionQuestionView>();
        foreach (var proposed in snapshot.Questions)
        {
            var row = current.SingleOrDefault(q => q.Id == proposed.Question.Id);
            if (row is null)
            {
                row = new() { Id = proposed.Question.Id, JobId = job.Id, Active = true };
                db.ExtractionQuestions.Add(row);
            }
            var old = prior?.Questions.SingleOrDefault(q => q.Question.Id == proposed.Question.Id);
            var changed = old is null || !row.Active || Payload.HashJson(old.Question) != Payload.HashJson(proposed.Question);
            row.Active = true;
            MistakeItemEntity? item = row.ItemId is { } itemId ? items.GetValueOrDefault(itemId) : null;
            if (item != null && item.SourceUploadId != $"extract:{job.Id:N}")
            {
                // A secondary extraction owns its snapshot and crops, never the canonical item.
                published.Add(proposed with { ItemId = item.Id, ItemDeleted = false });
                continue;
            }
            if (geometryOnly && old is not null)
            {
                // Marking sync updates the educational fields after publishing this revision.
                if (item != null && model == "marking" && reason == "sync" && !Rules.Collected(proposed.Question))
                    withdrawn.Add(item);
                // A turned page redraws the question's picture; the item shows the redrawn one.
                if (item is not null && (old.PrimaryImage?.Path != proposed.PrimaryImage?.Path || !old.Images.SequenceEqual(proposed.Images)))
                {
                    item.SourceRegions = PublishedRegions(proposed);
                    item.UpdatedAt = now;
                }
                published.Add(proposed with { ItemId = row.ItemId, ItemDeleted = row.ItemId.HasValue && item is null });
                continue;
            }
            if (retainedQuestions?.Contains(row.Id) == true)
            {
                published.Add(proposed);
                continue;
            }
            var collected = Rules.Collected(proposed.Question);
            if (matches.TryGetValue(row.Id, out var match) && row.ItemId is null)
            {
                if (match.Item == null && collected && markingOrigin == null && actor == "automatic")
                {
                    // An explicit correct answer in the complete exam takes precedence.
                    published.Add(proposed with { ItemId = null });
                    continue;
                }
                if (match.Item is { } shared && (collected && proposed.HasImage() ||
                    kind == "exam" && proposed.Question.Outcome == "correct"))
                {
                    var origin = markingOrigin ?? new Origin(kind, materialId!.Value, row.Id, job.Id);
                    var preferExam = kind == "exam" && !match.Protected;
                    LinkOrigin(shared, origin, preferExam && collected, proposed, job.Version + 1, now);
                    if (preferExam && collected)
                    {
                        // Retarget the one outstanding audit. A lease for the previous crop
                        // cannot resolve the new exam evidence.
                        await db.Database.ExecuteSqlInterpolatedAsync($"""
                            UPDATE review_task SET state='pending', lease=NULL, holder=NULL, due=now(),
                                version={requestKey.ToString("N")}, attempts=0, result=NULL,
                                payload=payload || jsonb_build_object('job',{job.Id},'question',{row.Id},'revision',{job.Version + 1})
                            WHERE owner={job.Caller["caller:".Length..]} AND student_id={job.StudentId}
                                AND kind='mistake' AND source_id={shared.Id} AND payload->>'category'='mistakeAudit'
                                AND state IN ('pending','processing','retrying','waiting_evidence')
                            """, ct);
                    }
                    if (preferExam && !collected)
                    {
                        shared.WithdrawnAt = now;
                        withdrawn.Add(shared);
                    }
                    row.ItemId = shared.Id;
                    published.Add(proposed with { ItemId = shared.Id, ItemDeleted = false });
                    continue;
                }
            }
            if (collected && row.ItemId is null && proposed.HasImage())
            {
                item = new() { Id = Guid.NewGuid(), StudentId = job.StudentId, Subject = proposed.Question.Subject,
                    MaterialKind = examId.HasValue ? "exam" : worksheetId.HasValue ? "worksheet" : null,
                    MaterialId = examId ?? worksheetId,
                    MaterialQuestionId = examId.HasValue || worksheetId.HasValue ? row.Id : null,
                    SourceExamId = examId, Grade = proposed.Question.Grade ?? job.Grade ?? 0, SourceUploadId = $"extract:{job.Id:N}",
                    SourceDetail = Payload.Serialize(new { questionId = row.Id }),
                    SourceRegions = PublishedRegions(proposed),
                    CreatedAt = now };
                MistakeSource.SetAnalysis(item, SerializeAnalysis(proposed.Question, job.Version + 1));
                row.ItemId = item.Id;
                db.MistakeItems.Add(item);
                // The review API addresses learners by canonical, non-empty UUID.
                // A legacy external ID could never claim or complete this task.
                if (Guid.TryParseExact(job.StudentId, "D", out var learner) && learner != Guid.Empty &&
                    learner.ToString("D") == job.StudentId)
                    admissions.Add((row.Id, item));
                db.ProcessLogs.Add(new() { Id = Guid.NewGuid(), MistakeItemId = item.Id, StudentId = job.StudentId,
                    Action = (int)ProcessAction.Created, CreatedAt = now,
                    Details = Payload.Serialize(new { operation = "extraction_created", actor, reason, jobId = job.Id,
                        version = job.Version + 1, questionId = row.Id }) });
            }
            else if (item is not null && changed)
            {
                RetainBeforeCorrection(db, item, actor, reason, job.Version + 1, now);
                item.Subject = proposed.Question.Subject;
                item.Grade = proposed.Question.Grade ?? item.Grade;
                item.SourceRegions = PublishedRegions(proposed);
                item.WithdrawnAt = collected ? null : now;
                if (!collected) withdrawn.Add(item);
                MistakeSource.SetAnalysis(item, collected
                    ? SerializeAnalysis(proposed.Question, job.Version + 1) : null);
                // A single-question AI adjustment revises the analysis of the same mistake.
                if (row.Id != adjustedQuestionId) item.RootCause = null;
                item.UpdatedAt = now;
            }
            else if (item is not null && proposed.PrimaryImage is { } picture && old?.PrimaryImage?.Path != picture.Path)
            {
                // Unchanged content drawn again from changed originals: the item follows its picture.
                item.SourceRegions = PublishedRegions(proposed);
                item.UpdatedAt = now;
            }
            published.Add(proposed with { ItemId = row.ItemId, ItemDeleted = row.ItemId.HasValue && item is null });
        }
        foreach (var removed in current.Where(q => q.Active && !incomingIds.Contains(q.Id)))
        {
            removed.Active = false;
            if (removed.ItemId is not { } id) continue;
            var item = items.GetValueOrDefault(id);
            if (item is null || item.SourceUploadId != $"extract:{job.Id:N}") continue;
            RetainBeforeCorrection(db, item, actor, reason, job.Version + 1, now);
            item.SourceRegions = [];
            item.WithdrawnAt = now;
            withdrawn.Add(item);
            MistakeSource.SetAnalysis(item, null);
            item.RootCause = null;
            item.UpdatedAt = now;
        }
        db.ExtractionRevisions.Add(new() { JobId = job.Id, Version = job.Version + 1, RequestKey = requestKey,
            PayloadHash = payloadHash, SnapshotJson = Payload.Serialize(new ExtractionSnapshot(published)),
            WithdrawalJson = withdrawal is null ? null : Payload.Serialize(withdrawal),
            Actor = actor, Reason = reason, Model = model, CreatedAt = now });
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_revision SET snapshot_json='{{\"questions\":[]}}'::jsonb WHERE job_id={job.Id}", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_proposal SET status='Expired',request_json=NULL,result_json=NULL,owner=NULL,lease_until=NULL WHERE job_id={job.Id} AND status IN ('Generating','Pending')", ct);
        var previousPaths = prior?.Questions.SelectMany(q => q.StoredImagePaths()).ToArray() ?? [];
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_object SET legacy=false WHERE job_id={job.Id} AND path=ANY({previousPaths})", ct);
        var withdrawalPaths = await WithdrawalPathsAsync(db, job.Id, ct);
        if (withdrawal is not null) withdrawalPaths.AddRange(withdrawal.StoredImagePaths());
        var currentPaths = published.SelectMany(q => q.StoredImagePaths()).Concat(SourceAndAnalysisPaths(job)).Concat(withdrawalPaths).Distinct().ToArray();
        await ImageVariantSchema.EnqueueAsync(db, published.SelectMany(q => q.StoredImagePaths()).Except(previousPaths), ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_object SET pending=NOT(path=ANY({currentPaths})),next_attempt=clock_timestamp() WHERE job_id={job.Id} AND NOT legacy", ct);
        job.CandidateJson = null;
        job.LayoutJson = "[]";
        job.Version++;
        job.Status = "Succeeded";
        job.ErrorCode = null;
        job.OwnerId = null;
        job.LeaseUntil = null;
        job.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await PreserveWorksheetSummaryAsync(db, job, ct);
        // All entry points publish the item and its one audit in the caller's transaction.
        // Revisions of existing identities, recrops and request replays never enqueue another.
        // Administrator-owned imports have no delegated learner grant.
        if (!job.Caller.StartsWith("caller:", StringComparison.Ordinal)) return;
        var caller = job.Caller["caller:".Length..];
        foreach (var (id, item) in admissions)
        {
            var task = Payload.Identity($"mistake-audit:{id:N}:{item.Id:N}");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                VALUES ({task},{caller},{job.StudentId},{item.Subject},'mistake',{item.Id},{requestKey.ToString("N")},
                    'pending',now(),0,jsonb_build_object('category','mistakeAudit','question',{id},
                    'job',{job.Id},'revision',{job.Version}),now())
                """, ct);
        }
        foreach (var item in withdrawn)
            await CloseWithdrawnWorkAsync(db, caller, job.StudentId, item.Id, job.Version, Guid.Empty, ct);
    }

    // Leave the feedback ticket that triggered this withdrawal to the queue's receipt writer.
    internal static Task CloseWithdrawnWorkAsync(MistakeDbContext db, string caller, string student,
        Guid item, int revision, Guid resolving, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE review_task SET state=CASE WHEN payload->>'category'='mistakeAudit' THEN 'completed' ELSE 'superseded' END,lease=NULL,
                result=CASE WHEN payload->>'category'='mistakeAudit'
                    THEN jsonb_build_object('outcome','rejected','verified',true,'revision',{revision})
                    ELSE jsonb_build_object('state','superseded','decision','superseded',
                        'reason','Source no longer qualifies as a mistake.','verified',true) END
            WHERE owner={caller} AND student_id={student} AND kind='mistake' AND source_id={item}
              AND id <> {resolving} AND state IN ('pending','processing','retrying','waiting_evidence')
            """, ct);

    private static string SerializeAnalysis(ExtractionQuestionDraft question, int version) =>
        Payload.Serialize(new MistakeAnalysisSnapshotDto(question.Statement, question.StudentAnswer,
            question.ReferenceAnswer, question.Explanation, question.Evidence, version));

    private static void RetainBeforeCorrection(MistakeDbContext db, MistakeItemEntity item, string actor,
        string reason, int version, DateTimeOffset now) => db.ProcessLogs.Add(new()
        {
            Id = Guid.NewGuid(), MistakeItemId = item.Id, StudentId = item.StudentId,
            Action = (int)ProcessAction.Analyzed, CreatedAt = now,
            Details = Payload.Serialize(new { operation = "extraction_corrected", actor, reason, version,
                previous = new { item.Subject, item.WithdrawnAt, item.RootCause } })
        });
}
