using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using Fx = Emenda.Service.Tests.ExamRecordMatcherFixtures;

namespace Emenda.Service.Tests;

public sealed class ExamRecordMatcherTests
{
    private static JsonArray Questions(params JsonObject[] nodes) =>
        new(nodes.Select(node => (JsonNode?)node).ToArray());

    private static JsonObject SubpartReading(string reference, string printedPath, string evidence, params JsonObject[] positions)
    {
        var node = new JsonObject
        {
            ["ref"] = reference,
            ["printedPath"] = Fx.PendingFact(printedPath, evidence),
        };
        if (positions.Length > 0)
            node["responsePositions"] = new JsonArray(positions.Select(position => (JsonNode?)position).ToArray());
        return node;
    }

    private static JsonObject TeacherSubpart(string reference, string printedPath, string evidence, params JsonObject[] positions)
    {
        var node = new JsonObject
        {
            ["ref"] = reference,
            ["printedPath"] = Fx.TeacherFact(printedPath, "transcription", evidence),
        };
        if (positions.Length > 0)
            node["responsePositions"] = new JsonArray(positions.Select(position => (JsonNode?)position).ToArray());
        return node;
    }

    private static JsonObject PositionReading(string reference, string? label, string evidence)
    {
        var node = new JsonObject { ["ref"] = reference };
        if (label is not null) node["printedLabel"] = Fx.PendingFact(label, evidence);
        node["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", evidence) };
        return node;
    }

    private static JsonObject Mark(int value, string evidence) => new()
    {
        ["id"] = "mark-" + Guid.NewGuid().ToString("N")[..8],
        ["value"] = Fx.PendingFact(value, evidence),
        ["maximum"] = Fx.PendingFact(2, evidence),
        ["basis"] = Fx.PendingFact("recorded", evidence),
    };

    [Fact]
    public void D1RepeatedPrintedNumberAcrossSectionsStaysTwoQuestions()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var questions = Questions(
            new JsonObject
            {
                ["ref"] = "read-a",
                ["paperSection"] = Fx.PendingFact("A", Fx.EvP1),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP1),
                ["statement"] = Fx.PendingFact("Same wording across sections", Fx.EvP1),
            },
            new JsonObject
            {
                ["ref"] = "read-b",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
                ["statement"] = Fx.PendingFact("Same wording across sections", Fx.EvP2),
            });
        var result = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.False(result.HasRejections);
        var a = result.Outcome("read-a")!;
        var b = result.Outcome("read-b")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, a.Outcome);
        Assert.Equal(ExamRecordMatchOutcome.Matched, b.Outcome);
        Assert.Equal("sid-a5", a.StableId);
        Assert.Equal("sid-b5", b.StableId);
        Assert.NotEqual(a.StableId, b.StableId);
        Assert.Empty(result.Lineages);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void D1CreationFromEmptyBaseKeepsSectionsSeparate()
    {
        var body = Fx.EmptyBody();
        var scope = Fx.Scope(body);
        var questions = Questions(
            new JsonObject
            {
                ["ref"] = "new-a",
                ["paperSection"] = Fx.PendingFact("A", Fx.EvP1),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP1),
            },
            new JsonObject
            {
                ["ref"] = "new-b",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-new-a", "sid-new-b"));
        var result = matcher.Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var a = result.Outcome("new-a")!;
        var b = result.Outcome("new-b")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, a.Outcome);
        Assert.Equal(ExamRecordMatchOutcome.Created, b.Outcome);
        Assert.Equal("sid-new-a", a.StableId);
        Assert.Equal("sid-new-b", b.StableId);
        Assert.NotEqual(a.StableId, b.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Kind == ExamRecordContainerKind.ResponsePosition);
        Assert.Equal(0, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void D1NegativeNumberOnlyReadingRecordsRepeatedNumberOnBothCompetingQuestions()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "read-number",
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP1, Fx.EvP2),
        });
        var result = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var outcome = result.Outcome("read-number")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.RepeatedNumber, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        var alignments = result.Alignments.Where(a => a.SubmittedRef == "read-number").ToList();
        Assert.Equal(2, alignments.Count);
        Assert.Equal(new[] { "sid-a5", "sid-b5" },
            alignments.Select(a => a.ContainerStableId!).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(alignments, alignment =>
        {
            Assert.Equal(ExamRecordAlignmentReason.RepeatedNumber, alignment.Reason);
            Assert.NotEmpty(alignment.Sources);
            Assert.Contains(Fx.EvP1, alignment.Sources);
            Assert.Contains(Fx.EvP2, alignment.Sources);
            Assert.Equal(new[] { "sid-a5", "sid-b5" },
                alignment.Candidates.Select(candidate => candidate.StableId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
            Assert.Equal(new[] { "qa5", "qb5" },
                alignment.Candidates.Select(candidate => candidate.Reference).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        });
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Lineages);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void BlockedScopeRefusesMarksMembershipAndVerifiedPromotionButAllowsUnverifiedReadings()
    {
        var body = Fx.BaseBody();
        foreach (var stableId in new[] { "sid-a5", "sid-b5" })
        {
            var container = Fx.FindContainer(body, stableId)!;
            container["unresolvedAlignment"] = new JsonObject
            {
                ["reason"] = "repeated_number",
                ["sources"] = new JsonArray(Fx.EvP1, Fx.EvP2),
                ["candidates"] = new JsonArray("qa5", "qb5"),
            };
        }
        var scope = Fx.Scope(body);

        var markSubmission = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "qa-wrapper",
            ["stableId"] = "sid-a5",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "marked",
                ["stableId"] = "sid-a5-r1",
                ["originalMarking"] = new JsonArray(Mark(1, Fx.EvA5)),
            }),
        }));
        var markResult = new ExamRecordMatcher().Match(scope, markSubmission);
        Assert.Equal(ExamRecordMatchOutcome.Rejected, markResult.Outcome("marked")!.Outcome);
        Assert.Equal(ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope, markResult.Outcome("marked")!.Rejection);

        var sharedMarkSubmission = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "qa-wrapper",
            ["stableId"] = "sid-a5",
            ["sharedMarks"] = new JsonArray(new JsonObject
            {
                ["id"] = "sm-blocked",
                ["value"] = Fx.PendingFact(1, Fx.EvA5),
                ["maximum"] = Fx.PendingFact(2, Fx.EvA5),
                ["basis"] = Fx.PendingFact("recorded", Fx.EvA5),
                ["appliesTo"] = new JsonArray("qa5.r1"),
            }),
        }));
        var sharedMarkResult = new ExamRecordMatcher().Match(scope, sharedMarkSubmission);
        Assert.Equal(ExamRecordMatchOutcome.Rejected, sharedMarkResult.Outcome("sm-blocked")!.Outcome);
        Assert.Equal(ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope, sharedMarkResult.Outcome("sm-blocked")!.Rejection);

        var groupSubmission = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "qa-wrapper",
            ["stableId"] = "sid-a5",
            ["scoreGroups"] = new JsonArray(new JsonObject
            {
                ["id"] = "sg-blocked",
                ["earned"] = Fx.PendingFact(1, Fx.EvA5),
                ["maximum"] = Fx.PendingFact(2, Fx.EvA5),
                ["basis"] = Fx.PendingFact("reconstructed", Fx.EvA5),
                ["members"] = new JsonArray("qa5.r1"),
            }),
        }));
        var groupResult = new ExamRecordMatcher().Match(scope, groupSubmission);
        Assert.Equal(ExamRecordMatchOutcome.Rejected, groupResult.Outcome("sg-blocked")!.Outcome);
        Assert.Equal(ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope, groupResult.Outcome("sg-blocked")!.Rejection);

        var readingSubmission = Fx.Submission(ExamRecordActor.Agent("agent:reader-06"), Questions(new JsonObject
        {
            ["ref"] = "qa-wrapper",
            ["stableId"] = "sid-a5",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "unverified",
                ["stableId"] = "sid-a5-r1",
                ["response"] = new JsonObject { ["uncertainty"] = Fx.PendingFact("none", Fx.EvA5) },
            }),
        }));
        var readingResult = new ExamRecordMatcher().Match(scope, readingSubmission);
        var reading = readingResult.Outcome("unverified")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, reading.Outcome);
        Assert.Equal("sid-a5-r1", reading.StableId);
        Assert.Contains(readingResult.Alignments, alignment => alignment.ContainerStableId == "sid-a5");
        Assert.Contains(readingResult.Alignments, alignment => alignment.ContainerStableId == "sid-b5");
    }

    [Fact]
    public void D2ContinuationHeaderContinuesExistingQuestionWithoutSecondItem()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "continuation",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP3),
            ["printedNumber"] = Fx.PendingFact("6", Fx.EvP3),
            ["statement"] = Fx.PendingFact("Continuation of the printed item 6", Fx.EvP2, Fx.EvP3),
            ["subparts"] = new JsonArray(SubpartReading("s61", "6(1)", Fx.EvP2)),
        });
        var result = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.False(result.HasRejections);
        Assert.Equal("sid-b6", result.Outcome("continuation")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("continuation")!.Outcome);
        Assert.Equal("sid-b6-1", result.Outcome("s61")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("s61")!.Outcome);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Lineages);
        Assert.Equal(1, result.Containers.Count(container =>
            container.Kind == ExamRecordContainerKind.Question && container.StableId == "sid-b6"));
    }

    [Fact]
    public void D2NegativeNumberOnlyHeaderIsUnresolvedContinuationOnItsCandidate()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "header",
            ["printedNumber"] = Fx.PendingFact("6", Fx.EvP3),
            ["statement"] = Fx.PendingFact("Could be a continuation header or a new item", Fx.EvP3),
        });
        var result = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var outcome = result.Outcome("header")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.Continuation, outcome.UnresolvedReason);
        var alignment = Assert.Single(result.Alignments, item => item.SubmittedRef == "header");
        Assert.Equal("sid-b6", alignment.ContainerStableId);
        Assert.NotEmpty(alignment.Sources);
        Assert.Contains(Fx.EvP3, alignment.Sources);
        Assert.DoesNotContain(result.Containers, container => container.Created);
    }

    [Fact]
    public void D3DistantAnswerCardBindsToStatedQuestionAndSubpartWithoutCreatingQuestion()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var questions = Questions(
            new JsonObject
            {
                ["ref"] = "read-6",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("6", Fx.EvP2),
                ["subparts"] = new JsonArray(SubpartReading("s62", "6(2)", Fx.EvP2,
                    PositionReading("ans62", "(2)", Fx.EvP4))),
            },
            new JsonObject
            {
                ["ref"] = "read-5",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
                ["subparts"] = new JsonArray(SubpartReading("s54", "5(4)", Fx.EvP2,
                    PositionReading("ans54", "(4)", Fx.EvP4))),
            });
        var result = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.False(result.HasRejections);
        Assert.Equal("sid-b6-2-r1", result.Outcome("ans62")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("ans62")!.Outcome);
        Assert.Equal("sid-b5-4-r1", result.Outcome("ans54")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("ans54")!.Outcome);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(3, result.Containers.Count(container => container.Kind == ExamRecordContainerKind.Question));
        Assert.Equal(6, result.Containers.Count(container => container.Kind == ExamRecordContainerKind.Subpart));
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void D4UnlabelledCoarseAnswerAreaIsUnresolvedDistantAnswerCardOnCompetingCandidates()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var coarse = Fx.CoarseEvidence("ev-d4-coarse", Fx.P4, new Fx.MatcherRegion(0.05, 0.835, 0.90, 0.07), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "shell",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "area",
                ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-d4-coarse") },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions, coarse));

        var outcome = result.Outcome("area")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.DistantAnswerCard, outcome.UnresolvedReason);
        var alignments = result.Alignments.Where(alignment => alignment.SubmittedRef == "area").ToList();
        Assert.Equal(2, alignments.Count);
        Assert.Equal(new[] { "sid-b5-4-r1", "sid-b6-2-r1" },
            alignments.Select(alignment => alignment.ContainerStableId!).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(alignments, alignment =>
        {
            Assert.Equal(ExamRecordAlignmentReason.DistantAnswerCard, alignment.Reason);
            Assert.NotEmpty(alignment.Sources);
            Assert.Contains("ev-d4-coarse", alignment.Sources);
            Assert.Equal(new[] { "sid-b5-4-r1", "sid-b6-2-r1" },
                alignment.Candidates.Select(candidate => candidate.StableId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        });
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void R1FivePositionReadingMatchesFourAndLeavesFifthUnresolvedOnItsCandidate()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        const string coarseId = "ev-coarse-p4-q5";
        var coarse = Fx.CoarseEvidence(coarseId, Fx.P4, new Fx.MatcherRegion(0.05, 0.60, 0.40, 0.32), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "r5q",
            ["paperSection"] = Fx.PendingFact("B", coarseId),
            ["printedNumber"] = Fx.PendingFact("5", coarseId),
            ["subparts"] = new JsonArray(
                SubpartReading("s51", "5(1)", coarseId, PositionReading("r1", "(1)", coarseId)),
                SubpartReading("s52", "5(2)", coarseId, PositionReading("r2", "(2)", coarseId)),
                SubpartReading("s53", "5(3)", coarseId,
                    PositionReading("r3u", "(3)", coarseId),
                    PositionReading("r3l", null, coarseId)),
                SubpartReading("s54", "5(4)", coarseId, PositionReading("r4", "(4)", coarseId))),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions, coarse));

        Assert.Equal("sid-b5", result.Outcome("r5q")!.StableId);
        Assert.Equal("sid-b5-1", result.Outcome("s51")!.StableId);
        Assert.Equal("sid-b5-2", result.Outcome("s52")!.StableId);
        Assert.Equal("sid-b5-3", result.Outcome("s53")!.StableId);
        Assert.Equal("sid-b5-4", result.Outcome("s54")!.StableId);
        Assert.Equal("sid-b5-1-r1", result.Outcome("r1")!.StableId);
        Assert.Equal("sid-b5-2-r1", result.Outcome("r2")!.StableId);
        Assert.Equal("sid-b5-3-r1", result.Outcome("r3u")!.StableId);
        Assert.Equal("sid-b5-4-r1", result.Outcome("r4")!.StableId);
        Assert.All(new[] { "r1", "r2", "r3u", "r4" },
            reference => Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome(reference)!.Outcome));
        var fifth = result.Outcome("r3l")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, fifth.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, fifth.UnresolvedReason);
        Assert.Null(fifth.StableId);
        var alignment = Assert.Single(result.Alignments, item => item.SubmittedRef == "r3l");
        Assert.Equal("sid-b5-3-r1", alignment.ContainerStableId);
        Assert.Equal(new[] { coarseId, Fx.EvCropB5_3 },
            alignment.Sources.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Contains("approximate", alignment.Note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
        Assert.DoesNotContain(result.Containers, container =>
            container.Kind == ExamRecordContainerKind.ResponsePosition && container.OwnerSubpartStableId == "sid-b5-3" &&
            container.StableId != "sid-b5-3-r1");
    }

    [Fact]
    public void R1FourPositionVerifiedCropReadingMatchesTheSameStableIdentifiers()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var crops = new[]
        {
            Fx.CropEvidence("ev-r4-1", Fx.P4, Fx.RegionB5_1, Fx.RegionIdB5_1, Fx.CropDigestB5_1, Fx.DigestP4),
            Fx.CropEvidence("ev-r4-2", Fx.P4, Fx.RegionB5_2, Fx.RegionIdB5_2, Fx.CropDigestB5_2, Fx.DigestP4),
            Fx.CropEvidence("ev-r4-3", Fx.P4, Fx.RegionB5_3, Fx.RegionIdB5_3, Fx.CropDigestB5_3, Fx.DigestP4),
            Fx.CropEvidence("ev-r4-4", Fx.P4, Fx.RegionB5_4, Fx.RegionIdB5_4, Fx.CropDigestB5_4, Fx.DigestP4),
        };
        var questions = Questions(new JsonObject
        {
            ["ref"] = "r4q",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(
                SubpartReading("sa", "5(1)", Fx.EvP2, PositionReading("a", "(1)", "ev-r4-1")),
                SubpartReading("sb", "5(2)", Fx.EvP2, PositionReading("b", "(2)", "ev-r4-2")),
                SubpartReading("sc", "5(3)", Fx.EvP2, PositionReading("c", "(3)", "ev-r4-3")),
                SubpartReading("sd", "5(4)", Fx.EvP2, PositionReading("d", "(4)", "ev-r4-4"))),
        });
        var evidence = crops.Cast<JsonObject>().ToArray();
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-04"), questions, evidence));

        Assert.Equal("sid-b5-1-r1", result.Outcome("a")!.StableId);
        Assert.Equal("sid-b5-2-r1", result.Outcome("b")!.StableId);
        Assert.Equal("sid-b5-3-r1", result.Outcome("c")!.StableId);
        Assert.Equal("sid-b5-4-r1", result.Outcome("d")!.StableId);
        Assert.All(new[] { "a", "b", "c", "d" },
            reference => Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome(reference)!.Outcome));
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Lineages);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void R2aAndL3RealSplitRetiresPredecessorAndRequiresFreshBoundaryEvidence()
    {
        var body = Fx.BaseBodyWithAlignment("sid-b5-3-r1", "competing_boundaries", new[] { Fx.EvCropB5_3 }, new[] { "qb5.3.r1" });
        var scope = Fx.Scope(body);
        var splitA = Fx.CropEvidence("ev-split-a", Fx.P4, new Fx.MatcherRegion(0.05, 0.76, 0.40, 0.03),
            Fx.GuidFor("region:split-a"), Fx.Sha("crop:split-a"), Fx.DigestP4);
        var splitB = Fx.CropEvidence("ev-split-b", Fx.P4, new Fx.MatcherRegion(0.05, 0.79, 0.40, 0.03),
            Fx.GuidFor("region:split-b"), Fx.Sha("crop:split-b"), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(TeacherSubpart("s53", "5(3)", Fx.EvP2,
                SplitPosition("d1", "sid-b5-3-r1", "ev-split-a", freshMark: false),
                SplitPosition("d2", "sid-b5-3-r1", "ev-split-b", freshMark: true))),
        });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-b5-3-r1a", "sid-b5-3-r1b"));
        var result = matcher.Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, splitA, splitB));

        Assert.Equal(ExamRecordMatchOutcome.Created, result.Outcome("d1")!.Outcome);
        Assert.Equal(ExamRecordMatchOutcome.Created, result.Outcome("d2")!.Outcome);
        Assert.Equal("sid-b5-3-r1a", result.Outcome("d1")!.StableId);
        Assert.Equal("sid-b5-3-r1b", result.Outcome("d2")!.StableId);
        Assert.Equal(2, result.Lineages.Count);
        Assert.All(result.Lineages, lineage =>
        {
            Assert.Equal(ExamRecordContainerKind.ResponsePosition, lineage.Kind);
            var link = Assert.Single(lineage.Predecessors);
            Assert.Equal("split", link.Kind);
            Assert.Equal("sid-b5-3-r1", link.PredecessorStableId);
            var binding = Assert.Single(link.Evidence);
            Assert.Equal("v1", binding.SourceVersion);
            Assert.Equal(Fx.DigestP4, binding.SourceDigest);
            Assert.Equal("verified_crop", binding.LocatorKind);
            Assert.True(binding.Fresh);
            Assert.False(binding.Approximate);
            Assert.NotNull(binding.RegionId);
            Assert.NotNull(binding.CropDigest);
        });
        Assert.Contains("sid-b5-3-r1", result.RetiredStableIds);
        Assert.Contains("sid-b5-3-r1", result.ResolvedAlignmentStableIds);
        Assert.DoesNotContain(result.Alignments, alignment => alignment.ContainerStableId == "sid-b5-3-r1");
        Assert.DoesNotContain(result.Containers, container => container.StableId == "sid-b5-3-r1");
        Assert.Contains(result.Containers, container =>
            container.StableId == "sid-b5-3-r1a" && container.Created && !container.Matched &&
            container.Lineage is not null && container.OwnerSubpartStableId == "sid-b5-3");
        Assert.Contains(result.Containers, container =>
            container.StableId == "sid-b5-3-r1b" && container.Created && !container.Matched &&
            container.Lineage is not null && container.OwnerSubpartStableId == "sid-b5-3");
        var unallocated = Assert.Single(result.UnallocatedDescendants);
        Assert.Equal("sid-b5-3-r1a", unallocated.StableId);
        Assert.Equal(ExamRecordContainerKind.ResponsePosition, unallocated.Kind);
        Assert.Equal(8, result.EffectiveAnswerAreaTotal);
        Assert.Empty(result.Memberships);
    }

    private static JsonObject SplitPosition(string reference, string predecessor, string evidence, bool freshMark)
    {
        var position = new JsonObject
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
            ["printedLabel"] = freshMark ? Fx.TeacherFact("(3)", "transcription", evidence) : Fx.PendingFact("(3)", evidence),
            ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", evidence) },
        };
        if (freshMark)
        {
            position["originalMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = reference + ".m1",
                ["value"] = Fx.TeacherFact(1, "transcription", evidence),
                ["maximum"] = Fx.TeacherFact(2, "transcription", evidence),
                ["basis"] = Fx.TeacherFact("recorded", "transcription", evidence),
            });
        }
        return position;
    }

    [Fact]
    public void R2bAuthorizedCorrectionRemovesUnresolvedAlignmentWithoutSplit()
    {
        var body = Fx.BaseBodyWithAlignment("sid-b5-3-r1", "competing_boundaries", new[] { Fx.EvCropB5_3 }, new[] { "qb5.3.r1" });
        var scope = Fx.Scope(body);
        var workingSpace = Fx.CropEvidence("ev-working-space", Fx.P4, new Fx.MatcherRegion(0.05, 0.79, 0.40, 0.03),
            Fx.GuidFor("region:working-space"), Fx.Sha("crop:working-space"), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "resolve",
                ["stableId"] = "sid-b5-3-r1",
                ["response"] = new JsonObject { ["uncertainty"] = Fx.TeacherFact("none", "review", "ev-working-space") },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, workingSpace));

        var outcome = result.Outcome("resolve")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
        Assert.Equal("sid-b5-3-r1", outcome.StableId);
        Assert.Contains("sid-b5-3-r1", result.ResolvedAlignmentStableIds);
        Assert.DoesNotContain(result.Alignments, alignment => alignment.ContainerStableId == "sid-b5-3-r1");
        Assert.Empty(result.Lineages);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Contains(result.Containers, container =>
            container.StableId == "sid-b5-3-r1" && container.ResolvedAlignment);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void R2cSinglePartCorrectionMapsFreshReferenceToExistingPositionAndPreservesOthers()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var correctionEvidence = Fx.CropEvidence("ev-r2c", Fx.P4, Fx.RegionB5_4,
            Fx.GuidFor("region:r2c"), Fx.Sha("crop:r2c"), Fx.DigestP4);
        var correction = Fx.CorrectionFact("7", new[] { "ev-r2c" },
            "/questions/1/subparts/3/responsePositions/0/response/finalAnswer", "4", new[] { "ev-r2c" });
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.TeacherFact("B", "transcription", Fx.EvP2),
            ["printedNumber"] = Fx.TeacherFact("5", "transcription", Fx.EvP2),
            ["subparts"] = new JsonArray(TeacherSubpart("s54", "5(4)", Fx.EvP2, new JsonObject
            {
                ["ref"] = "x1",
                ["printedLabel"] = Fx.PendingFact("(4)", "ev-r2c"),
                ["response"] = new JsonObject { ["finalAnswer"] = correction },
            })),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, correctionEvidence));

        var outcome = result.Outcome("x1")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
        Assert.Equal("sid-b5-4-r1", outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Lineages);
        Assert.Empty(result.RetiredStableIds);
        Assert.Equal(7, result.Containers.Count(container => container.Kind == ExamRecordContainerKind.ResponsePosition));
        var binding = Assert.Single(result.NewEvidence);
        Assert.Equal("ev-r2c", binding.Id);
        Assert.True(binding.Fresh);
        Assert.Equal(Fx.DigestP4, binding.SourceDigest);
    }

    [Fact]
    public void R3SharedCheckOverTwoBlanksLeavesTwoPositionsAndOneSharedMark()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var cropA = Fx.CropEvidence(Fx.EvCropB6_1a, Fx.P4, Fx.RegionB6_1a, Fx.RegionIdB6_1a, Fx.CropDigestB6_1a, Fx.DigestP4);
        var cropB = Fx.CropEvidence(Fx.EvCropB6_1b, Fx.P4, Fx.RegionB6_1b, Fx.RegionIdB6_1b, Fx.CropDigestB6_1b, Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["subparts"] = new JsonArray(TeacherSubpart("s61", "6(1)", Fx.EvP2,
                SplitPosition("ra", "sid-b6-1-r1", Fx.EvCropB6_1a, freshMark: false),
                SplitPosition("rb", "sid-b6-1-r1", Fx.EvCropB6_1b, freshMark: false))),
            ["sharedMarks"] = new JsonArray(new JsonObject
            {
                ["id"] = "q6.sm1",
                ["value"] = Fx.TeacherFact(1, "transcription", Fx.EvCropB6_1a, Fx.EvCropB6_1b),
                ["maximum"] = Fx.TeacherFact(2, "transcription", Fx.EvCropB6_1a, Fx.EvCropB6_1b),
                ["basis"] = Fx.TeacherFact("recorded", "transcription", Fx.EvCropB6_1a, Fx.EvCropB6_1b),
                ["notation"] = Fx.TeacherFact("1/2", "transcription", Fx.EvCropB6_1a, Fx.EvCropB6_1b),
                ["appliesTo"] = new JsonArray("ra", "rb"),
            }),
        });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-b6-1-r1a", "sid-b6-1-r1b", "sid-b6-1-sm1"));
        var result = matcher.Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, cropA, cropB));

        Assert.Equal("sid-b6-1-r1a", result.Outcome("ra")!.StableId);
        Assert.Equal("sid-b6-1-r1b", result.Outcome("rb")!.StableId);
        Assert.Equal("sid-b6-1-sm1", result.Outcome("q6.sm1")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Created, result.Outcome("q6.sm1")!.Outcome);
        Assert.Equal(2, result.Containers.Count(container => container.Kind == ExamRecordContainerKind.ResponsePosition &&
            container.OwnerSubpartStableId == "sid-b6-1"));
        var sharedMark = Assert.Single(result.Containers, container => container.Kind == ExamRecordContainerKind.SharedMark);
        Assert.Equal("sid-b6-1-sm1", sharedMark.StableId);
        var membership = Assert.Single(result.Memberships);
        Assert.Equal("sid-b6-1-sm1", membership.ContainerStableId);
        Assert.Equal(ExamRecordContainerKind.SharedMark, membership.Kind);
        Assert.Equal(new[] { "sid-b6-1-r1a", "sid-b6-1-r1b" },
            membership.MemberStableIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Equal(8, result.EffectiveAnswerAreaTotal);
        Assert.Empty(result.UnallocatedDescendants);
        Assert.Contains("sid-b6-1-r1", result.RetiredStableIds);
    }

    [Fact]
    public void R3SharedMarkNeverMergesPositionsAndDuplicateOrRetiredMembersAreRejected()
    {
        var baseScope = Fx.Scope(Fx.BaseBody());
        var singleMember = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["sharedMarks"] = new JsonArray(new JsonObject
            {
                ["id"] = "sm-one",
                ["value"] = Fx.PendingFact(1, Fx.EvCoarseB6_1),
                ["maximum"] = Fx.PendingFact(2, Fx.EvCoarseB6_1),
                ["basis"] = Fx.PendingFact("recorded", Fx.EvCoarseB6_1),
                ["appliesTo"] = new JsonArray("qb6.1.r1"),
            }),
        }));
        var singleResult = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-sm-one")).Match(baseScope, singleMember);
        var singleOutcome = singleResult.Outcome("sm-one")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, singleOutcome.Outcome);
        Assert.Equal("sid-sm-one", singleOutcome.StableId);
        var singleMembership = Assert.Single(singleResult.Memberships);
        Assert.Equal("sid-sm-one", singleMembership.ContainerStableId);
        Assert.Equal(new[] { "sid-b6-1-r1" }, singleMembership.MemberStableIds.ToArray());
        Assert.DoesNotContain(singleResult.Containers, container =>
            container.Created && container.Kind == ExamRecordContainerKind.ResponsePosition);
        Assert.Equal(7, singleResult.EffectiveAnswerAreaTotal);

        var duplicate = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["scoreGroups"] = new JsonArray(new JsonObject
            {
                ["id"] = "sg-dup",
                ["earned"] = Fx.PendingFact(1, Fx.EvCoarseB6_1),
                ["maximum"] = Fx.PendingFact(4, Fx.EvCoarseB6_1),
                ["basis"] = Fx.PendingFact("reconstructed", Fx.EvCoarseB6_1),
                ["members"] = new JsonArray("qb6.1.r1", "qb6.1.r1"),
            }),
        }));
        var duplicateResult = new ExamRecordMatcher().Match(baseScope, duplicate);
        Assert.Equal(ExamRecordRejectionCode.DuplicateMember, duplicateResult.Outcome("sg-dup")!.Rejection);
        Assert.DoesNotContain(duplicateResult.Containers, container => container.Created);

        var splitBody = Fx.BaseBodyAfterB6Split();
        var splitScope = Fx.Scope(splitBody, retired: new[] { "sid-b6-1-r1" }, expiredRefs: new[] { "qb6.1.r1" });
        var retiredMembers = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["scoreGroups"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "sg-retired",
                    ["earned"] = Fx.PendingFact(1, Fx.EvCoarseB6_1),
                    ["maximum"] = Fx.PendingFact(4, Fx.EvCoarseB6_1),
                    ["basis"] = Fx.PendingFact("reconstructed", Fx.EvCoarseB6_1),
                    ["members"] = new JsonArray("sid-b6-1-r1"),
                },
                new JsonObject
                {
                    ["id"] = "sg-expired",
                    ["earned"] = Fx.PendingFact(1, Fx.EvCoarseB6_1),
                    ["maximum"] = Fx.PendingFact(4, Fx.EvCoarseB6_1),
                    ["basis"] = Fx.PendingFact("reconstructed", Fx.EvCoarseB6_1),
                    ["members"] = new JsonArray("qb6.1.r1"),
                }),
        }));
        var retiredResult = new ExamRecordMatcher().Match(splitScope, retiredMembers);
        Assert.Equal(ExamRecordRejectionCode.RetiredStableId, retiredResult.Outcome("sg-retired")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ExpiredReference, retiredResult.Outcome("sg-expired")!.Rejection);
        Assert.DoesNotContain(retiredResult.Containers, container => container.Created);
    }

    [Fact]
    public void L1RenumberingCorrectionKeepsSameStableIdentityAndNoLineage()
    {
        var body = Fx.BaseBodyWithRenumberedB5();
        var scope = Fx.Scope(body);
        var crop = Fx.CropEvidence("ev-l1", Fx.P2, new Fx.MatcherRegion(0.10, 0.10, 0.40, 0.06),
            Fx.GuidFor("region:l1"), Fx.Sha("crop:l1"), Fx.DigestP2);
        var correction = Fx.CorrectionFact("5", new[] { "ev-l1" }, "/questions/1/printedNumber", "15", new[] { "ev-l1" });
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["printedNumber"] = correction,
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, crop));

        var outcome = result.Outcome("q5")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
        Assert.Equal("sid-b5", outcome.StableId);
        Assert.Empty(result.Lineages);
        Assert.Empty(result.RetiredStableIds);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Contains(result.Containers, container => container.StableId == "sid-b5");
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void L1RenumberingCorrectionKeepsPositionReadingMatched()
    {
        var body = Fx.BaseBodyWithRenumberedB5();
        var scope = Fx.Scope(body);
        var crop = Fx.CropEvidence("ev-x1", Fx.P4, Fx.RegionB5_4,
            Fx.GuidFor("region:x1"), Fx.Sha("crop:x1"), Fx.DigestP4);
        var correction = Fx.CorrectionFact("5", new[] { "ev-x1" }, "/questions/1/printedNumber", "15", new[] { "ev-x1" });
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["printedNumber"] = correction,
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s54",
                ["printedPath"] = Fx.PendingFact("5(4)", Fx.EvP2),
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "x1",
                    ["printedLabel"] = Fx.PendingFact("(4)", "ev-x1"),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-x1") },
                }),
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, crop));

        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("q5")!.Outcome);
        Assert.Equal("sid-b5", result.Outcome("q5")!.StableId);
        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("s54")!.Outcome);
        Assert.Equal("sid-b5-4", result.Outcome("s54")!.StableId);
        var position = result.Outcome("x1")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, position.Outcome);
        Assert.Equal("sid-b5-4-r1", position.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void L2ReorderingAndRekeyedReferencesKeepStableIdentifiersAndMembership()
    {
        var body = Fx.Clone(Fx.BaseBody());
        var originalQuestions = body["questions"]!.AsArray();
        var reordered = new JsonArray(
            JsonNode.Parse(originalQuestions[2]!.ToJsonString()),
            JsonNode.Parse(originalQuestions[1]!.ToJsonString()),
            JsonNode.Parse(originalQuestions[0]!.ToJsonString()));
        body["questions"] = reordered;
        var scope = Fx.Scope(body);
        var questions = Questions(
            new JsonObject
            {
                ["ref"] = "read6",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("6", Fx.EvP2),
                ["subparts"] = new JsonArray(
                    SubpartReading("s62", "6(2)", Fx.EvP2, PositionReading("p62", "(2)", Fx.EvP4)),
                    SubpartReading("s61", "6(1)", Fx.EvP2, PositionReading("p61", "(1)", Fx.EvP4))),
            },
            new JsonObject
            {
                ["ref"] = "read5",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
                ["subparts"] = new JsonArray(
                    SubpartReading("s54", "5(4)", Fx.EvP2, PositionReading("p54", "(4)", Fx.EvP4)),
                    SubpartReading("s53", "5(3)", Fx.EvP2, PositionReading("p53", "(3)", Fx.EvP4)),
                    SubpartReading("s52", "5(2)", Fx.EvP2, PositionReading("p52", "(2)", Fx.EvP4)),
                    SubpartReading("s51", "5(1)", Fx.EvP2, PositionReading("p51", "(1)", Fx.EvP4))),
            });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-07"), questions));

        Assert.Equal("sid-b6", result.Outcome("read6")!.StableId);
        Assert.Equal("sid-b5", result.Outcome("read5")!.StableId);
        Assert.Equal("sid-b6-2", result.Outcome("s62")!.StableId);
        Assert.Equal("sid-b6-1", result.Outcome("s61")!.StableId);
        Assert.Equal("sid-b5-4", result.Outcome("s54")!.StableId);
        Assert.Equal("sid-b5-3", result.Outcome("s53")!.StableId);
        Assert.Equal("sid-b5-2", result.Outcome("s52")!.StableId);
        Assert.Equal("sid-b5-1", result.Outcome("s51")!.StableId);
        Assert.Equal("sid-b6-2-r1", result.Outcome("p62")!.StableId);
        Assert.Equal("sid-b6-1-r1", result.Outcome("p61")!.StableId);
        Assert.Equal("sid-b5-4-r1", result.Outcome("p54")!.StableId);
        Assert.Equal("sid-b5-3-r1", result.Outcome("p53")!.StableId);
        Assert.Equal("sid-b5-2-r1", result.Outcome("p52")!.StableId);
        Assert.Equal("sid-b5-1-r1", result.Outcome("p51")!.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Lineages);
        Assert.Empty(result.RetiredStableIds);
        var stableIds = result.Containers.Select(container => container.StableId).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            "sid-a5", "sid-a5-r1", "sid-b5", "sid-b5-1", "sid-b5-1-r1", "sid-b5-2", "sid-b5-2-r1",
            "sid-b5-3", "sid-b5-3-r1", "sid-b5-4", "sid-b5-4-r1", "sid-b6", "sid-b6-1", "sid-b6-1-r1",
            "sid-b6-2", "sid-b6-2-r1",
        }, stableIds);
    }

    [Fact]
    public void L4RealMergeRetiresPredecessorsAndSharedMarkAndRequiresFreshEvidenceForMarks()
    {
        var body = Fx.BaseBodyAfterB6Split();
        var scope = Fx.Scope(body, retired: new[] { "sid-b6-1-r1" }, currentPages: Fx.CurrentPages());
        var mergeCrop = Fx.CropEvidence("ev-merge-crop", Fx.P4, new Fx.MatcherRegion(0.55, 0.60, 0.40, 0.20),
            Fx.GuidFor("region:merge"), Fx.Sha("crop:merge"), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["subparts"] = new JsonArray(TeacherSubpart("s61", "6(1)", Fx.EvP2,
                MergePosition("m1", new[] { "sid-b6-1-r1a", "sid-b6-1-r1b" }, "ev-merge-crop", staleMark: null))),
        });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-b6-1-r1m"));
        var result = matcher.Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, mergeCrop));

        var outcome = result.Outcome("m1")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, outcome.Outcome);
        Assert.Equal("sid-b6-1-r1m", outcome.StableId);
        var lineage = Assert.Single(result.Lineages);
        Assert.Equal("sid-b6-1-r1m", lineage.StableId);
        Assert.Equal(2, lineage.Predecessors.Count);
        Assert.All(lineage.Predecessors, link =>
        {
            Assert.Equal("merge", link.Kind);
            Assert.Equal("ev-merge-crop", Assert.Single(link.Evidence).Id);
            Assert.True(link.Evidence[0].Fresh);
        });
        Assert.Equal(new[] { "sid-b6-1-r1a", "sid-b6-1-r1b" },
            lineage.Predecessors.Select(link => link.PredecessorStableId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Contains("sid-b6-1-r1a", result.RetiredStableIds);
        Assert.Contains("sid-b6-1-r1b", result.RetiredStableIds);
        Assert.Contains("sid-b6-1-sm1", result.RetiredStableIds);
        Assert.Contains("sid-b6-1-r1", result.RetiredStableIds);
        Assert.DoesNotContain(result.Containers, container => container.StableId is "sid-b6-1-r1a" or "sid-b6-1-r1b" or "sid-b6-1-sm1");
        Assert.Contains(result.Containers, container =>
            container.StableId == "sid-b6-1-r1m" && container.Created && container.Lineage is not null &&
            container.OwnerSubpartStableId == "sid-b6-1");
        Assert.Empty(result.Memberships);
        var detached = Assert.Single(result.DetachedMemberships);
        Assert.Equal("sid-b6-1-sm1", detached.ContainerStableId);
        Assert.Equal(ExamRecordContainerKind.SharedMark, detached.Kind);
        Assert.Equal("predecessor_retired", detached.Reason);
        Assert.Equal(new[] { "sid-b6-1-r1a", "sid-b6-1-r1b" },
            detached.MemberStableIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        var unallocated = Assert.Single(result.UnallocatedDescendants);
        Assert.Equal("sid-b6-1-r1m", unallocated.StableId);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);

        var staleMarkQuestions = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["subparts"] = new JsonArray(TeacherSubpart("s61", "6(1)", Fx.EvP2,
                MergePosition("m1", new[] { "sid-b6-1-r1a", "sid-b6-1-r1b" }, "ev-merge-crop", staleMark: Fx.EvCropB6_1a))),
        });
        var staleResult = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-b6-1-r1m")).Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), staleMarkQuestions, mergeCrop));
        Assert.Equal(ExamRecordMatchOutcome.Rejected, staleResult.Outcome("m1")!.Outcome);
        Assert.Equal(ExamRecordRejectionCode.StaleLineage, staleResult.Outcome("m1")!.Rejection);
        Assert.Empty(staleResult.Lineages);
        Assert.DoesNotContain(staleResult.Containers, container => container.Created);
        Assert.DoesNotContain("sid-b6-1-r1a", staleResult.RetiredStableIds);
        Assert.Contains(staleResult.Containers, container => container.StableId == "sid-b6-1-r1a");
    }

    private static JsonObject MergePosition(string reference, string[] predecessors, string evidence, string? staleMark)
    {
        var position = new JsonObject
        {
            ["ref"] = reference,
            ["lineage"] = new JsonObject
            {
                ["predecessors"] = new JsonArray(predecessors.Select(predecessor => (JsonNode?)new JsonObject
                {
                    ["kind"] = "merge",
                    ["stableId"] = predecessor,
                    ["evidence"] = new JsonArray(evidence),
                }).ToArray()),
            },
            ["printedLabel"] = Fx.PendingFact("(1)", evidence),
            ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", evidence) },
        };
        if (staleMark is not null)
        {
            position["originalMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = reference + ".m1",
                ["value"] = Fx.TeacherFact(1, "transcription", staleMark),
                ["maximum"] = Fx.TeacherFact(2, "transcription", staleMark),
                ["basis"] = Fx.TeacherFact("recorded", "transcription", staleMark),
            });
        }
        return position;
    }

    [Fact]
    public void L5DisputedSplitStaysUnresolvedAndBlocksMembershipChanges()
    {
        var body = Fx.BaseBodyWithAlignment("sid-b5-3-r1", "competing_boundaries", new[] { Fx.EvCropB5_3 }, new[] { "qb5.3.r1" });
        var scope = Fx.Scope(body);
        var coarse = Fx.CoarseEvidence("ev-coarse-split", Fx.P4, new Fx.MatcherRegion(0.05, 0.76, 0.40, 0.06), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(TeacherSubpart("s53", "5(3)", Fx.EvP2,
                SplitPosition("da", "sid-b5-3-r1", "ev-coarse-split", freshMark: false),
                SplitPosition("db", "sid-b5-3-r1", "ev-coarse-split", freshMark: false))),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, coarse));

        Assert.Equal(ExamRecordMatchOutcome.Unresolved, result.Outcome("da")!.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, result.Outcome("da")!.UnresolvedReason);
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, result.Outcome("db")!.Outcome);
        Assert.Empty(result.Lineages);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.ResolvedAlignmentStableIds);
        var alignment = Assert.Single(result.Alignments);
        Assert.Equal("sid-b5-3-r1", alignment.ContainerStableId);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, alignment.Reason);
        Assert.Contains("ev-coarse-split", alignment.Sources);
        Assert.Contains(result.Containers, container => container.StableId == "sid-b5-3-r1");
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);

        var groupAttempt = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["scoreGroups"] = new JsonArray(new JsonObject
            {
                ["id"] = "sg-blocked",
                ["earned"] = Fx.PendingFact(1, Fx.EvCropB5_3),
                ["maximum"] = Fx.PendingFact(2, Fx.EvCropB5_3),
                ["basis"] = Fx.PendingFact("reconstructed", Fx.EvCropB5_3),
                ["members"] = new JsonArray("qb5.3.r1"),
            }),
        }));
        var blocked = new ExamRecordMatcher().Match(scope, groupAttempt);
        Assert.Equal(ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope, blocked.Outcome("sg-blocked")!.Rejection);
    }

    [Fact]
    public void L6ChangeOfOwnerRequiresAuthorizedCorrectionAndDropsFormerOwnerMembership()
    {
        var body = Fx.BaseBodyWithQuestion6Membership();
        var scope = Fx.Scope(body);
        var crop = Fx.CropEvidence("ev-l6-crop", Fx.P4, Fx.RegionB6_1,
            Fx.GuidFor("region:l6"), Fx.Sha("crop:l6"), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["subparts"] = new JsonArray(TeacherSubpart("s62", "6(2)", Fx.EvP2, new JsonObject
            {
                ["ref"] = "moved",
                ["stableId"] = "sid-b6-1-r1",
                ["printedLabel"] = Fx.TeacherFact("(1)", "transcription", "ev-l6-crop"),
            })),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, crop));

        var outcome = result.Outcome("moved")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
        Assert.Equal("sid-b6-1-r1", outcome.StableId);
        Assert.Empty(result.Lineages);
        Assert.Empty(result.RetiredStableIds);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        var moved = Assert.Single(result.Containers, container => container.StableId == "sid-b6-1-r1");
        Assert.Equal("sid-b6", moved.OwnerQuestionStableId);
        Assert.Equal("sid-b6-2", moved.OwnerSubpartStableId);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
        var sharedMarkMembership = Assert.Single(result.Memberships, entry => entry.ContainerStableId == "sid-b6-1-sm1");
        Assert.Equal(new[] { "sid-b6-2-r1" }, sharedMarkMembership.MemberStableIds.ToArray());
        var scoreGroupMembership = Assert.Single(result.Memberships, entry => entry.ContainerStableId == "sid-b6-sg1");
        Assert.Equal(new[] { "sid-b6-2-r1" }, scoreGroupMembership.MemberStableIds.ToArray());
        Assert.Equal(2, result.DetachedMemberships.Count);
        Assert.All(result.DetachedMemberships, entry =>
        {
            Assert.Equal("owner_changed", entry.Reason);
            Assert.Equal(new[] { "sid-b6-1-r1" }, entry.MemberStableIds.ToArray());
        });
        Assert.Contains(result.DetachedMemberships, entry => entry.ContainerStableId == "sid-b6-1-sm1");
        Assert.Contains(result.DetachedMemberships, entry => entry.ContainerStableId == "sid-b6-sg1");

        var unauthorized = Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["subparts"] = new JsonArray(TeacherSubpart("s62", "6(2)", Fx.EvP2, new JsonObject
            {
                ["ref"] = "moved",
                ["stableId"] = "sid-b6-1-r1",
                ["printedLabel"] = Fx.PendingFact("(1)", "ev-l6-crop"),
            })),
        }));
        var unauthorizedResult = new ExamRecordMatcher().Match(scope, unauthorized);
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, unauthorizedResult.Outcome("moved")!.Rejection);

        var ambiguousBase = Fx.BaseBody();
        var ambiguousScope = Fx.Scope(ambiguousBase);
        var ambiguousSub = Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), Questions(new JsonObject
        {
            ["ref"] = "shell",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "moved",
                ["stableId"] = "sid-b6-1-r1",
                ["printedLabel"] = Fx.TeacherFact("(1)", "transcription", "ev-l6-crop"),
            }),
        }), crop);
        var ambiguous = new ExamRecordMatcher().Match(ambiguousScope, ambiguousSub);
        var ambiguousOutcome = ambiguous.Outcome("moved")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, ambiguousOutcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, ambiguousOutcome.UnresolvedReason);
        var alignment = Assert.Single(ambiguous.Alignments, item => item.ContainerStableId == "sid-b6-1-r1");
        Assert.NotEmpty(alignment.Sources);
        var unchanged = Assert.Single(ambiguous.Containers, container => container.StableId == "sid-b6-1-r1");
        Assert.Equal("sid-b6-1", unchanged.OwnerSubpartStableId);
        Assert.Equal(7, ambiguous.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void O1WholeQuestionAndDetailedSubpartsConvergeInBothOrders()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        const string coarseId = "ev-coarse-b5";
        var coarse = Fx.CoarseEvidence(coarseId, Fx.P4, new Fx.MatcherRegion(0.05, 0.60, 0.40, 0.32), Fx.DigestP4);

        var wholeQuestion = Questions(new JsonObject
        {
            ["ref"] = "w0",
            ["paperSection"] = Fx.PendingFact("B", coarseId),
            ["printedNumber"] = Fx.PendingFact("5", coarseId),
            ["statement"] = Fx.PendingFact("Whole question capture", coarseId),
            ["subparts"] = new JsonArray(
                SubpartReading("w1", "5(1)", coarseId, PositionReading("w1r", "(1)", coarseId)),
                SubpartReading("w2", "5(2)", coarseId, PositionReading("w2r", "(2)", coarseId)),
                SubpartReading("w3", "5(3)", coarseId, PositionReading("w3r", "(3)", coarseId)),
                SubpartReading("w4", "5(4)", coarseId, PositionReading("w4r", "(4)", coarseId))),
        });
        var wholeResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-06"), wholeQuestion, coarse));

        var crops = new[]
        {
            Fx.CropEvidence("ev-d1", Fx.P4, Fx.RegionB5_1, Fx.RegionIdB5_1, Fx.CropDigestB5_1, Fx.DigestP4),
            Fx.CropEvidence("ev-d2", Fx.P4, Fx.RegionB5_2, Fx.RegionIdB5_2, Fx.CropDigestB5_2, Fx.DigestP4),
            Fx.CropEvidence("ev-d3", Fx.P4, Fx.RegionB5_3, Fx.RegionIdB5_3, Fx.CropDigestB5_3, Fx.DigestP4),
            Fx.CropEvidence("ev-d4", Fx.P4, Fx.RegionB5_4, Fx.RegionIdB5_4, Fx.CropDigestB5_4, Fx.DigestP4),
        };
        var detailed = Questions(new JsonObject
        {
            ["ref"] = "d0",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(
                SubpartReading("d51", "5(1)", Fx.EvP2, PositionReading("d1", "(1)", "ev-d1")),
                SubpartReading("d52", "5(2)", Fx.EvP2, PositionReading("d2", "(2)", "ev-d2")),
                SubpartReading("d53", "5(3)", Fx.EvP2, PositionReading("d3", "(3)", "ev-d3")),
                SubpartReading("d54", "5(4)", Fx.EvP2, PositionReading("d4", "(4)", "ev-d4"))),
        });
        var detailedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-07"), detailed, crops));

        Assert.Equal("sid-b5", wholeResult.Outcome("w0")!.StableId);
        Assert.Equal("sid-b5", detailedResult.Outcome("d0")!.StableId);
        var wholePositions = new[] { "w1r", "w2r", "w3r", "w4r" }
            .Select(reference => wholeResult.Outcome(reference)!.StableId).ToArray();
        var detailedPositions = new[] { "d1", "d2", "d3", "d4" }
            .Select(reference => detailedResult.Outcome(reference)!.StableId).ToArray();
        Assert.Equal(new[] { "sid-b5-1-r1", "sid-b5-2-r1", "sid-b5-3-r1", "sid-b5-4-r1" }, wholePositions);
        Assert.Equal(wholePositions, detailedPositions);
        Assert.Equal("sid-b5-1", wholeResult.Outcome("w1")!.StableId);
        Assert.Equal("sid-b5-1", detailedResult.Outcome("d51")!.StableId);
        Assert.DoesNotContain(wholeResult.Containers, container => container.Created);
        Assert.DoesNotContain(detailedResult.Containers, container => container.Created);
        Assert.Equal(wholeResult.EffectiveAnswerAreaTotal, detailedResult.EffectiveAnswerAreaTotal);
        Assert.Equal(7, detailedResult.EffectiveAnswerAreaTotal);
        Assert.Empty(wholeResult.Lineages);
        Assert.Empty(detailedResult.Lineages);
    }

    [Fact]
    public void LabelWithEvidenceOnAnUnrelatedPageDoesNotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "shell",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "probe-page",
                ["printedLabel"] = Fx.PendingFact("(4)", Fx.EvP1),
                ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvP1) },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var outcome = result.Outcome("probe-page")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void LabelWithAnUnrelatedCoarseRegionDoesNotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var unrelated = Fx.CoarseEvidence("ev-probe-unrelated", Fx.P4,
            new Fx.MatcherRegion(0.60, 0.05, 0.30, 0.05), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "shell",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "probe-coarse",
                ["printedLabel"] = Fx.PendingFact("(4)", "ev-probe-unrelated"),
                ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-probe-unrelated") },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions, unrelated));

        var outcome = result.Outcome("probe-coarse")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void SectionNumberPathReadingWithEvidenceOnAnUnrelatedPageDoesNotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "probe-q",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(SubpartReading("probe-s", "5(4)", Fx.EvP2,
                PositionReading("probe-pos", "(4)", Fx.EvP1))),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal("sid-b5", result.Outcome("probe-q")!.StableId);
        Assert.Equal("sid-b5-4", result.Outcome("probe-s")!.StableId);
        var outcome = result.Outcome("probe-pos")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void LabelWithEmptyEvidenceDoesNotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "shell",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "probe-empty",
                ["printedLabel"] = Fx.PendingFact("(4)"),
                ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered") },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var outcome = result.Outcome("probe-empty")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void ClaimWithEmptyEvidenceCannotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "probe-q",
            ["paperSection"] = Fx.PendingFact("B"),
            ["printedNumber"] = Fx.PendingFact("5"),
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "probe-s",
                ["printedPath"] = Fx.PendingFact("5(4)"),
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "probe-pos",
                    ["printedLabel"] = Fx.PendingFact("(4)"),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered") },
                }),
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal("sid-b5", result.Outcome("probe-q")!.StableId);
        Assert.Equal("sid-b5-4", result.Outcome("probe-s")!.StableId);
        var outcome = result.Outcome("probe-pos")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void LabelInAnotherPaperSectionDoesNotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "probe-section",
            ["paperSection"] = Fx.PendingFact("A", Fx.EvP1),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP1),
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "probe-section-pos",
                ["printedLabel"] = Fx.PendingFact("(4)", Fx.EvP4),
                ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvP4) },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal("sid-a5", result.Outcome("probe-section")!.StableId);
        var outcome = result.Outcome("probe-section-pos")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, outcome.Outcome);
        Assert.NotEqual("sid-b5-4-r1", outcome.StableId);
        Assert.DoesNotContain(result.Outcomes, entry => entry.StableId == "sid-b5-4-r1");
    }

    [Fact]
    public void LabelUnderAnotherSubpartDoesNotMatchTheLabelledPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "probe-path",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP4),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP4),
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "probe-path-s",
                ["printedPath"] = Fx.PendingFact("5(3)", Fx.EvP4),
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "probe-path-pos",
                    ["printedLabel"] = Fx.PendingFact("(4)", Fx.EvP4),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvP4) },
                }),
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal("sid-b5", result.Outcome("probe-path")!.StableId);
        Assert.Equal("sid-b5-3", result.Outcome("probe-path-s")!.StableId);
        var outcome = result.Outcome("probe-path-pos")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, outcome.Outcome);
        Assert.NotEqual("sid-b5-4-r1", outcome.StableId);
        Assert.DoesNotContain(result.Outcomes, entry => entry.StableId == "sid-b5-4-r1");
    }

    [Fact]
    public void DirectPositionsOnResolvedQuestionWithStoredCropsMatchTheSubpartOwnedPositions()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(
                PositionReading("d1", "(1)", Fx.EvCropB5_1),
                PositionReading("d2", "(2)", Fx.EvCropB5_2),
                PositionReading("d3", "(3)", Fx.EvCropB5_3),
                PositionReading("d4", "(4)", Fx.EvCropB5_4)),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal(ExamRecordMatchOutcome.Matched, result.Outcome("q5")!.Outcome);
        Assert.Equal("sid-b5", result.Outcome("q5")!.StableId);
        foreach (var (reference, stableId) in new[]
        {
            ("d1", "sid-b5-1-r1"), ("d2", "sid-b5-2-r1"), ("d3", "sid-b5-3-r1"), ("d4", "sid-b5-4-r1"),
        })
        {
            var outcome = result.Outcome(reference)!;
            Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
            Assert.Equal(stableId, outcome.StableId);
        }
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Alignments);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void SingleDirectPositionOnResolvedQuestionMatchesTheStoredCropPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(PositionReading("d4", "(4)", Fx.EvCropB5_4)),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal("sid-b5", result.Outcome("q5")!.StableId);
        var outcome = result.Outcome("d4")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
        Assert.Equal("sid-b5-4-r1", outcome.StableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Empty(result.Alignments);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void DirectPositionWithALabelSharedAcrossSubpartsStaysUnresolvedOnBothCandidates()
    {
        var body = Fx.Clone(Fx.BaseBody());
        var second = Fx.FindContainer(body, "sid-b5-2-r1")!;
        second["printedLabel"] = Fx.Fact("(1)", Fx.EvCropB5_2);
        var scope = Fx.Scope(body);
        var coarse = Fx.CoarseEvidence("ev-ambiguous-direct", Fx.P4, new Fx.MatcherRegion(0.05, 0.60, 0.40, 0.14), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "ambiguous",
                ["printedLabel"] = Fx.PendingFact("(1)", "ev-ambiguous-direct"),
                ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-ambiguous-direct") },
            }),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions, coarse));

        var outcome = result.Outcome("ambiguous")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        var alignments = result.Alignments.Where(item => item.SubmittedRef == "ambiguous").ToList();
        Assert.Equal(2, alignments.Count);
        Assert.Equal(new[] { "sid-b5-1-r1", "sid-b5-2-r1" },
            alignments.Select(item => item.ContainerStableId!).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(alignments, alignment => Assert.Equal(2, alignment.Candidates.Count));
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void SameDirectPositionReadingMatchesUnderAResolvedQuestionAndAnAnonymousShell()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        JsonObject Position() => new()
        {
            ["ref"] = "pos",
            ["printedLabel"] = Fx.PendingFact("(4)", Fx.EvCropB5_4),
            ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvCropB5_4) },
        };
        var directQuestions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(Position()),
        });
        var shellQuestions = Questions(new JsonObject
        {
            ["ref"] = "shell",
            ["responsePositions"] = new JsonArray(Position()),
        });
        var direct = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), directQuestions));
        var shell = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), shellQuestions));

        foreach (var result in new[] { direct, shell })
        {
            var outcome = result.Outcome("pos")!;
            Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
            Assert.Equal("sid-b5-4-r1", outcome.StableId);
            Assert.DoesNotContain(result.Containers, container => container.Created);
            Assert.Equal(7, result.EffectiveAnswerAreaTotal);
        }
    }

    [Fact]
    public void NewDirectPositionCannotCiteAVerifiedCropOfAnExistingPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(PositionReading("new-label", "(5)", Fx.EvCropB5_4)),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var outcome = result.Outcome("new-label")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        var alignment = Assert.Single(result.Alignments, item => item.SubmittedRef == "new-label");
        Assert.Equal("sid-b5-4-r1", alignment.ContainerStableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void GenuinelyNewDirectPositionWithNoConsistentCandidateIsCreated()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var freshCrop = Fx.CropEvidence("ev-new-direct", Fx.P4, new Fx.MatcherRegion(0.05, 0.92, 0.40, 0.04),
            Fx.GuidFor("region:new-direct"), Fx.Sha("crop:new-direct"), Fx.DigestP4);
        JsonObject QuestionWithPosition(JsonObject position) => new()
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(position),
        };

        var labelled = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-new-direct"))
            .Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithPosition(PositionReading("new-pos", "(5)", "ev-new-direct"))), freshCrop));
        var labelledOutcome = labelled.Outcome("new-pos")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, labelledOutcome.Outcome);
        Assert.Equal("sid-new-direct", labelledOutcome.StableId);
        Assert.Contains(labelled.Containers, container =>
            container.StableId == "sid-new-direct" && container.Created && container.OwnerQuestionStableId == "sid-b5" &&
            container.OwnerSubpartStableId is null);
        Assert.Empty(labelled.Alignments);
        Assert.Equal(8, labelled.EffectiveAnswerAreaTotal);

        var unlabelled = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-new-area"))
            .Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithPosition(new JsonObject
                {
                    ["ref"] = "new-area",
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-new-direct") },
                })), freshCrop));
        var unlabelledOutcome = unlabelled.Outcome("new-area")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, unlabelledOutcome.Outcome);
        Assert.Equal("sid-new-area", unlabelledOutcome.StableId);
        Assert.Contains(unlabelled.Containers, container =>
            container.StableId == "sid-new-area" && container.Created && container.OwnerQuestionStableId == "sid-b5");
        Assert.Empty(unlabelled.Alignments);
        Assert.Equal(8, unlabelled.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void UnlabelledPositionUnderNewSubpartCannotCiteAVerifiedCropOfAnExistingPosition()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var duplicateCrop = Fx.CropEvidence("ev-dup-b5-4", Fx.P4, Fx.RegionB5_4,
            Fx.GuidFor("region:dup-b5-4"), Fx.Sha("crop:dup-b5-4"), Fx.DigestP4);
        JsonObject QuestionWithSubpart(JsonObject position) => new()
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s55",
                ["printedPath"] = Fx.PendingFact("5(5)", Fx.EvP2),
                ["responsePositions"] = new JsonArray(position),
            }),
        };

        var labelled = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-new-p55-label"))
            .Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithSubpart(PositionReading("new-label", "(5)", "ev-dup-b5-4"))), duplicateCrop));
        Assert.Equal("sid-new-p55-label", labelled.Outcome("s55")!.StableId);
        var labelledOutcome = labelled.Outcome("new-label")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, labelledOutcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, labelledOutcome.UnresolvedReason);
        Assert.Null(labelledOutcome.StableId);
        var labelledAlignment = Assert.Single(labelled.Alignments, item => item.SubmittedRef == "new-label");
        Assert.Equal("sid-b5-4-r1", labelledAlignment.ContainerStableId);
        Assert.DoesNotContain(labelled.Containers, container =>
            container.Kind == ExamRecordContainerKind.ResponsePosition && container.Created);
        Assert.Equal(7, labelled.EffectiveAnswerAreaTotal);

        var directQuestions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["responsePositions"] = new JsonArray(PositionReading("direct-area", null, "ev-dup-b5-4")),
        });
        var direct = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), directQuestions, duplicateCrop));
        var directOutcome = direct.Outcome("direct-area")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, directOutcome.Outcome);
        Assert.Equal("sid-b5-4-r1", directOutcome.StableId);
        Assert.DoesNotContain(direct.Containers, container =>
            container.Kind == ExamRecordContainerKind.ResponsePosition && container.Created);
        Assert.Empty(direct.Alignments);
        Assert.Equal(7, direct.EffectiveAnswerAreaTotal);

        var unlabelled = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-new-p55", "sid-new-p55-dup"))
            .Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithSubpart(PositionReading("new-unlabelled", null, "ev-dup-b5-4"))), duplicateCrop));
        Assert.Equal("sid-new-p55", unlabelled.Outcome("s55")!.StableId);
        var unlabelledOutcome = unlabelled.Outcome("new-unlabelled")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, unlabelledOutcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, unlabelledOutcome.UnresolvedReason);
        Assert.Null(unlabelledOutcome.StableId);
        var unlabelledAlignment = Assert.Single(unlabelled.Alignments, item => item.SubmittedRef == "new-unlabelled");
        Assert.Equal("sid-b5-4-r1", unlabelledAlignment.ContainerStableId);
        Assert.DoesNotContain(unlabelled.Containers, container =>
            container.Kind == ExamRecordContainerKind.ResponsePosition && container.Created);
        Assert.Equal(7, unlabelled.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void GenuinelyNewUnlabelledPositionUnderNewSubpartWithNoExistingCropIsCreated()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var freshCrop = Fx.CropEvidence("ev-new-subpart-area", Fx.P4, new Fx.MatcherRegion(0.05, 0.92, 0.40, 0.04),
            Fx.GuidFor("region:new-subpart-area"), Fx.Sha("crop:new-subpart-area"), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s55",
                ["printedPath"] = Fx.PendingFact("5(5)", Fx.EvP2),
                ["responsePositions"] = new JsonArray(PositionReading("new-area", null, "ev-new-subpart-area")),
            }),
        });
        var result = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-new-s55", "sid-new-p55"))
            .Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions, freshCrop));

        Assert.Equal("sid-new-s55", result.Outcome("s55")!.StableId);
        var outcome = result.Outcome("new-area")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, outcome.Outcome);
        Assert.Equal("sid-new-p55", outcome.StableId);
        Assert.Contains(result.Containers, container =>
            container.StableId == "sid-new-p55" && container.Kind == ExamRecordContainerKind.ResponsePosition &&
            container.Created && container.OwnerQuestionStableId == "sid-b5" &&
            container.OwnerSubpartStableId == "sid-new-s55");
        Assert.Empty(result.Alignments);
        Assert.Equal(8, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void LineageDescendantPositionCannotCiteAVerifiedCropOfAnotherExistingPosition()
    {
        var body = Fx.BaseBodyWithAlignment("sid-b5-3-r1", "competing_boundaries", new[] { Fx.EvCropB5_3 }, new[] { "qb5.3.r1" });
        var scope = Fx.Scope(body);
        var duplicateA = Fx.CropEvidence("ev-split-dup-a", Fx.P4, Fx.RegionB5_4,
            Fx.GuidFor("region:split-dup-a"), Fx.Sha("crop:split-dup-a"), Fx.DigestP4);
        var duplicateB = Fx.CropEvidence("ev-split-dup-b", Fx.P4, Fx.RegionB5_2,
            Fx.GuidFor("region:split-dup-b"), Fx.Sha("crop:split-dup-b"), Fx.DigestP4);
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(TeacherSubpart("s53", "5(3)", Fx.EvP2,
                SplitPosition("d1", "sid-b5-3-r1", "ev-split-dup-a", freshMark: false),
                SplitPosition("d2", "sid-b5-3-r1", "ev-split-dup-b", freshMark: false))),
        });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-b5-3-r1a", "sid-b5-3-r1b"));
        var result = matcher.Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, duplicateA, duplicateB));

        var first = result.Outcome("d1")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, first.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, first.UnresolvedReason);
        Assert.Null(first.StableId);
        Assert.Equal("sid-b5-4-r1",
            Assert.Single(result.Alignments, item => item.SubmittedRef == "d1").ContainerStableId);
        var second = result.Outcome("d2")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, second.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, second.UnresolvedReason);
        Assert.Null(second.StableId);
        Assert.Equal("sid-b5-2-r1",
            Assert.Single(result.Alignments, item => item.SubmittedRef == "d2").ContainerStableId);
        Assert.Empty(result.Lineages);
        Assert.DoesNotContain(result.Containers, container =>
            container.Kind == ExamRecordContainerKind.ResponsePosition && container.Created);
        Assert.Contains(result.Containers, container => container.StableId == "sid-b5-3-r1");
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void QuestionWithEvidenceOnAnUnrelatedPageDoesNotMatchTheQuestion()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "read-b5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP1),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP1),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var outcome = result.Outcome("read-b5")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        var alignment = Assert.Single(result.Alignments, item => item.SubmittedRef == "read-b5");
        Assert.Equal("sid-b5", alignment.ContainerStableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void SubpartWithEvidenceOnAnUnrelatedPageDoesNotMatchTheSubpart()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(SubpartReading("s54", "5(4)", Fx.EvP1)),
        });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal("sid-b5", result.Outcome("q5")!.StableId);
        var outcome = result.Outcome("s54")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, outcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, outcome.UnresolvedReason);
        Assert.Null(outcome.StableId);
        var alignment = Assert.Single(result.Alignments, item => item.SubmittedRef == "s54");
        Assert.Equal("sid-b5-4", alignment.ContainerStableId);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void MalformedLineageValuesAreRejectedInsteadOfThrowing()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var questions = Questions(
            new JsonObject
            {
                ["ref"] = "null-lineage",
                ["lineage"] = null,
            },
            new JsonObject
            {
                ["ref"] = "bad-lineage-shell",
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "array-lineage",
                    ["lineage"] = new JsonArray(),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvP4) },
                }),
            });
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        var nullOutcome = result.Outcome("null-lineage")!;
        Assert.Equal(ExamRecordMatchOutcome.Rejected, nullOutcome.Outcome);
        Assert.Equal(ExamRecordRejectionCode.StaleLineage, nullOutcome.Rejection);
        var arrayOutcome = result.Outcome("array-lineage")!;
        Assert.Equal(ExamRecordMatchOutcome.Rejected, arrayOutcome.Outcome);
        Assert.Equal(ExamRecordRejectionCode.StaleLineage, arrayOutcome.Rejection);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void DeclaredButUncapturedQuestionSubpartAndPositionAreCapturedWithoutCreation()
    {
        var body = Fx.Clone(Fx.BaseBody());
        ((JsonArray)body["questions"]!).Add(new JsonObject
        {
            ["ref"] = "qb7",
            ["stableId"] = "sid-b7",
        });
        var questionB5 = Fx.FindContainer(body, "sid-b5")!;
        ((JsonArray)questionB5["subparts"]!).Add(new JsonObject
        {
            ["ref"] = "qb5.5",
            ["stableId"] = "sid-b5-5",
            ["printedPath"] = Fx.Fact("5(5)", Fx.EvP2),
        });
        const string declaredCropId = "ev-crop-declared";
        var declaredRegion = new Fx.MatcherRegion(0.05, 0.90, 0.40, 0.03);
        ((JsonArray)body["source"]!["evidence"]!).Add(Fx.CropEvidence(declaredCropId, Fx.P4, declaredRegion,
            Fx.GuidFor("region:declared"), Fx.Sha("crop:declared"), Fx.DigestP4));
        var subpart52 = Fx.FindContainer(body, "sid-b5-2")!;
        ((JsonArray)subpart52["responsePositions"]!).Add(new JsonObject
        {
            ["ref"] = "qb5.2.r2",
            ["stableId"] = "sid-b5-2-r2",
            ["printedLabel"] = Fx.Fact("(2b)", declaredCropId),
            ["response"] = new JsonObject(),
        });
        var scope = Fx.Scope(body);

        var questionCapture = Questions(new JsonObject
        {
            ["ref"] = "qb7",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("7", Fx.EvP2),
        });
        var questionResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questionCapture));
        var capturedQuestion = questionResult.Outcome("qb7")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, capturedQuestion.Outcome);
        Assert.Equal("sid-b7", capturedQuestion.StableId);
        Assert.Contains(questionResult.Containers, container =>
            container.StableId == "sid-b7" && container.Matched && container.DeclaredButUncaptured);
        Assert.DoesNotContain(questionResult.Containers, container => container.Created);
        Assert.Equal(8, questionResult.EffectiveAnswerAreaTotal);

        var subpartCapture = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(SubpartReading("s55", "5(5)", Fx.EvP2)),
        });
        var subpartResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), subpartCapture));
        Assert.Equal("sid-b5", subpartResult.Outcome("q5")!.StableId);
        var capturedSubpart = subpartResult.Outcome("s55")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, capturedSubpart.Outcome);
        Assert.Equal("sid-b5-5", capturedSubpart.StableId);
        Assert.DoesNotContain(subpartResult.Containers, container => container.Created);
        Assert.Equal(8, subpartResult.EffectiveAnswerAreaTotal);

        JsonObject PositionCapture(string reference, string? labelEvidence, string responseEvidence)
        {
            var position = new JsonObject { ["ref"] = reference };
            if (labelEvidence is not null) position["printedLabel"] = Fx.PendingFact("(2b)", labelEvidence);
            position["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", responseEvidence) };
            return position;
        }
        JsonObject QuestionWithPosition(JsonObject position) => new()
        {
            ["ref"] = "q5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            ["subparts"] = new JsonArray(SubpartReading("s52", "5(2)", Fx.EvP2, position)),
        };

        var labelResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithPosition(PositionCapture("pos", declaredCropId, declaredCropId)))));
        Assert.Equal(ExamRecordMatchOutcome.Matched, labelResult.Outcome("pos")!.Outcome);
        Assert.Equal("sid-b5-2-r2", labelResult.Outcome("pos")!.StableId);
        Assert.DoesNotContain(labelResult.Containers, container => container.Created);
        Assert.Equal(8, labelResult.EffectiveAnswerAreaTotal);

        var cropResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithPosition(PositionCapture("pos", null, declaredCropId)))));
        Assert.Equal(ExamRecordMatchOutcome.Matched, cropResult.Outcome("pos")!.Outcome);
        Assert.Equal("sid-b5-2-r2", cropResult.Outcome("pos")!.StableId);
        Assert.DoesNotContain(cropResult.Containers, container => container.Created);
        Assert.Equal(8, cropResult.EffectiveAnswerAreaTotal);

        const string freshDeclaredCropId = "ev-fresh-declared";
        var freshDeclaredCrop = Fx.CropEvidence(freshDeclaredCropId, Fx.P4, declaredRegion,
            Fx.GuidFor("region:fresh-declared"), Fx.Sha("crop:fresh-declared"), Fx.DigestP4);
        var freshResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
                Questions(QuestionWithPosition(PositionCapture("pos", null, freshDeclaredCropId))),
                freshDeclaredCrop));
        Assert.Equal(ExamRecordMatchOutcome.Matched, freshResult.Outcome("pos")!.Outcome);
        Assert.Equal("sid-b5-2-r2", freshResult.Outcome("pos")!.StableId);
        Assert.DoesNotContain(freshResult.Containers, container => container.Created);
        Assert.Equal(8, freshResult.EffectiveAnswerAreaTotal);
    }
}
