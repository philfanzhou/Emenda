using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    private sealed record Origin(string Kind, Guid Id, Guid Question, Guid Job);
    private sealed record SharedPage(Guid Page, string Digest, string Upload, Guid Archive, Guid? Analysis);
    private sealed record SharedCandidate(ExtractionQuestionDraft Draft, MistakeItemEntity? Item, bool Protected);

    private static ExtractionQuestionDraft OnPages(ExtractionQuestionDraft draft, List<ExtractionSource> sources,
        IEnumerable<SharedPage> pages)
    {
        var mapped = new List<ExtractionRegion>();
        foreach (var region in draft.Regions)
        {
            var source = sources.FirstOrDefault(s => s.Id == region.SourceId);
            if (source == null) continue;
            var ids = pages.Where(p => p.Digest == source.Sha256 &&
                (source.PageUploadDigest == null || p.Upload == source.PageUploadDigest)).Select(p => p.Page).Distinct().ToArray();
            if (ids.Length == 1) mapped.Add(region with { SourceId = ids[0] });
        }
        return draft with { Regions = mapped };
    }

    // The signed owner and both committed archives establish page identity. Compare
    // only common pages with the same published bytes, never untrusted crop IDs.
    private static async Task<Dictionary<Guid, SharedCandidate>> SharedMatchesAsync(MistakeDbContext db,
        ExtractionJobEntity job, ExtractionSnapshot snapshot, string kind, Guid archive, CancellationToken ct)
    {
        var result = new Dictionary<Guid, SharedCandidate>();
        if (!job.Caller.StartsWith("caller:", StringComparison.Ordinal) || kind is not ("exam" or "worksheet"))
            return result;
        var student = job.StudentId;
        var caller = job.Caller["caller:".Length..];
        var worksheet = "worksheet:" + job.Caller;
        var target = kind == "exam" ? "exam" : worksheet;
        var opposite = kind == "exam" ? worksheet : "exam";
        var otherKind = kind == "exam" ? "worksheet" : "exam";
        await LockAsync(db, $"shared-page:{job.Caller}:{student}", ct);
        var pages = await db.Database.SqlQuery<SharedPage>($"""
            SELECT a.page_id AS "Page", p.sha256 AS "Digest", coalesce(p.upload_digest,p.sha256) AS "Upload",
                   b.archive_id AS "Archive",
                   coalesce(e.analysis_job,w.analysis_job) AS "Analysis"
            FROM archive_page_use a JOIN archive_page_use b USING(student_id,page_id)
            JOIN worksheet_page p ON p.student_id=a.student_id AND p.id=a.page_id
            LEFT JOIN student_exam e ON b.scope='exam' AND e.student_id=b.student_id AND e.id=b.archive_id
            LEFT JOIN student_worksheet w ON b.scope={worksheet} AND w.student_id=b.student_id
                AND w.caller={job.Caller} AND w.id=b.archive_id
            WHERE a.student_id={student} AND a.scope={target} AND a.archive_id={archive}
                AND b.scope={opposite} AND (e.id IS NOT NULL OR w.id IS NOT NULL)
            """).ToListAsync(ct);
        if (pages.Count == 0) return result;
        var otherIds = pages.Select(p => p.Archive).Distinct().ToArray();
        var items = await db.MistakeItems.FromSqlInterpolated($"""
            SELECT * FROM mistake_item_images WHERE student_id={student} AND source_caller={caller}
                AND material_kind={otherKind} AND material_id=ANY({otherIds})
                ORDER BY id FOR UPDATE
            """).ToDictionaryAsync(m => m.Id, ct);
        var owners = items.Values.Select(m => MistakeSource.ExtractionJobId(m)).OfType<Guid>()
            .Concat(pages.Select(p => p.Analysis).OfType<Guid>()).Distinct().ToArray();
        if (owners.Length == 0) return result;
        var others = await (from j in db.ExtractionJobs.AsNoTracking()
                            join r in db.ExtractionRevisions.AsNoTracking()
                                on new { JobId = j.Id, j.Version } equals new { r.JobId, r.Version }
                            where owners.Contains(j.Id) && j.StudentId == student && j.Caller == job.Caller
                            select new { Job = j, r.SnapshotJson, r.Actor, r.Model, r.Reason }).ToListAsync(ct);
        var candidates = new List<SharedCandidate>();
        foreach (var source in others)
        {
            var sources = Sources(source.Job);
            foreach (var q in Payload.Read<ExtractionSnapshot>(source.SnapshotJson).Questions)
            {
                MistakeItemEntity? item = null;
                if (q.ItemId is Guid id)
                {
                    if (!items.TryGetValue(id, out item) || MistakeSource.ExtractionJobId(item) != source.Job.Id ||
                        JsonNode.Parse(item.SourceDetail!)?["linkedOrigin"] != null) continue;
                }
                else if (otherKind != "exam" || q.Question.Outcome != "correct") continue;
                var common = pages.Where(p => item == null ? p.Analysis == source.Job.Id : p.Archive == item.MaterialId);
                var manual = item?.WithdrawnAt != null || !string.IsNullOrEmpty(item?.RootCause) ||
                    (source.Actor != "automatic" && !(source.Model == "marking" && source.Reason == "admit"));
                candidates.Add(new(OnPages(q.Question, sources, common), item, manual));
            }
        }
        var incoming = Sources(job);
        var tentative = new List<(Guid Question, SharedCandidate Match)>();
        var ambiguous = new HashSet<Guid>();
        foreach (var view in snapshot.Questions)
        {
            var question = OnPages(view.Question, incoming, pages);
            var hits = candidates.Where(c => SharedQuestionMatcher.Matches(question, c.Draft)).ToArray();
            if (hits.Length > 1) ambiguous.UnionWith(hits.Select(c => c.Draft.Id));
            if (hits.Length == 1) tentative.Add((question.Id, hits[0]));
        }
        foreach (var group in tentative.GroupBy(t => t.Match.Draft.Id))
            if (!ambiguous.Contains(group.Key) && group.Count() == 1) result.Add(group.First().Question, group.First().Match);
        return result;
    }

    private static void SetOtherOrigin(MistakeItemEntity item, Origin origin)
    {
        var detail = JsonNode.Parse(item.SourceDetail!)!.AsObject();
        detail["linkedOrigin"] = JsonSerializer.SerializeToNode(origin, Payload.Json);
        item.SourceDetail = detail.ToJsonString();
        if (origin.Kind == "exam") item.SourceExamId = origin.Id;
    }

    private static void LinkOrigin(MistakeItemEntity item, Origin incoming, bool promote,
        ExtractionQuestionView proposed, int version, DateTimeOffset now)
    {
        if (!promote)
        {
            SetOtherOrigin(item, incoming);
            return;
        }
        var previous = new Origin(item.MaterialKind!, item.MaterialId!.Value, item.MaterialQuestionId!.Value,
            MistakeSource.ExtractionJobId(item)!.Value);
        item.SourceUploadId = $"extract:{incoming.Job:N}";
        item.SourceDetail = Payload.Serialize(new { questionId = proposed.Question.Id });
        item.MaterialKind = incoming.Kind;
        item.MaterialId = item.SourceExamId = incoming.Id;
        item.MaterialQuestionId = incoming.Question;
        item.SourceRegions = PublishedRegions(proposed);
        item.Grade = proposed.Question.Grade ?? item.Grade;
        item.UpdatedAt = now;
        MistakeSource.SetAnalysis(item, SerializeAnalysis(proposed.Question, version));
        SetOtherOrigin(item, previous);
    }
}
