using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Host.Services.Images;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    internal sealed record ExamCandidate(Guid QuestionId, string Statement, string? StudentAnswer, string ReferenceAnswer,
        string Explanation, string Evidence, string Outcome, List<ExtractionRegion> Regions, int? Grade = null);
    internal sealed record CandidateRequest(int ExpectedVersion, string Fingerprint, List<ExamCandidate> Questions);
    private sealed record Binding(Guid? Job, Guid[] Pages, int? Result);

    private static Guid StagingKey(Guid jobId) => Payload.Identity($"exam-candidates:{jobId:N}");

    // The caller already holds the exam row until its receipt commits. Fail fast if an archive,
    // cleanup or portal edit owns the job lock and may be waiting for that same row.
    private static async Task TryLockAsync(MistakeDbContext db, string key, CancellationToken ct)
    {
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock({Payload.LockKey(key)}) AS "Value"
            """).SingleAsync(ct)) throw new ExtractionException("analysis_busy", 409);
    }

    internal static List<ExtractionQuestionDraft> MapCandidates(CandidateRequest input, int subject,
        IReadOnlyList<ExtractionSource> sources, Guid[] pages)
    {
        if (input.ExpectedVersion < 0 || input.Questions is not { Count: > 0 and <= 200 } ||
            input.Questions.Any(q => q is null || q.Regions is null || q.Regions.Any(r => r is null) ||
                string.IsNullOrWhiteSpace(q.Evidence) || string.IsNullOrWhiteSpace(q.Explanation)) ||
            input.Questions.Select(q => q.QuestionId).Distinct().Count() != input.Questions.Count)
            throw new ExtractionException("invalid_questions");
        var drafts = new List<ExtractionQuestionDraft>();
        foreach (var candidate in input.Questions)
        {
            var positions = candidate.Regions.Select(r => Array.IndexOf(pages, r.SourceId)).ToArray();
            if (positions.Any(i => i < 0 || i >= sources.Count) || !positions.SequenceEqual(positions.Order()) ||
                candidate.Regions.Distinct().Count() != positions.Length) throw new ExtractionException("invalid_region");
            drafts.Add(new ExtractionQuestionDraft
            {
                Id = candidate.QuestionId, Subject = subject, Grade = candidate.Grade, Statement = candidate.Statement,
                StudentAnswer = candidate.StudentAnswer, ReferenceAnswer = candidate.ReferenceAnswer,
                Explanation = candidate.Explanation, Outcome = candidate.Outcome, Evidence = candidate.Evidence,
                Regions = candidate.Regions.Select((r, i) => r with { SourceId = sources[positions[i]].Id }).ToList()
            });
        }
        Rules.ValidateQuestions(drafts, sources, automatic: false);
        return drafts;
    }

    internal async Task<object> SubmitExamCandidatesAsync(MistakeDbContext db, ExtractionAccess access,
        string student, Guid exam, int subject, Guid request, CandidateRequest input, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null || db.CallerScope != access.Caller || access.Administrator)
            throw new ExtractionException("invalid_delegation", 403);
        var binding = await db.Database.SqlQuery<Binding>($"""
            SELECT analysis_job AS "Job", pages AS "Pages", result_version AS "Result"
            FROM student_exam WHERE student_id={student} AND id={exam} AND subject={subject} FOR UPDATE
            """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("exam_not_found", 404);
        if (binding.Pages.Distinct().Count() != binding.Pages.Length ||
            binding.Pages.Length is < 1 or > Rules.MaxWorksheetPages) throw new ExtractionException("ambiguous_pages", 409);
        var id = binding.Job ?? Guid.NewGuid();
        var owner = Owner(access);
        var key = ExamKeyPrefix + Payload.Identity($"{student}:{exam:N}").ToString("N");
        await TryLockAsync(db, "extraction-storage:" + id, ct);
        await TryLockAsync(db, id.ToString(), ct);
        var pages = await ResolvePagesAsync(db, student, binding.Pages, ct);
        ExtractionJobEntity job;
        ExtractionSnapshot? previous = null;
        if (binding.Job == null)
        {
            if (input.ExpectedVersion != 0 || binding.Result != null) throw new ExtractionException("version_conflict", 409);
            await TryLockAsync(db, "extraction-student-content:" + student, ct);
            await TryLockAsync(db, $"extraction-source:{owner}:{key}", ct);
            var bindingHash = SourceBindingHash(owner, key);
            if (await db.ExtractionDeletions.AnyAsync(d => d.SourceBindingHash == bindingHash, ct) ||
                await db.ExtractionJobs.AnyAsync(j => j.Caller == owner && j.SourceKey == key, ct))
                throw new ExtractionException("source_conflict", 409);
            var hash = Payload.HashJson(new { StudentId = student, Images = pages.Select(p => p.Sha256) });
            var originals = pages.Select(p => new ExtractionSource(Guid.NewGuid(),
                ImageLayout.ExamPage(student, exam, p.ImageId, p.ContentType), p.ContentType, p.Length,
                p.Sha256, p.Width, p.Height, p.Orientation)).ToList();
            var now = await NowAsync(db, ct);
            job = new ExtractionJobEntity { Id = id, Caller = owner, SourceKey = key, StudentId = student,
                PayloadHash = hash, ContentHash = hash, CreatedAt = now, UpdatedAt = now, Status = "AwaitingStart",
                SourcesJson = Payload.Serialize(originals) };
            db.ExtractionJobs.Add(job);
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE student_exam SET analysis_job={id} WHERE student_id={student} AND id={exam}
                """, ct);
        }
        else
        {
            job = await FindAsync(db, access, id, ct);
            if (job.StudentId != student || job.SourceKey != key || job.Version != input.ExpectedVersion)
                throw new ExtractionException("version_conflict", 409);
            if (job.Version == 0 && job.Status == "AwaitingStart")
            {
                await RequireIdleAsync(db, id, ct);
                await EnsureKeyAvailableAsync(db, id, request, ct);
            }
            else previous = await RequireRevisionReadyAsync(db, id, job, request, input.ExpectedVersion, null, ct);
        }
        var sources = Sources(job);
        if (sources.Count != pages.Length || sources.Where((s, i) => s.Sha256 != pages[i].Sha256 ||
            ImageLayout.FlatExamPage(s.Path) != ImageLayout.ExamPage(student, exam, pages[i].ImageId, pages[i].ContentType)).Any() ||
            previous?.Questions.Any(q => q.Question.Subject != subject) == true)
            throw new ExtractionException("analysis_binding_changed", 409);

        var additions = MapCandidates(input, subject, sources, binding.Pages);
        var ids = additions.Select(q => q.Id).ToArray();
        if (await db.ExtractionQuestions.AnyAsync(q => ids.Contains(q.Id), ct))
            throw new ExtractionException("duplicate_question", 409);
        var combined = previous?.Questions.ToList() ?? [];
        Rules.ValidateQuestions([.. combined.Select(q => q.Question), .. additions], sources, automatic: false);
        var byId = sources.ToDictionary(s => s.Id);
        foreach (var draft in additions)
        {
            if (!Rules.Collected(draft))
            {
                combined.Add(new(draft, null, false, []));
                continue;
            }
            var (image, reduced) = await ComposeQuestionImageAsync(id, binding.Job == null ? StagingKey(id) : request,
                draft, byId, ct, binding.Job == null ? student : null);
            if (reduced) throw new ExtractionException("question_image_reduced", 422);
            var bytes = await VerifiedImageAsync(image.Path, image.Length, image.Sha256, ct);
            if (!(await ImageVariants.StoreAsync(oss, image.Path, bytes, ct)).Stored ||
                !await ImageVariants.AllExistAsync(oss, image.Path, ct))
                throw new ExtractionException("picture_not_ready", 503);
            combined.Add(new(draft, null, false, []) { PrimaryImage = image });
        }
        await PublishRevisionAsync(db, job, new(combined), previous, request, Payload.HashJson(input), access.Actor,
            "exam_candidate_submission", "delegated", ct,
            retainedQuestions: previous?.Questions.Select(q => q.Question.Id).ToHashSet());
        return new { version = job.Version, submitted = additions.Count, pending = additions.Count(Rules.Collected) };
    }
}
