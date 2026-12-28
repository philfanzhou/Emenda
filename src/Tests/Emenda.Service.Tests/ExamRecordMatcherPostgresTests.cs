using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Services.ExamRecords;
using Microsoft.EntityFrameworkCore;
using Fx = Emenda.Service.Tests.ExamRecordMatcherFixtures;

namespace Emenda.Service.Tests;

/// <summary>
/// Matcher integration against persisted paper record revisions (schema 50). Revisions remain immutable
/// snapshots and a retired predecessor identifier stays in history, never in the current snapshot.
/// </summary>
public sealed class ExamRecordMatcherPostgresTests
{
    private const string Student = "synthetic-learner-a";
    private const string Writer = "agent:reader-05";
    private const string Teacher = "teacher:demo-01";
    private const string Activity = "activity:persisted-224";

    private sealed record Stored(int Revision, bool Changed);
    private sealed record Latest(int Revision, bool Same);
    private sealed record Existing(int Revision, string Digest);

    [Fact]
    public async Task PersistedRevisionsKeepPredecessorHistoryAndRejectRetiredIdentifiers()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var exam = await SeedExamAsync(db);

        var revision1 = Fx.BaseBody();
        var rev1Key = Guid.NewGuid();
        Assert.Equal(new Stored(1, true),
            await WriteAsync(db, Student, exam, rev1Key, revision1.ToJsonString(),
                new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero), Writer));
        var stored1Text = await BodyAsync(db, Student, exam, 1);
        Assert.True(JsonNode.DeepEquals(revision1, JsonNode.Parse(stored1Text)));
        var revision1Read = JsonNode.Parse(stored1Text)!.AsObject();

        var scope1 = Fx.Scope(revision1Read, activityId: Activity, baseRevision: 1);
        var splitA = Fx.CropEvidence("ev-split-a", Fx.P4, new Fx.MatcherRegion(0.05, 0.86, 0.40, 0.03),
            Fx.GuidFor("region:split-a"), Fx.Sha("crop:split-a"), Fx.DigestP4);
        var splitB = Fx.CropEvidence("ev-split-b", Fx.P4, new Fx.MatcherRegion(0.05, 0.89, 0.40, 0.03),
            Fx.GuidFor("region:split-b"), Fx.Sha("crop:split-b"), Fx.DigestP4);
        var splitQuestions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s53",
                ["stableId"] = "sid-b5-3",
                ["responsePositions"] = new JsonArray(
                    SplitPosition("d1", "sid-b5-3-r1", "ev-split-a"),
                    SplitPosition("d2", "sid-b5-3-r1", "ev-split-b")),
            }),
        });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-b5-3-r1a", "sid-b5-3-r1b"));
        var splitResult = matcher.Match(scope1,
            Fx.Submission(ExamRecordActor.Teacher(Teacher), splitQuestions, splitA, splitB));
        Assert.False(splitResult.HasRejections);
        Assert.Equal("sid-b5-3-r1a", splitResult.Outcome("d1")!.StableId);
        Assert.Equal("sid-b5-3-r1b", splitResult.Outcome("d2")!.StableId);
        Assert.Equal(2, splitResult.Lineages.Count);
        foreach (var lineage in splitResult.Lineages)
        {
            var binding = Assert.Single(Assert.Single(lineage.Predecessors).Evidence);
            Assert.Equal("v1", binding.SourceVersion);
            Assert.Equal(Fx.DigestP4, binding.SourceDigest);
            Assert.Equal("verified_crop", binding.LocatorKind);
            Assert.True(binding.Fresh);
        }

        var revision2 = BuildRevision2(revision1Read, splitResult, splitA, splitB);
        Assert.Equal(new Stored(2, true),
            await WriteAsync(db, Student, exam, Guid.NewGuid(), revision2.ToJsonString(),
                new DateTimeOffset(2026, 12, 28, 0, 1, 0, TimeSpan.Zero), Teacher));

        // Revision 1 remains the immutable prior snapshot: the predecessor is still present only there.
        var stored1After = await BodyAsync(db, Student, exam, 1);
        Assert.Equal(stored1Text, stored1After);
        var priorRead = JsonNode.Parse(stored1After)!.AsObject();
        Assert.NotNull(Fx.FindContainer(priorRead, "sid-b5-3-r1"));
        Assert.Null(Fx.FindContainer(priorRead, "sid-b5-3-r1a"));

        var stored2Text = await BodyAsync(db, Student, exam, 2);
        var stored2 = JsonNode.Parse(stored2Text)!.AsObject();
        Assert.Null(Fx.FindContainer(stored2, "sid-b5-3-r1"));
        var descendant = Fx.FindContainer(stored2, "sid-b5-3-r1a")!;
        var predecessor = descendant["lineage"]!["predecessors"]![0]!.AsObject();
        Assert.Equal("split", predecessor["kind"]!.GetValue<string>());
        Assert.Equal("sid-b5-3-r1", predecessor["stableId"]!.GetValue<string>());
        Assert.Equal(new[] { "ev-split-a" },
            predecessor["evidence"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
        var storedEvidence = stored2["source"]!["evidence"]!.AsArray().OfType<JsonObject>()
            .Single(item => item["id"]!.GetValue<string>() == "ev-split-a");
        Assert.Equal("v1", storedEvidence["sourceVersion"]!.GetValue<string>());
        Assert.Equal(Fx.DigestP4, storedEvidence["sourceDigest"]!.GetValue<string>());
        Assert.Equal(2, await RevisionCountAsync(db, Student, exam));

        var scope2 = Fx.Scope(stored2, activityId: Activity, baseRevision: 2, priorRevisions: new[] { priorRead });
        var retiredQuestions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s53",
                ["stableId"] = "sid-b5-3",
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "old-solo",
                    ["stableId"] = "sid-b5-3-r1",
                    ["response"] = new JsonObject { ["uncertainty"] = Fx.PendingFact("none", Fx.EvCropB5_3) },
                }),
            }),
        });
        var retiredResult = new ExamRecordMatcher().Match(scope2,
            Fx.Submission(ExamRecordActor.Agent(Writer), retiredQuestions));
        Assert.Equal(ExamRecordRejectionCode.RetiredStableId, retiredResult.Outcome("old-solo")!.Rejection);
        Assert.DoesNotContain(retiredResult.Containers, container => container.Created);

        // Matching the persisted next revision resolves the created descendants by verified crop evidence.
        var successorQuestions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s53",
                ["stableId"] = "sid-b5-3",
                ["responsePositions"] = new JsonArray(
                    new JsonObject
                    {
                        ["ref"] = "read-a",
                        ["printedLabel"] = Fx.PendingFact("(3)", "ev-split-a"),
                        ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-split-a") },
                    },
                    new JsonObject
                    {
                        ["ref"] = "read-b",
                        ["printedLabel"] = Fx.PendingFact("(3)", "ev-split-b"),
                        ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-split-b") },
                    }),
            }),
        });
        var successorResult = new ExamRecordMatcher().Match(scope2,
            Fx.Submission(ExamRecordActor.Agent(Writer), successorQuestions));
        Assert.False(successorResult.HasRejections);
        Assert.Equal(ExamRecordMatchOutcome.Matched, successorResult.Outcome("read-a")!.Outcome);
        Assert.Equal("sid-b5-3-r1a", successorResult.Outcome("read-a")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, successorResult.Outcome("read-b")!.Outcome);
        Assert.Equal("sid-b5-3-r1b", successorResult.Outcome("read-b")!.StableId);
        Assert.DoesNotContain(successorResult.Containers, container => container.Created);
        Assert.Equal(8, successorResult.EffectiveAnswerAreaTotal);

        // A base historical source region stays readable after its page is removed from the current baseline.
        var currentWithoutP4 = stored2["pages"]!.AsArray().OfType<JsonObject>()
            .Where(page => page["pageId"]!.GetValue<string>() != Fx.P4)
            .Select(page => new ExamRecordPage(
                page["pageId"]!.GetValue<string>(), page["order"]!.GetValue<int>(), page["digest"]!.GetValue<string>(),
                page["sourceVersion"]?.GetValue<string>(), page["role"]?.GetValue<string>()))
            .ToList();
        var reducedScope2 = Fx.Scope(stored2, activityId: Activity, baseRevision: 2,
            currentPages: currentWithoutP4, priorRevisions: new[] { priorRead });
        var historicalQuestions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s54",
                ["printedPath"] = Fx.PendingFact("5(4)", Fx.EvP2),
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "read-54",
                    ["printedLabel"] = Fx.PendingFact("(4)", Fx.EvCropB5_4),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvCropB5_4) },
                }),
            }),
        });
        var historicalResult = new ExamRecordMatcher().Match(reducedScope2,
            Fx.Submission(ExamRecordActor.Agent(Writer), historicalQuestions));
        Assert.Equal(ExamRecordMatchOutcome.Matched, historicalResult.Outcome("read-54")!.Outcome);
        Assert.Equal("sid-b5-4-r1", historicalResult.Outcome("read-54")!.StableId);
        Assert.Empty(historicalResult.NewEvidence);

        var missingP4 = Fx.CropEvidence("ev-missing-p4", Fx.P4, new Fx.MatcherRegion(0.05, 0.74, 0.40, 0.05),
            Fx.GuidFor("region:missing-p4"), Fx.Sha("crop:missing-p4"), Fx.DigestP4);
        var missingQuestions = Questions(new JsonObject
        {
            ["ref"] = "read-missing",
            ["paperSection"] = Fx.PendingFact("B", "ev-missing-p4"),
            ["printedNumber"] = Fx.PendingFact("5", "ev-missing-p4"),
        });
        var missingResult = new ExamRecordMatcher().Match(reducedScope2,
            Fx.Submission(ExamRecordActor.Agent(Writer), missingQuestions, missingP4));
        var missingOutcome = missingResult.Outcome("read-missing")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, missingOutcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.MissingSource, missingOutcome.UnresolvedReason);
        Assert.NotNull(missingOutcome.Alignment);
        Assert.Contains("ev-missing-p4", missingOutcome.Alignment.Sources);
        Assert.DoesNotContain(missingResult.Containers, container => container.Created);
        Assert.Empty(missingResult.NewEvidence);

        var staleP4 = Fx.CropEvidence("ev-stale-p4", Fx.P4, new Fx.MatcherRegion(0.05, 0.74, 0.40, 0.05),
            Fx.GuidFor("region:stale-p4"), Fx.Sha("crop:stale-p4"), Fx.Sha("stale-page-digest"), "v1");
        var staleQuestions = Questions(new JsonObject
        {
            ["ref"] = "read-stale",
            ["paperSection"] = Fx.PendingFact("B", "ev-stale-p4"),
            ["printedNumber"] = Fx.PendingFact("5", "ev-stale-p4"),
        });
        var staleResult = new ExamRecordMatcher().Match(scope2,
            Fx.Submission(ExamRecordActor.Agent(Writer), staleQuestions, staleP4));
        Assert.Equal(ExamRecordRejectionCode.StaleSource, staleResult.Outcome("read-stale")!.Rejection);
        Assert.DoesNotContain(staleResult.Containers, container => container.Created);
        Assert.Empty(staleResult.NewEvidence);
    }

    private static JsonObject SplitPosition(string reference, string predecessor, string evidence) => new()
    {
        ["ref"] = reference,
        ["lineage"] = new JsonObject
        {
            ["predecessors"] = new JsonArray(new JsonObject
            {
                ["kind"] = "split",
                ["stableId"] = predecessor,
                ["evidence"] = new JsonArray(evidence),
            }),
        },
        ["printedLabel"] = Fx.PendingFact("(3)", evidence),
        ["response"] = new JsonObject
        {
            ["state"] = Fx.PendingFact("answered", evidence),
            ["finalAnswer"] = Fx.PendingFact("3", evidence),
        },
    };

    private static JsonArray Questions(params JsonObject[] nodes) =>
        new(nodes.Select(node => (JsonNode?)node).ToArray());

    private static JsonObject BuildRevision2(JsonObject revision1, ExamRecordMatchResult result, JsonObject splitA, JsonObject splitB)
    {
        var revision2 = (JsonObject)revision1.DeepClone();
        var subpart = Fx.FindContainer(revision2, "sid-b5-3")!;
        var firstId = result.Outcome("d1")!.StableId!;
        var secondId = result.Outcome("d2")!.StableId!;
        JsonObject Position(string reference, string stableId, string labelEvidence) => new()
        {
            ["ref"] = reference,
            ["stableId"] = stableId,
            ["lineage"] = new JsonObject
            {
                ["predecessors"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "split",
                    ["stableId"] = "sid-b5-3-r1",
                    ["evidence"] = new JsonArray(labelEvidence),
                }),
            },
            ["printedLabel"] = Fx.Fact("(3)", labelEvidence),
            ["response"] = new JsonObject
            {
                ["state"] = Fx.Fact("answered", labelEvidence),
                ["finalAnswer"] = Fx.Fact("3", labelEvidence),
            },
        };
        subpart["responsePositions"] = new JsonArray(
            Position("qb5.3.r1a", firstId, "ev-split-a"),
            Position("qb5.3.r1b", secondId, "ev-split-b"));
        var evidence = revision2["source"]!["evidence"]!.AsArray();
        evidence.Add(splitA.DeepClone());
        evidence.Add(splitB.DeepClone());
        revision2["coverage"]!["answerAreas"]!["total"] = 8;
        revision2["coverage"]!["answerAreas"]!["covered"] = 8;
        revision2["coverage"]!["evaluation"]!["total"] = 8;
        revision2["coverage"]!["evaluation"]!["covered"] = 8;
        return revision2;
    }

    private static async Task<Guid> SeedExamAsync(MistakeDbContext db)
    {
        var exam = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,score,admission_hash)
            VALUES({Student},{exam},ARRAY[]::uuid[],2,72,'synthetic')
            """);
        return exam;
    }

    private static async Task<Stored> WriteAsync(MistakeDbContext db, string student, Guid exam, Guid requestKey,
        string body, DateTimeOffset createdAt, string actor, CancellationToken ct = default)
    {
        var digest = PaperRecordDocuments.Digest(body);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM student_exam WHERE student_id={student} AND id={exam} FOR UPDATE
            """).ToListAsync(ct);
        if (locked.Count == 0) throw new InvalidOperationException("archived exam scope is missing");
        var existing = await db.Database.SqlQuery<Existing>($"""
            SELECT revision AS "Revision", request_digest AS "Digest" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} AND request_key={requestKey}
            """).SingleOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (!string.Equals(existing.Digest, digest, StringComparison.Ordinal))
                throw new InvalidOperationException("request_conflict");
            await transaction.CommitAsync(ct);
            return new(existing.Revision, false);
        }
        var latest = await db.Database.SqlQuery<Latest>($"""
            SELECT revision AS "Revision", (body = CAST({body} AS jsonb)) AS "Same" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} ORDER BY revision DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if (latest is { Same: true })
        {
            await transaction.CommitAsync(ct);
            return new(latest.Revision, false);
        }
        var revision = (latest?.Revision ?? 0) + 1;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,actor,created_at,body)
            VALUES({student},{exam},{revision},1,{requestKey},{digest},{actor},{createdAt.UtcDateTime},CAST({body} AS jsonb))
            """, ct);
        await transaction.CommitAsync(ct);
        return new(revision, true);
    }

    private static Task<string> BodyAsync(MistakeDbContext db, string student, Guid exam, int revision) =>
        db.Database.SqlQuery<string>($"""
            SELECT body::text AS "Value" FROM paper_record_revision
            WHERE student_id={student} AND exam_id={exam} AND revision={revision}
            """).SingleAsync();

    private static Task<int> RevisionCountAsync(MistakeDbContext db, string student, Guid exam) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE student_id={student} AND exam_id={exam}
            """).SingleAsync();
}
