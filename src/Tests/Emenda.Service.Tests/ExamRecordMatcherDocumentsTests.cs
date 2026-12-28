using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using Fx = Emenda.Service.Tests.ExamRecordMatcherFixtures;

namespace Emenda.Service.Tests;

public sealed class ExamRecordMatcherDocumentsTests
{
    private static JsonArray Questions(params JsonObject[] nodes) =>
        new(nodes.Select(node => (JsonNode?)node).ToArray());

    private static ExamRecordEarlierReceipt Receipt(string activityId, int baseRevision,
        params (string LocalRef, string StableId)[] mappings) =>
        new(activityId, baseRevision, mappings.ToDictionary(pair => pair.LocalRef, pair => pair.StableId, StringComparer.Ordinal));

    private static JsonObject PendingPosition(string reference, string label, string evidence) => new()
    {
        ["ref"] = reference,
        ["printedLabel"] = Fx.PendingFact(label, evidence),
        ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", evidence) },
    };

    private static JsonObject PendingSubpart(string reference, string printedPath, string evidence, params JsonObject[] positions) => new()
    {
        ["ref"] = reference,
        ["printedPath"] = Fx.PendingFact(printedPath, evidence),
        ["responsePositions"] = new JsonArray(positions.Select(position => (JsonNode?)position).ToArray()),
    };

