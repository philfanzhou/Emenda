using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    // Internal source keys cannot be supplied to the ordinary extraction intake.
    private const string MarkingPrefix = "images-manual:marking:";
    internal sealed record MarkingImage(Guid SourceId, byte[] Bytes);
    internal sealed record MarkedAnswer(Guid EvidenceId, string Ref, string Judgement, string? StudentAnswer,
        string? ReferenceAnswer, string? Reason, JsonElement? Basis);
    internal sealed record MarkedQuestion(Guid Id, bool? ContextMissing, string? Statement, MarkedAnswer[] Answers);
    internal sealed record Admission(Guid[]? Ids, Guid RequestId, string? Snapshot, int Subject, MarkedQuestion? Question,
        List<ExtractionRegion>? Regions, ExtractionComposition? Composition, MarkingImage[]? Images, int Revision = 1, int? Grade = null);

    internal static Guid LinkId(string caller, Guid student, string kind, Guid material, Guid question) =>
        Payload.Identity($"marking:{caller}:{student:N}:{kind}:{material:N}:{question:N}");

    // A material can carry a completed extraction independently of a marking admission.
    // Only use the owning archive and immutable page provenance, never a client-provided item ID.
    private static async Task<Guid[]> MaterialQuestionsAsync(MistakeDbContext db, string caller,
        MaterialReview.Input scope, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0 || scope.Kind is not ("worksheet" or "exam")) return [];
        var student = scope.Student.ToString();
        var owner = "caller:" + caller;
        var linked = await db.Database.SqlQuery<Guid>($"""
            WITH archive AS (
                SELECT analysis_job FROM student_exam WHERE {scope.Kind}='exam'
                    AND id={scope.Id} AND student_id={student} AND subject=ANY({scope.Subjects})
                UNION ALL
                SELECT analysis_job FROM student_worksheet WHERE {scope.Kind}='worksheet'
                    AND id={scope.Id} AND student_id={student} AND caller={owner}
            )
            SELECT q.id AS "Value" FROM archive h
            JOIN extraction_job j ON j.id=h.analysis_job AND j.student_id={student} AND j.caller={owner}
            JOIN extraction_question q ON q.job_id=j.id AND q.active AND q.id=ANY({ids})
            JOIN mistake_item m ON m.id=q.item_id AND m.student_id={student}
                AND m.source_caller={caller} AND m.subject=ANY({scope.Subjects})
            """).ToArrayAsync(ct);
        if (scope.Kind != "worksheet" || linked.Length == ids.Length) return linked;
        var requested = ids.Select(i => i.ToString()).ToArray();
        var recovered = await db.Database.SqlQuery<string>($"""
            SELECT r->>'questionId' AS "Value" FROM student_worksheet h
            JOIN student_material_annotation a ON a.student_id=h.student_id AND a.caller={caller}
                AND a.source_kind='worksheet' AND a.source_id=h.id AND a.source_image_key=h.pages[a.position]::text
            CROSS JOIN LATERAL jsonb_array_elements(a.document_json->'recovery'->'items') r
            JOIN mistake_item m ON m.student_id=h.student_id AND m.id::text=r->>'itemId'
                AND (m.source_caller={caller} OR m.source_caller IS NULL) AND m.subject=ANY({scope.Subjects})
            WHERE h.id={scope.Id} AND h.student_id={student} AND h.caller={owner}
                AND r->>'kind'='worksheet' AND r->>'id'=h.id::text AND r->>'questionId'=ANY({requested})
            """).ToArrayAsync(ct);
        return linked.Union(recovered.Select(Guid.Parse)).ToArray();
    }

    internal async Task<IResult> MarkingAsync(string caller, MaterialReview.Input scope, string op, Admission input, CancellationToken ct)
    {
        var student = scope.Student.ToString();
        var actor = scope.Actor.ToString();
        var owner = "caller:" + caller;
        Guid Link(Guid id) => LinkId(caller, scope.Student, scope.Kind, scope.Id, id);
        await using var db = Open();
        if (op == "admitted")
        {
            if (input.Ids is not { Length: <= 1000 } ids) return Results.BadRequest();
            var keys = ids.Distinct().ToDictionary(Link);
            var links = keys.Keys.ToArray();
            var found = await (from q in db.ExtractionQuestions
                               join j in db.ExtractionJobs on q.JobId equals j.Id
                               where links.Contains(q.Id) && j.StudentId == student && j.Caller == owner &&
                                   j.SourceKey.StartsWith(MarkingPrefix) && q.ItemId != null
                               select q.Id).ToArrayAsync(ct);
            var existing = await MaterialQuestionsAsync(db, caller, scope, ids, ct);
            return Results.Json(new { ids = found.Select(k => keys[k]).Union(existing) });
        }
        if (input.Question is not { Answers: { Length: > 0 } } question || question.Id == Guid.Empty ||
            input.Grade is < 1 or > 12 || input.Revision < 1 || input.RequestId == Guid.Empty || !scope.Subjects.Contains(input.Subject) || string.IsNullOrWhiteSpace(input.Snapshot))
            return Results.BadRequest();
        if (question.Answers.Any(a => a == null || a.EvidenceId == Guid.Empty ||
            a.Judgement is not ("correct" or "wrong" or "missing" or "incomplete" or "unclear")) ||
            question.Answers.DistinctBy(a => a.EvidenceId).Count() != question.Answers.Length)
            return Results.BadRequest();
        var id = Link(question.Id);
        var sourceKey = MarkingPrefix + id.ToString("N");
        var eligible = question.ContextMissing == false && question.Answers.Any(a => a.Judgement is "wrong" or "missing" or "incomplete");
        var jobId = await db.ExtractionJobs.Where(j => j.Caller == owner && j.StudentId == student && j.SourceKey == sourceKey)
            .Select(j => (Guid?)j.Id).SingleOrDefaultAsync(ct);
        var sourceBytes = new List<ExtractionImage>();
        if (op != "sync")
        {
            if (question.ContextMissing != false || !eligible || input.Images is not { Length: >= 1 and <= 12 } images ||
                input.Regions is not { Count: >= 1 and <= 12 } regions || images.Any(i => i?.Bytes is not { Length: > 0 }) ||
                images.DistinctBy(i => i.SourceId).Count() != images.Length ||
                regions.Any(r => r == null || !(0 <= r.X0 && r.X0 < r.X1 && r.X1 <= 1 &&
                    0 <= r.Y0 && r.Y0 < r.Y1 && r.Y1 <= 1)) ||
                !regions.Select(r => r.SourceId).ToHashSet().SetEquals(images.Select(i => i.SourceId)) ||
                regions.Distinct().Count() != regions.Count ||
                input.Composition != null && !Rules.ValidComposition(input.Composition, regions.Count))
                return Results.BadRequest();
            foreach (var image in images)
                sourceBytes.Add(new() { Content = image.Bytes, ContentType = image.Bytes[0] == 137 ? "image/png" : "image/jpeg" });
            Rules.ValidateImages(sourceBytes);
        }
        if (jobId == null && op != "admit")
            return op == "sync" ? Results.Json(new { linked = false }) : Results.Conflict();
        // An existing material question is already owned by its original extraction.
        // Never create a staging job, crop, audit or second item for a stale collection request.
        if (op == "admit" && jobId == null &&
            (await MaterialQuestionsAsync(db, caller, scope, [question.Id], ct)).Length != 0)
            return Results.Conflict(new { error = "already_collected" });
        if (op == "admit" && (jobId == null || await db.ExtractionJobs.AnyAsync(j => j.Id == jobId && j.Status == "Staging", ct)))
        {
            var staged = await SubmitCoreAsync(new(caller, actor), student, input.Grade, sourceKey, sourceBytes, true, ct);
            jobId = staged.Id;
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Recheck native ownership and the revision under the same parent lock used by overlay publication.
        if (scope.Kind is "exam" or "worksheet")
        {
            var native = scope.Kind == "exam"
                ? db.Database.SqlQuery<string>($"""
                    SELECT a.document_json->>'marking' AS "Value" FROM student_exam h JOIN student_exam_annotation a
                        ON a.student_id=h.student_id AND a.exam_id=h.id AND h.pages[a.position]=a.page_id
                    WHERE h.student_id={student} AND h.id={scope.Id} AND h.subject={input.Subject}
                    ORDER BY a.position FOR SHARE OF h
                    """)
                : db.Database.SqlQuery<string>($"""
                    SELECT a.document_json->>'marking' AS "Value" FROM student_worksheet h JOIN student_material_annotation a
                        ON a.student_id=h.student_id AND a.source_id=h.id AND a.source_kind='worksheet' AND a.caller={caller}
                    WHERE h.student_id={student} AND h.id={scope.Id} AND h.caller={owner}
                    ORDER BY a.position FOR SHARE OF h
                    """);
            var documents = await native.ToArrayAsync(ct);
            if (documents.Length == 0 || documents.Any(string.IsNullOrEmpty)) return Results.Conflict();
            var pages = documents.Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            var active = pages.SelectMany(p => p.GetProperty("questions").EnumerateArray())
                .SingleOrDefault(q => q.GetProperty("id").GetGuid() == question.Id);
            if (pages[0].GetProperty("receipts").GetArrayLength() != input.Revision ||
                active.ValueKind != JsonValueKind.Object ||
                scope.Kind == "worksheet" && active.GetProperty("subject").GetInt32() != input.Subject ||
                !JsonNode.DeepEquals(JsonSerializer.SerializeToNode(active.Deserialize<MarkedQuestion>(Payload.Json), Payload.Json),
                    JsonSerializer.SerializeToNode(question, Payload.Json)))
                return Results.Conflict();
        }
        await LockAsync(db, "extraction-storage:" + jobId, ct);
        await LockAsync(db, jobId.ToString()!, ct);
        var job = await db.ExtractionJobs.SingleAsync(j => j.Id == jobId && j.Caller == owner && j.StudentId == student, ct);
        if (job.Status is not ("AwaitingStart" or "Succeeded")) return Results.Conflict();
        var prior = job.Version == 0 ? null : await CurrentSnapshotAsync(db, job, ct);
        var old = prior?.Questions.SingleOrDefault();
        var hash = Payload.HashJson(new
        {
            op,
            actor = op == "sync" ? null : actor,
            snapshot = op == "sync" ? null : input.Snapshot,
            input.Revision,
            input.Question,
            input.Subject,
            input.Regions,
            input.Composition,
            images = sourceBytes.Select(i => Payload.HashBytes(i.Content))
        });
        var replay = await db.ExtractionRevisions.AsNoTracking()
            .SingleOrDefaultAsync(r => r.JobId == job.Id && r.RequestKey == input.RequestId, ct);
        if (replay != null && replay.PayloadHash != hash) return Results.Conflict();
        IResult Receipt(ExtractionQuestionView current, bool replayed) => Results.Json(new
        {
            input.RequestId,
            markingQuestionId = question.Id,
            current.ItemId,
            verified = true,
            replayed,
            primaryImage = current.PrimaryImage is { } img ? new
            {
                img.Width,
                img.Height,
                img.Sha256,
                image = new { kind = "mistake", id = current.ItemId, position = 1 }
            } : null
        });
        if (old != null && (replay != null || op == "admit"))
            return old.ItemDeleted ? Results.Conflict() : Receipt(old, true);
        if (old == null && op != "admit") return op == "sync" ? Results.Json(new { linked = false }) : Results.Conflict();
        if (old?.ItemDeleted == true || old != null && old.Question.Subject != input.Subject) return Results.Conflict();
        if (old != null)
        {
            await RequireIdleAsync(db, job.Id, ct);
            var stored = await db.MistakeItems.AsNoTracking().SingleAsync(m => m.Id == old.ItemId && m.StudentId == student, ct);
            var revision = JsonNode.Parse(stored.SourceDetail!)?["marking"]?["revision"]?.GetValue<int>();
            if (revision > input.Revision) return op == "sync" ? Receipt(old, true) : Results.Conflict();
        }
        var sources = Sources(job);
        var crop = new List<ExtractionRegion>();
        if (op != "sync")
        {
            var map = new Dictionary<Guid, Guid>();
            for (var i = 0; i < sourceBytes.Count; i++)
            {
                var image = sourceBytes[i];
                var digest = Payload.HashBytes(image.Content);
                var page = sources.FirstOrDefault(s => MatchesInput(s, digest, image.ContentType));
                if (page == null)
                {
                    if (op != "recrop") return Results.Conflict();
                    page = DescribeUpload(image, digest, (key, type) =>
                        $"mistakes/extractions/{job.Id:N}/originals/{key:N}.{(type == "image/png" ? "png" : "jpg")}");
                    await TrackObjectAsync(job.Id, page.Path, ct);
                    await StoreSourceAsync(page, image.Content, ct);
                    sources.Add(page);
                    job.SourcesJson = Payload.Serialize(sources);
                }
                map.Add(input.Images![i].SourceId, page.Id);
            }
            crop.AddRange(input.Regions!.Select(r => r with { SourceId = map[r.SourceId] }));
        }
        string Join(Func<MarkedAnswer, string?> field) => string.Join("\n", question.Answers
            .Where(a => !string.IsNullOrWhiteSpace(field(a))).Select(a => $"{a.Ref}: {field(a)}"));
        // A late import must never inherit the learner's current grade. Only use evidence from this material.
        var oldItemId = old?.ItemId;
        var grade = old?.Question.Grade ?? job.Grade ?? input.Grade;
        if (grade is null)
        {
            var known = await db.MistakeItems.Where(m => m.StudentId == student && m.SourceCaller == caller
                    && m.MaterialKind == scope.Kind && m.MaterialId == scope.Id && m.Grade > 0
                    && (m.ReviewStatus == (int)ReviewStatus.Confirmed || m.Id == oldItemId))
                .Select(m => m.Grade).Distinct().Take(2).ToArrayAsync(ct);
            if (known.Length == 1) grade = known[0];
        }
        var draft = op == "recrop" ? old!.Question with { Regions = crop, Composition = input.Composition } :
            new ExtractionQuestionDraft
            {
                Id = id,
                Grade = grade,
                Subject = input.Subject,
                Statement = question.Statement ?? "",
                StudentAnswer = Join(a => a.StudentAnswer),
                ReferenceAnswer = Join(a => a.ReferenceAnswer),
                Explanation = Join(a => a.Reason),
                Evidence = Join(a => a.Basis?.GetRawText()),
                Outcome = eligible ? "incorrect" : "unknown",
                Regions = old?.Question.Regions ?? crop,
                Composition = old?.Question.Composition ?? input.Composition
            };
        var next = op == "sync" ? new ExtractionSnapshot([old! with { Question = draft }]) :
            await BuildSnapshotAsync(job.Id, input.RequestId, [draft], sources, prior, ct);
        await PublishRevisionAsync(db, job, next, prior, input.RequestId, hash, actor, op, "marking", ct, geometryOnly: old != null);
        var current = (await CurrentSnapshotAsync(db, job, ct)).Questions.Single();
        var item = await db.MistakeItems.SingleAsync(m => m.Id == current.ItemId && m.StudentId == student, ct);
        if (op != "recrop")
        {
            if (old != null)
            {
                RetainBeforeCorrection(db, item, actor, "marking correction", job.Version, await NowAsync(db, ct));
                MistakeSource.SetAnalysis(item, SerializeAnalysis(draft, job.Version));
            }
            var detail = JsonNode.Parse(item.SourceDetail!)!.AsObject();
            detail["marking"] = JsonSerializer.SerializeToNode(new
            {
                scope.Kind,
                scope.Id,
                markingQuestionId = question.Id,
                input.Snapshot,
                input.Revision,
                answers = question.Answers.Select(a => new { a.EvidenceId, a.Ref, a.Judgement })
            }, Payload.Json);
            item.SourceDetail = detail.ToJsonString();
            item.MaterialKind = scope.Kind;
            item.MaterialId = scope.Id;
            item.MaterialQuestionId = question.Id;
            if (item.Grade == 0 && grade.HasValue) item.Grade = grade.Value;
            item.SourceExamId = scope.Kind == "exam" ? scope.Id : null;
            item.ReviewStatus = (int)(eligible ? ReviewStatus.Confirmed : ReviewStatus.Rejected);
            item.ReviewerId = actor;
            item.ReviewedAt = item.UpdatedAt = await NowAsync(db, ct);
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM student_material_annotation WHERE student_id={student} AND caller={caller}
                    AND source_kind='mistake' AND source_id={item.Id}
                """, ct);
        }
        await db.SaveChangesAsync(ct);
        if (op == "admit" && old == null)
        {
            // The link is scoped to caller, student, parent and question. Neither
            // source revisions nor changing image bytes create a new audit.
            var task = Payload.Identity($"mistake-audit:{id:N}:{item.Id:N}");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                VALUES ({task},{caller},{student},{item.Subject},'mistake',{item.Id},{input.Snapshot},
                    'pending',now(),0,jsonb_build_object('category','mistakeAudit','question',{id},
                    'job',{job.Id},'revision',{job.Version}),now())
                """, ct);
        }
        if (op == "sync" && !eligible)
        {
            // Rejection invalidates the old source lease and makes the item
            // unavailable for a new claim. Retire only this caller's open work.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE review_task SET state=CASE WHEN payload->>'category'='mistakeAudit' THEN 'completed' ELSE 'superseded' END,lease=NULL,
                    result=CASE WHEN payload->>'category'='mistakeAudit'
                        THEN jsonb_build_object('outcome','rejected','verified',true,'revision',{input.Revision})
                        ELSE jsonb_build_object('state','superseded','decision','superseded',
                            'reason','Source marking no longer qualifies as a mistake.','verified',true) END
                WHERE owner={caller} AND student_id={student} AND kind='mistake' AND source_id={item.Id}
                  AND state IN ('pending','processing','retrying','waiting_evidence')
                """, ct);
        }
        if (item.SourceRegions.Single().SourceImagePath != current.PrimaryImage?.Path)
            throw new ExtractionException("marking_image_mismatch", 409);
        await tx.CommitAsync(ct);
        return Receipt(current, false);
    }
}