    [Fact]
    public void R4ForeignExpiredReplayedAndInventedReferencesAreRejected()
    {
        var scope = Fx.Scope(Fx.BaseBody(),
            foreignRefs: new[] { "foreign-ref" },
            foreignStableIds: new[] { "sid-foreign-activity" },
            expiredRefs: new[] { "expired-ref" },
            receipts: new[]
            {
                Receipt(Fx.Activity, 1, ("receipt-ok", "sid-b5")),
                Receipt("activity:other-paper", 1, ("receipt-foreign", "sid-b5")),
                Receipt(Fx.Activity, 0, ("receipt-old-base", "sid-b5")),
                Receipt(Fx.Activity, 1, ("receipt-gone", "sid-b5-removed")),
            });
        var questions = Questions(
            new JsonObject { ["ref"] = "foreign-ref" },
            new JsonObject { ["ref"] = "expired-ref" },
            new JsonObject { ["ref"] = "invented-ref", ["stableId"] = "sid-invented" },
            new JsonObject { ["ref"] = "foreign-stable", ["stableId"] = "sid-foreign-activity" },
            new JsonObject { ["ref"] = "receipt-ok" },
            new JsonObject { ["ref"] = "receipt-foreign" },
            new JsonObject { ["ref"] = "receipt-old-base" },
            new JsonObject { ["ref"] = "receipt-gone" },
            new JsonObject { ["ref"] = "dup-ref" },
            new JsonObject { ["ref"] = "dup-ref" },
            new JsonObject { ["ref"] = "dup-s1", ["stableId"] = "sid-a5" },
            new JsonObject { ["ref"] = "dup-s2", ["stableId"] = "sid-a5" });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal(ExamRecordRejectionCode.ForeignReference, result.Outcome("foreign-ref")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ExpiredReference, result.Outcome("expired-ref")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.UnknownStableId, result.Outcome("invented-ref")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ForeignReference, result.Outcome("foreign-stable")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ForeignReference, result.Outcome("receipt-foreign")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ExpiredReference, result.Outcome("receipt-old-base")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ExpiredReference, result.Outcome("receipt-gone")!.Rejection);
        var receiptOutcome = result.Outcome("receipt-ok")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, receiptOutcome.Outcome);
        Assert.Equal("sid-b5", receiptOutcome.StableId);
        Assert.Equal(2, result.Outcomes.Count(outcome => outcome.Reference == "dup-ref" &&
            outcome.Rejection == ExamRecordRejectionCode.DuplicateReference));
        Assert.Equal(2, result.Outcomes.Count(outcome =>
            (outcome.Reference == "dup-s1" || outcome.Reference == "dup-s2") &&
            outcome.Rejection == ExamRecordRejectionCode.DuplicateStableId));
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Alignments);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void C4AgentsLocalReferencesAndInputOrderProduceEquivalentResults()
    {
        var scope = Fx.Scope(Fx.BaseBodyWithQuestion6Membership());
        var readingA = Questions(new JsonObject
        {
            ["ref"] = "agent1-q",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("6", Fx.EvP2),
            ["subparts"] = new JsonArray(
                PendingSubpart("agent1-1", "6(1)", Fx.EvP2, PendingPosition("agent1-p1", "(1)", Fx.EvCoarseB6_1)),
                PendingSubpart("agent1-2", "6(2)", Fx.EvP2, PendingPosition("agent1-p2", "(2)", Fx.EvCropB6_2))),
        });
        var readingB = Questions(new JsonObject
        {
            ["ref"] = "agent2-q",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("6", Fx.EvP2),
            ["subparts"] = new JsonArray(
                PendingSubpart("agent2-2", "6(2)", Fx.EvP2, PendingPosition("agent2-p2", "(2)", Fx.EvCropB6_2)),
                PendingSubpart("agent2-1", "6(1)", Fx.EvP2, PendingPosition("agent2-p1", "(1)", Fx.EvCoarseB6_1))),
        });
        var resultA = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-01"), readingA));
        var resultB = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-09"), readingB));

        Assert.False(resultA.HasRejections);
        Assert.False(resultB.HasRejections);
        Assert.Equal("sid-b6", resultA.Outcome("agent1-q")!.StableId);
        Assert.Equal("sid-b6-1", resultA.Outcome("agent1-1")!.StableId);
        Assert.Equal("sid-b6-2", resultA.Outcome("agent1-2")!.StableId);
        Assert.Equal("sid-b6-1-r1", resultA.Outcome("agent1-p1")!.StableId);
        Assert.Equal("sid-b6-2-r1", resultA.Outcome("agent1-p2")!.StableId);
        Assert.Equal("sid-b6", resultB.Outcome("agent2-q")!.StableId);
        Assert.Equal("sid-b6-2", resultB.Outcome("agent2-2")!.StableId);
        Assert.Equal("sid-b6-1", resultB.Outcome("agent2-1")!.StableId);
        Assert.Equal("sid-b6-2-r1", resultB.Outcome("agent2-p2")!.StableId);
        Assert.Equal("sid-b6-1-r1", resultB.Outcome("agent2-p1")!.StableId);
        Assert.All(new[] { "agent1-q", "agent1-1", "agent1-2", "agent1-p1", "agent1-p2" },
            reference => Assert.Equal(ExamRecordMatchOutcome.Matched, resultA.Outcome(reference)!.Outcome));
        Assert.All(new[] { "agent2-q", "agent2-1", "agent2-2", "agent2-p1", "agent2-p2" },
            reference => Assert.Equal(ExamRecordMatchOutcome.Matched, resultB.Outcome(reference)!.Outcome));
        Assert.Equal(resultA.Containers.Select(container => container.StableId),
            resultB.Containers.Select(container => container.StableId));
        Assert.Empty(resultA.Lineages);
        Assert.Empty(resultB.Lineages);
        Assert.Empty(resultA.Alignments);
        Assert.Empty(resultB.Alignments);
        Assert.Equal(7, resultA.EffectiveAnswerAreaTotal);
        Assert.Equal(7, resultB.EffectiveAnswerAreaTotal);
        Assert.Equal(2, resultA.Memberships.Count);
        Assert.Equal(2, resultB.Memberships.Count);
        foreach (var membership in resultA.Memberships)
        {
            var other = Assert.Single(resultB.Memberships, entry => entry.ContainerStableId == membership.ContainerStableId);
            Assert.Equal(membership.Kind, other.Kind);
            Assert.Equal(membership.OwnerQuestionStableId, other.OwnerQuestionStableId);
            Assert.Equal(membership.MemberStableIds, other.MemberStableIds);
            Assert.Equal(new[] { "sid-b6-1-r1", "sid-b6-2-r1" }, membership.MemberStableIds.ToArray());
        }
    }

    [Fact]
    public void I1CompleteDocumentMatchesAllContainersAndReplaysAReading()
    {
        var document = Fx.Document("I-1");
        var scope = Fx.Scope(document);
        var empty = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-01"), new JsonArray()));

        Assert.False(empty.HasRejections);
        Assert.Equal(12, empty.Containers.Count);
        Assert.Equal(1, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.Question));
        Assert.Equal(4, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.Subpart));
        Assert.Equal(5, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.ResponsePosition));
        Assert.Equal(1, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.SharedMark));
        Assert.Equal(1, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.ScoreGroup));
        Assert.Equal(5, empty.EffectiveAnswerAreaTotal);
        Assert.Empty(empty.Alignments);
        Assert.Empty(empty.Lineages);
        Assert.Empty(empty.RetiredStableIds);
        Assert.Empty(empty.DetachedMemberships);
        Assert.Empty(empty.UnallocatedDescendants);
        Assert.All(empty.Containers, container =>
        {
            Assert.False(container.Created);
            Assert.False(container.Matched);
        });
        var question = Assert.Single(empty.Containers, container => container.StableId == "sid-q17");
        Assert.Equal("B", question.PaperSection);
        Assert.Equal("17", question.PrintedNumber);
        var sharedMark = Assert.Single(empty.Memberships, entry => entry.ContainerStableId == "sid-q17-sm1");
        Assert.Equal("sid-q17", sharedMark.OwnerQuestionStableId);
        Assert.Equal(ExamRecordContainerKind.SharedMark, sharedMark.Kind);
        Assert.Equal(new[] { "sid-q17-1-r1", "sid-q17-2-r1" }, sharedMark.MemberStableIds.ToArray());
        var scoreGroup = Assert.Single(empty.Memberships, entry => entry.ContainerStableId == "sid-q17-sg1");
        Assert.Equal("sid-q17", scoreGroup.OwnerQuestionStableId);
        Assert.Equal(ExamRecordContainerKind.ScoreGroup, scoreGroup.Kind);
        Assert.Equal(new[] { "sid-q17-3-r1", "sid-q17-3-r2", "sid-q17-4-r1", "sid-q17-sm1" },
            scoreGroup.MemberStableIds.ToArray());
        var secondPosition = Assert.Single(empty.Containers, container => container.StableId == "sid-q17-3-r2");
        Assert.Equal("sid-q17-3", secondPosition.OwnerSubpartStableId);
        Assert.Equal("sid-q17", secondPosition.OwnerQuestionStableId);
        Assert.Null(secondPosition.Lineage);

        var replay = Questions(new JsonObject
        {
            ["ref"] = "replay-q",
            ["paperSection"] = Fx.PendingFact("B", "ev-p1"),
            ["printedNumber"] = Fx.PendingFact("17", "ev-p1"),
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "replay-4",
                ["printedPath"] = Fx.PendingFact("17(4)", "ev-p1"),
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "replay-pos",
                    ["printedLabel"] = Fx.PendingFact("(4)", "ev-17-4"),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-17-4") },
                }),
            }),
        });
        var replayResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-01"), replay));
        Assert.False(replayResult.HasRejections);
        Assert.Equal(ExamRecordMatchOutcome.Matched, replayResult.Outcome("replay-q")!.Outcome);
        Assert.Equal("sid-q17", replayResult.Outcome("replay-q")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, replayResult.Outcome("replay-4")!.Outcome);
        Assert.Equal("sid-q17-4", replayResult.Outcome("replay-4")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, replayResult.Outcome("replay-pos")!.Outcome);
        Assert.Equal("sid-q17-4-r1", replayResult.Outcome("replay-pos")!.StableId);
        Assert.DoesNotContain(replayResult.Containers, container => container.Created);
        Assert.Equal(5, replayResult.EffectiveAnswerAreaTotal);
        Assert.Equal(2, replayResult.Memberships.Count);
    }

    [Fact]
    public void I2CompleteDocumentReportsUnresolvedAlignmentAndResolvesItWithFreshEvidence()
    {
        var document = Fx.Document("I-2");
        var scope = Fx.Scope(document);
        var empty = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-01"), new JsonArray()));

        Assert.False(empty.HasRejections);
        Assert.Equal(5, empty.Containers.Count);
        Assert.Equal(1, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.Question));
        Assert.Equal(1, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.Subpart));
        Assert.Equal(3, empty.Containers.Count(container => container.Kind == ExamRecordContainerKind.ResponsePosition));
        Assert.Equal(3, empty.EffectiveAnswerAreaTotal);
        var alignment = Assert.Single(empty.Alignments);
        Assert.Equal("sid-q19-1c", alignment.ContainerStableId);
        Assert.Equal("q19.1.r3", alignment.SubmittedRef);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, alignment.Reason);
        Assert.Equal(new[] { "ev-19-amb" }, alignment.Sources.ToArray());
        Assert.Empty(alignment.Candidates);
        Assert.False(string.IsNullOrWhiteSpace(alignment.Note));
        Assert.Empty(empty.Lineages);
        foreach (var (stableId, evidenceId) in new[] { ("sid-q19-1a", "ev-19-a"), ("sid-q19-1b", "ev-19-b") })
        {
            var container = Assert.Single(empty.Containers, entry => entry.StableId == stableId);
            var lineage = container.Lineage;
            Assert.NotNull(lineage);
            Assert.Equal(stableId, lineage!.StableId);
            Assert.Equal(ExamRecordContainerKind.ResponsePosition, lineage.Kind);
            var link = Assert.Single(lineage.Predecessors);
            Assert.Equal("split", link.Kind);
            Assert.Equal("sid-q19-solo", link.PredecessorStableId);
            var binding = Assert.Single(link.Evidence);
            Assert.Equal(evidenceId, binding.Id);
            Assert.False(binding.Fresh);
            Assert.Equal("verified_crop", binding.LocatorKind);
            Assert.NotNull(binding.RegionId);
            Assert.NotNull(binding.CropDigest);
        }
        Assert.Contains("sid-q19-solo", empty.RetiredStableIds);
        Assert.DoesNotContain(empty.Containers, container => container.StableId == "sid-q19-solo");
        var splitPosition = Assert.Single(empty.Containers, container => container.StableId == "sid-q19-1a");
        Assert.NotNull(splitPosition.Lineage);
        Assert.Equal("sid-q19-1", splitPosition.OwnerSubpartStableId);
        Assert.Equal("sid-q19", splitPosition.OwnerQuestionStableId);

        JsonArray ReadOne(string reference, JsonObject position) => Questions(new JsonObject
        {
            ["ref"] = "q19",
            ["stableId"] = "sid-q19",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s19",
                ["stableId"] = "sid-q19-1",
                ["responsePositions"] = new JsonArray(position),
            }),
        });
        var unverified = ReadOne("read-1c", new JsonObject
        {
            ["ref"] = "read-1c",
            ["stableId"] = "sid-q19-1c",
            ["response"] = new JsonObject { ["uncertainty"] = Fx.PendingFact("none", "ev-19-amb") },
        });
        var unverifiedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), unverified));
        Assert.Equal(ExamRecordMatchOutcome.Matched, unverifiedResult.Outcome("read-1c")!.Outcome);
        Assert.Equal("sid-q19-1c", unverifiedResult.Outcome("read-1c")!.StableId);
        Assert.False(unverifiedResult.HasRejections);
        Assert.Single(unverifiedResult.Alignments, entry => entry.ContainerStableId == "sid-q19-1c");
        Assert.Empty(unverifiedResult.ResolvedAlignmentStableIds);
        Assert.DoesNotContain(unverifiedResult.Containers, container => container.Created);

        var markAttempt = ReadOne("mark-1c", new JsonObject
        {
            ["ref"] = "mark-1c",
            ["stableId"] = "sid-q19-1c",
            ["originalMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = "mark-1c.m1",
                ["value"] = Fx.PendingFact(1, "ev-19-amb"),
                ["maximum"] = Fx.PendingFact(2, "ev-19-amb"),
                ["basis"] = Fx.PendingFact("recorded", "ev-19-amb"),
            }),
        });
        var markResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), markAttempt));
        Assert.Equal(ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope, markResult.Outcome("mark-1c")!.Rejection);
        Assert.DoesNotContain(markResult.Containers, container => container.Created);

        var retiredAttempt = ReadOne("old-solo", new JsonObject
        {
            ["ref"] = "old-solo",
            ["stableId"] = "sid-q19-solo",
            ["response"] = new JsonObject { ["uncertainty"] = Fx.PendingFact("none", "ev-19-amb") },
        });
        var retiredResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), retiredAttempt));
        Assert.Equal(ExamRecordRejectionCode.RetiredStableId, retiredResult.Outcome("old-solo")!.Rejection);
        Assert.DoesNotContain(retiredResult.Containers, container => container.Created);

        var page = document["pages"]![0]!.AsObject();
        var pageId = page["pageId"]!.GetValue<string>();
        var digest = page["digest"]!.GetValue<string>();
        var version = page["sourceVersion"]?.GetValue<string>() ?? "v1";
        var resolutionCrop = Fx.CropEvidence("ev-19-resolution", pageId, new Fx.MatcherRegion(0.14, 0.58, 0.70, 0.08),
            Fx.GuidFor("region:19-resolution"), Fx.Sha("crop:19-resolution"), digest, version);
        var resolvedAttempt = ReadOne("resolve-1c", new JsonObject
        {
            ["ref"] = "resolve-1c",
            ["stableId"] = "sid-q19-1c",
            ["response"] = new JsonObject { ["uncertainty"] = Fx.TeacherFact("none", "review", "ev-19-resolution") },
        });
        var resolvedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), resolvedAttempt, resolutionCrop));
        var resolvedOutcome = resolvedResult.Outcome("resolve-1c")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, resolvedOutcome.Outcome);
        Assert.Equal("sid-q19-1c", resolvedOutcome.StableId);
        Assert.False(resolvedResult.HasRejections);
        Assert.Equal(new[] { "sid-q19-1c" }, resolvedResult.ResolvedAlignmentStableIds.ToArray());
        Assert.DoesNotContain(resolvedResult.Alignments, entry => entry.ContainerStableId == "sid-q19-1c");
        var resolutionBinding = Assert.Single(resolvedResult.NewEvidence);
        Assert.Equal("ev-19-resolution", resolutionBinding.Id);
        Assert.True(resolutionBinding.Fresh);
        Assert.Equal("verified_crop", resolutionBinding.LocatorKind);
        Assert.Equal(digest, resolutionBinding.SourceDigest);
        Assert.Equal(version, resolutionBinding.SourceVersion);
        Assert.Empty(resolvedResult.UnallocatedDescendants);
        Assert.Equal(3, resolvedResult.EffectiveAnswerAreaTotal);
    }
}
