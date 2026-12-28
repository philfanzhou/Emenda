using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using Fx = Emenda.Service.Tests.ExamRecordMatcherFixtures;

namespace Emenda.Service.Tests;

public sealed class ExamRecordMatcherExamplesTests
{
    private static JsonArray Questions(params JsonObject[] nodes) =>
        new(nodes.Select(node => (JsonNode?)node).ToArray());

    private static JsonArray Hierarchy(string questionRef, string questionStableId, string subpartRef, string subpartStableId,
        params JsonObject[] positions)
    {
        var subpart = new JsonObject
        {
            ["ref"] = subpartRef,
            ["stableId"] = subpartStableId,
        };
        if (positions.Length > 0)
            subpart["responsePositions"] = new JsonArray(positions.Select(position => (JsonNode?)position).ToArray());
        return Questions(new JsonObject
        {
            ["ref"] = questionRef,
            ["stableId"] = questionStableId,
            ["subparts"] = new JsonArray(subpart),
        });
    }

    private static JsonObject PendingSubpart(string reference, string printedPath, string evidence, params JsonObject[] positions)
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

    private static JsonObject PendingPosition(string reference, string? label, string evidence)
    {
        var node = new JsonObject { ["ref"] = reference };
        if (label is not null) node["printedLabel"] = Fx.PendingFact(label, evidence);
        node["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", evidence) };
        return node;
    }

    private static ExamRecordExternalLinkDecision Evaluate(ExamRecordActor actor, ExamRecordExternalLinkKind kind,
        string targetId, string? targetVersion, string status, bool inferred, string[] evidence,
        IReadOnlyList<ExamRecordAuthorizedLinkTarget> targets, string activityId = Fx.Activity) =>
        ExamRecordExternalLinkPolicy.Evaluate(
            new ExamRecordExternalLinkProposal(actor, kind, targetId, targetVersion, status, inferred, evidence),
            targets, activityId);

    [Fact]
    public void AU1AuthorizedCorrectionSupersedesReviewAndPreservesOriginalGrade()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var fresh = Fx.CropEvidence("ev-au1-crop", Fx.P4, new Fx.MatcherRegion(0.05, 0.86, 0.40, 0.05),
            Fx.GuidFor("region:au1"), Fx.Sha("crop:au1"), Fx.DigestP4);
        var correction = Fx.CorrectionFact(0, new[] { "ev-au1-crop" },
            "/questions/1/subparts/3/responsePositions/0/reviewMarking/0/value", 2, new[] { "ev-au1-crop" });
        var position = new JsonObject
        {
            ["ref"] = "au1-pos",
            ["stableId"] = "sid-b5-4-r1",
            ["reviewMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = "qb5.4.r1.rm1",
                ["value"] = correction,
                ["maximum"] = Fx.TeacherFact(2, "transcription", "ev-au1-crop"),
                ["basis"] = Fx.TeacherFact("review", "review", "ev-au1-crop"),
            }),
        };
        var questions = Hierarchy("q5", "sid-b5", "s54", "sid-b5-4", position);
        var result = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), questions, fresh));

        var outcome = result.Outcome("au1-pos")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, outcome.Outcome);
        Assert.Equal("sid-b5-4-r1", outcome.StableId);
        Assert.False(result.HasRejections);
        Assert.Empty(result.Lineages);
        Assert.Empty(result.RetiredStableIds);
        Assert.DoesNotContain(result.Containers, container => container.Created);
        Assert.Equal(7, result.Containers.Count(container => container.Kind == ExamRecordContainerKind.ResponsePosition));
        var stored = Fx.FindContainer(body, "sid-b5-4-r1")!;
        Assert.Equal(1, stored["originalMarking"]![0]!["value"]!["value"]!.GetValue<int>());
        Assert.Equal(2, stored["reviewMarking"]![0]!["value"]!["value"]!.GetValue<int>());
    }

    [Fact]
    public void AU2ConfirmingReferenceAnswerDoesNotConfirmTranscriptOrCause()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var confirmed = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["referenceAnswer"] = Fx.ConfirmedFact("9", Fx.EvP2),
        });
        var confirmedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), confirmed));
        Assert.Equal(ExamRecordMatchOutcome.Matched, confirmedResult.Outcome("q6")!.Outcome);
        Assert.Equal("sid-b6", confirmedResult.Outcome("q6")!.StableId);
        Assert.False(confirmedResult.HasRejections);
        Assert.DoesNotContain(confirmedResult.Containers, container => container.Created);

        var agentConfirmed = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["referenceAnswer"] = Fx.ConfirmedFact("9", Fx.EvP2),
        });
        var agentConfirmedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), agentConfirmed));
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, agentConfirmedResult.Outcome("q6")!.Rejection);

        var reading = Hierarchy("q6", "sid-b6", "s61", "sid-b6-1", new JsonObject
        {
            ["ref"] = "transcript",
            ["stableId"] = "sid-b6-1-r1",
            ["response"] = new JsonObject
            {
                ["state"] = Fx.PendingFact("answered", Fx.EvCoarseB6_1),
                ["finalAnswer"] = Fx.PendingFact("8", Fx.EvCoarseB6_1),
                ["uncertainty"] = Fx.PendingFact("competing_readings", Fx.EvCoarseB6_1),
            },
        });
        var readingResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), reading));
        Assert.Equal(ExamRecordMatchOutcome.Matched, readingResult.Outcome("transcript")!.Outcome);
        Assert.Equal("sid-b6-1-r1", readingResult.Outcome("transcript")!.StableId);
        Assert.False(readingResult.HasRejections);

        var agentVerified = Hierarchy("q6", "sid-b6", "s61", "sid-b6-1", new JsonObject
        {
            ["ref"] = "transcript",
            ["stableId"] = "sid-b6-1-r1",
            ["response"] = new JsonObject
            {
                ["uncertainty"] = Fx.TeacherFact("none", "review", Fx.EvCoarseB6_1),
            },
        });
        var agentVerifiedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), agentVerified));
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, agentVerifiedResult.Outcome("transcript")!.Rejection);
    }

    [Fact]
    public void AU3AndAU4CorrectionsRequireNewEvidenceAuthorityAndStayInsideTheirScope()
    {
        var body = Fx.BaseBody();
        var scope = Fx.Scope(body);
        var fresh = Fx.CropEvidence("ev-au3-crop", Fx.P4, new Fx.MatcherRegion(0.05, 0.86, 0.40, 0.05),
            Fx.GuidFor("region:au3"), Fx.Sha("crop:au3"), Fx.DigestP4);
        const string originalValuePath = "/questions/1/subparts/2/responsePositions/0/originalMarking/0/value";

        JsonObject CorrectionNode(string reference, JsonObject correction) => new()
        {
            ["ref"] = reference,
            ["stableId"] = "sid-b5-3-r1",
            ["originalMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = "qb5.3.r1.m1",
                ["value"] = correction,
            }),
        };

        var agentCorrection = Fx.CorrectionFact(2, new[] { "ev-au3-crop" }, originalValuePath, 1, new[] { "ev-au3-crop" });
        var agentResult = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"),
            Hierarchy("q5", "sid-b5", "s53", "sid-b5-3", CorrectionNode("corr-agent", agentCorrection)), fresh));
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, agentResult.Outcome("corr-agent")!.Rejection);
        Assert.DoesNotContain(agentResult.Containers, container => container.Created);

        var noNewEvidence = Fx.CorrectionFact(2, new[] { Fx.EvCropB5_3 }, originalValuePath, 1, new[] { Fx.EvCropB5_3 });
        var noNewEvidenceResult = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"),
            Hierarchy("q5", "sid-b5", "s53", "sid-b5-3", CorrectionNode("corr-stored", noNewEvidence))));
        Assert.Equal(ExamRecordRejectionCode.InvalidCorrection, noNewEvidenceResult.Outcome("corr-stored")!.Rejection);
        Assert.DoesNotContain(noNewEvidenceResult.Containers, container => container.Created);

        var accepted = Fx.CorrectionFact(2, new[] { "ev-au3-crop" }, originalValuePath, 1, new[] { "ev-au3-crop" });
        var acceptedResult = new ExamRecordMatcher().Match(scope, Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"),
            Hierarchy("q5", "sid-b5", "s53", "sid-b5-3", CorrectionNode("corr-ok", accepted)), fresh));
        var acceptedOutcome = acceptedResult.Outcome("corr-ok")!;
        Assert.Equal(ExamRecordMatchOutcome.Matched, acceptedOutcome.Outcome);
        Assert.Equal("sid-b5-3-r1", acceptedOutcome.StableId);
        Assert.Empty(acceptedResult.Lineages);
        Assert.Empty(acceptedResult.RetiredStableIds);
        Assert.DoesNotContain(acceptedResult.Containers, container => container.Created);
        var basePosition = Fx.FindContainer(body, "sid-b5-3-r1")!;
        Assert.Equal(1, basePosition["originalMarking"]![0]!["value"]!["value"]!.GetValue<int>());

        var scopedBody = Fx.Clone(Fx.BaseBody());
        var subpart54 = Fx.FindContainer(scopedBody, "sid-b5-4")!;
        subpart54["referenceAnswer"] = Fx.Fact("4", Fx.EvP2);
        var scopedScope = Fx.Scope(scopedBody);
        var scopedFresh = Fx.CropEvidence("ev-au4-crop", Fx.P4, new Fx.MatcherRegion(0.05, 0.86, 0.40, 0.05),
            Fx.GuidFor("region:au4"), Fx.Sha("crop:au4"), Fx.DigestP4);
        var scopedCorrection = Fx.CorrectionFact("7", new[] { "ev-au4-crop" },
            "/questions/1/subparts/3/referenceAnswer", "4", new[] { "ev-au4-crop" });
        var scopedQuestion = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "sub54",
                ["stableId"] = "sid-b5-4",
                ["referenceAnswer"] = scopedCorrection,
            }),
        });
        var scopedResult = new ExamRecordMatcher().Match(scopedScope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), scopedQuestion, scopedFresh));
        Assert.Equal(ExamRecordMatchOutcome.Matched, scopedResult.Outcome("sub54")!.Outcome);
        Assert.Equal("sid-b5-4", scopedResult.Outcome("sub54")!.StableId);
        Assert.False(scopedResult.HasRejections);
        Assert.DoesNotContain(scopedResult.Containers, container => container.Created);
        Assert.Equal(7, scopedResult.Containers.Count(container => container.Kind == ExamRecordContainerKind.ResponsePosition));
        Assert.Equal("4", Fx.FindContainer(scopedBody, "sid-b5-4-r1")!["response"]!["finalAnswer"]!["value"]!.GetValue<string>());

        var outsideCorrection = Fx.CorrectionFact("7", new[] { "ev-au4-crop" },
            "/questions/1/subparts/2/printedPath", "5(3)", new[] { "ev-au4-crop" });
        var outsideQuestion = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "sub54",
                ["stableId"] = "sid-b5-4",
                ["referenceAnswer"] = outsideCorrection,
            }),
        });
        var outsideResult = new ExamRecordMatcher().Match(scopedScope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), outsideQuestion, scopedFresh));
        Assert.Equal(ExamRecordRejectionCode.InvalidCorrection, outsideResult.Outcome("sub54")!.Rejection);

        var missingField = Fx.CorrectionFact("7", new[] { "ev-au4-crop" },
            "/questions/1/subparts/3/referenceAnswerX", "4", new[] { "ev-au4-crop" });
        var missingQuestion = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "sub54",
                ["stableId"] = "sid-b5-4",
                ["referenceAnswer"] = missingField,
            }),
        });
        var missingResult = new ExamRecordMatcher().Match(scopedScope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), missingQuestion, scopedFresh));
        Assert.Equal(ExamRecordRejectionCode.InvalidCorrection, missingResult.Outcome("sub54")!.Rejection);
    }

    [Fact]
    public void AU5ServiceOnlyMembersAreRejectedOnClientSubmissions()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var externalLinksPayload = new JsonArray(new JsonObject
        {
            ["value"] = new JsonObject { ["kind"] = "catalog", ["targetId"] = "cat-math-quad-0042" },
            ["origin"] = "original_evidence",
            ["status"] = "verified",
            ["evidence"] = new JsonArray(Fx.EvP2),
            ["recordedBy"] = new JsonObject { ["role"] = "service", ["ref"] = "service:emenda-archive" },
        });
        var withLinks = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["externalLinks"] = externalLinksPayload,
        });
        var withAlignment = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["unresolvedAlignment"] = new JsonObject
            {
                ["reason"] = "competing_boundaries",
                ["sources"] = new JsonArray(Fx.EvP2),
            },
        });
        foreach (var actor in new[] { ExamRecordActor.Agent("agent:reader-05"), ExamRecordActor.Teacher("teacher:demo-01") })
        {
            var linksResult = new ExamRecordMatcher().Match(scope, Fx.Submission(actor, withLinks));
            Assert.Equal(ExamRecordRejectionCode.ServiceOnlyMember, linksResult.Outcome("q5")!.Rejection);
            var alignmentResult = new ExamRecordMatcher().Match(scope, Fx.Submission(actor, withAlignment));
            Assert.Equal(ExamRecordRejectionCode.ServiceOnlyMember, alignmentResult.Outcome("q5")!.Rejection);
        }
    }

    [Fact]
    public void AU6ReferenceAnswerConfirmationDoesNotPromoteCauseObservationOrTranscript()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var confirmed = Questions(new JsonObject
        {
            ["ref"] = "q5",
            ["stableId"] = "sid-b5",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s51",
                ["stableId"] = "sid-b5-1",
                ["referenceAnswer"] = Fx.ConfirmedFact("12", Fx.EvP2),
            }),
        });
        var confirmedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), confirmed));
        Assert.Equal(ExamRecordMatchOutcome.Matched, confirmedResult.Outcome("s51")!.Outcome);
        Assert.Equal("sid-b5-1", confirmedResult.Outcome("s51")!.StableId);
        Assert.False(confirmedResult.HasRejections);

        var observation = Hierarchy("q5", "sid-b5", "s51", "sid-b5-1", new JsonObject
        {
            ["ref"] = "wrong-cause",
            ["stableId"] = "sid-b5-1-r1",
            ["response"] = new JsonObject
            {
                ["finalAnswer"] = Fx.PendingFact("11", Fx.EvCropB5_1),
                ["uncertainty"] = Fx.PendingFact("careless_slip", Fx.EvCropB5_1),
            },
        });
        var observationResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), observation));
        Assert.Equal(ExamRecordMatchOutcome.Matched, observationResult.Outcome("wrong-cause")!.Outcome);
        Assert.Equal("sid-b5-1-r1", observationResult.Outcome("wrong-cause")!.StableId);
        Assert.False(observationResult.HasRejections);

        var verifiedObservation = Hierarchy("q5", "sid-b5", "s51", "sid-b5-1", new JsonObject
        {
            ["ref"] = "wrong-cause",
            ["stableId"] = "sid-b5-1-r1",
            ["response"] = new JsonObject
            {
                ["uncertainty"] = Fx.ConfirmedFact("careless_slip", Fx.EvCropB5_1),
            },
        });
        var verifiedResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), verifiedObservation));
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, verifiedResult.Outcome("wrong-cause")!.Rejection);
    }

    [Fact]
    public void X1CandidateThenMistakeLinksAreServiceAuthoredAndDoNotChangeIdentity()
    {
        var targets = new[]
        {
            new ExamRecordAuthorizedLinkTarget(Fx.Activity, ExamRecordExternalLinkKind.Candidate, "cand-5b71"),
            new ExamRecordAuthorizedLinkTarget(Fx.Activity, ExamRecordExternalLinkKind.Mistake, "mist-0d42", "3"),
        };
        var service = ExamRecordActor.Service("service:emenda-archive");
        var candidateDecision = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-5b71", null, "verified", false,
            new[] { Fx.EvCropB5_3 }, targets);
        Assert.True(candidateDecision.Accepted);
        Assert.Null(candidateDecision.Rejection);
        Assert.NotNull(candidateDecision.Link);
        Assert.Equal("candidate", candidateDecision.Link!.Kind);
        Assert.Equal("cand-5b71", candidateDecision.Link.TargetId);
        Assert.Null(candidateDecision.Link.TargetVersion);
        Assert.Equal(new[] { Fx.EvCropB5_3 }, candidateDecision.Link.EvidenceIds);

        var mistakeDecision = Evaluate(service, ExamRecordExternalLinkKind.Mistake, "mist-0d42", "3", "verified", false,
            new[] { Fx.EvCropB5_3 }, targets);
        Assert.True(mistakeDecision.Accepted);
        Assert.NotNull(mistakeDecision.Link);
        Assert.Equal("mistake", mistakeDecision.Link!.Kind);
        Assert.Equal("mist-0d42", mistakeDecision.Link.TargetId);
        Assert.Equal("3", mistakeDecision.Link.TargetVersion);

        var replayCandidate = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-5b71", null, "verified", false,
            new[] { Fx.EvCropB5_3 }, targets);
        Assert.True(replayCandidate.Accepted);
        Assert.Equal(candidateDecision.Link.TargetId, replayCandidate.Link?.TargetId);

        var reading = Hierarchy("q5", "sid-b5", "s53", "sid-b5-3", new JsonObject
        {
            ["ref"] = "linked-reading",
            ["stableId"] = "sid-b5-3-r1",
            ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvCropB5_3) },
        });
        var match = new ExamRecordMatcher().Match(Fx.Scope(Fx.BaseBody()),
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), reading));
        Assert.Equal(ExamRecordMatchOutcome.Matched, match.Outcome("linked-reading")!.Outcome);
        Assert.Equal("sid-b5-3-r1", match.Outcome("linked-reading")!.StableId);
        Assert.DoesNotContain(match.Containers, container => container.Created);
    }

    [Fact]
    public void X2AndX3CatalogLinksAreSharedWithoutCollapsingActivitiesAndAreOptional()
    {
        var targets = new[] { new ExamRecordAuthorizedLinkTarget(null, ExamRecordExternalLinkKind.Catalog, "cat-math-quad-0042", "2026-05-01") };
        var service = ExamRecordActor.Service("service:emenda-archive");
        var paperOne = Evaluate(service, ExamRecordExternalLinkKind.Catalog, "cat-math-quad-0042", "2026-05-01", "verified",
            false, new[] { Fx.EvP2 }, targets, "activity:paper-1");
        var paperTwo = Evaluate(service, ExamRecordExternalLinkKind.Catalog, "cat-math-quad-0042", "2026-05-01", "verified",
            false, new[] { Fx.EvP2 }, targets, "activity:paper-2");
        Assert.True(paperOne.Accepted);
        Assert.True(paperTwo.Accepted);
        Assert.Equal("catalog", paperOne.Link!.Kind);
        Assert.Equal("cat-math-quad-0042", paperOne.Link.TargetId);
        Assert.Equal("2026-05-01", paperOne.Link.TargetVersion);
        Assert.Equal("cat-math-quad-0042", paperTwo.Link!.TargetId);

        var scopedTargets = new[] { new ExamRecordAuthorizedLinkTarget("activity:paper-1", ExamRecordExternalLinkKind.Catalog, "cat-scoped", null) };
        var crossScope = Evaluate(service, ExamRecordExternalLinkKind.Catalog, "cat-scoped", null, "verified", false,
            new[] { Fx.EvP2 }, scopedTargets, "activity:paper-2");
        Assert.False(crossScope.Accepted);
        Assert.Equal(ExamRecordRejectionCode.CrossScopeTarget, crossScope.Rejection);

        var reading = Questions(new JsonObject
        {
            ["ref"] = "read-5",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
        });
        var resultOne = new ExamRecordMatcher().Match(Fx.Scope(Fx.BaseBody(), activityId: "activity:paper-1"),
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), reading));
        var resultTwo = new ExamRecordMatcher().Match(Fx.Scope(Fx.BaseBody(), activityId: "activity:paper-2"),
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), reading));
        Assert.Equal("sid-b5", resultOne.Outcome("read-5")!.StableId);
        Assert.Equal("sid-b5", resultTwo.Outcome("read-5")!.StableId);
        Assert.False(resultOne.HasRejections);
        Assert.False(resultTwo.HasRejections);
        Assert.Empty(resultOne.Lineages);
        Assert.Empty(resultTwo.Lineages);
        Assert.Equal(7, resultOne.EffectiveAnswerAreaTotal);
        Assert.Equal(7, resultTwo.EffectiveAnswerAreaTotal);
        Assert.NotSame(resultOne, resultTwo);

        var plainResult = new ExamRecordMatcher().Match(Fx.Scope(Fx.BaseBody()),
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), new JsonArray()));
        Assert.False(plainResult.HasRejections);
        Assert.Equal(16, plainResult.Containers.Count);
        Assert.All(plainResult.Containers, container => Assert.False(container.Created));
        Assert.Equal(7, plainResult.EffectiveAnswerAreaTotal);
        Assert.Empty(plainResult.Alignments);
        Assert.Empty(plainResult.Lineages);
    }

    [Fact]
    public void X4RejectedLinksNeverCreateAssociations()
    {
        var targets = new[]
        {
            new ExamRecordAuthorizedLinkTarget(Fx.Activity, ExamRecordExternalLinkKind.Candidate, "cand-good", "2"),
            new ExamRecordAuthorizedLinkTarget("activity:other", ExamRecordExternalLinkKind.Mistake, "mist-other", "1"),
            new ExamRecordAuthorizedLinkTarget("activity:other", ExamRecordExternalLinkKind.Catalog, "cat-scoped", null),
            new ExamRecordAuthorizedLinkTarget(null, ExamRecordExternalLinkKind.Catalog, "cat-global", "2026-05-01"),
        };
        var service = ExamRecordActor.Service("service:emenda-archive");
        var agent = ExamRecordActor.Agent("agent:reader-05");
        var teacher = ExamRecordActor.Teacher("teacher:demo-01");
        var evidence = new[] { Fx.EvCropB5_3 };

        var missing = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-missing", null, "verified", false, evidence, targets);
        Assert.False(missing.Accepted);
        Assert.Null(missing.Link);
        Assert.Equal(ExamRecordRejectionCode.TargetNotFound, missing.Rejection);

        var otherScope = Evaluate(service, ExamRecordExternalLinkKind.Mistake, "mist-other", "1", "verified", false, evidence, targets);
        Assert.False(otherScope.Accepted);
        Assert.Equal(ExamRecordRejectionCode.CrossScopeTarget, otherScope.Rejection);

        var scopedCatalog = Evaluate(service, ExamRecordExternalLinkKind.Catalog, "cat-scoped", null, "verified", false, evidence, targets);
        Assert.False(scopedCatalog.Accepted);
        Assert.Equal(ExamRecordRejectionCode.CrossScopeTarget, scopedCatalog.Rejection);

        var wrongVersion = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-good", "3", "verified", false, evidence, targets);
        Assert.False(wrongVersion.Accepted);
        Assert.Equal(ExamRecordRejectionCode.TargetNotFound, wrongVersion.Rejection);

        var wrongKind = Evaluate(service, ExamRecordExternalLinkKind.Mistake, "cand-good", null, "verified", false, evidence, targets);
        Assert.False(wrongKind.Accepted);
        Assert.Equal(ExamRecordRejectionCode.TargetNotFound, wrongKind.Rejection);

        var inferred = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-good", null, "verified", true, evidence, targets);
        Assert.False(inferred.Accepted);
        Assert.Equal(ExamRecordRejectionCode.InferredLink, inferred.Rejection);

        var byAgent = Evaluate(agent, ExamRecordExternalLinkKind.Candidate, "cand-good", null, "verified", false, evidence, targets);
        Assert.False(byAgent.Accepted);
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, byAgent.Rejection);

        var byTeacher = Evaluate(teacher, ExamRecordExternalLinkKind.Candidate, "cand-good", null, "verified", false, evidence, targets);
        Assert.False(byTeacher.Accepted);
        Assert.Equal(ExamRecordRejectionCode.Unauthorized, byTeacher.Rejection);

        var pending = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-good", null, "pending", false, evidence, targets);
        Assert.False(pending.Accepted);
        Assert.Equal(ExamRecordRejectionCode.NotVerifiedLink, pending.Rejection);

        var noEvidence = Evaluate(service, ExamRecordExternalLinkKind.Candidate, "cand-good", null, "verified", false, Array.Empty<string>(), targets);
        Assert.False(noEvidence.Accepted);
        Assert.Equal(ExamRecordRejectionCode.InvalidEvidence, noEvidence.Rejection);

        var catalogWrongVersion = Evaluate(service, ExamRecordExternalLinkKind.Catalog, "cat-global", "2026-06-01", "verified",
            false, evidence, targets);
        Assert.False(catalogWrongVersion.Accepted);
        Assert.Equal(ExamRecordRejectionCode.TargetNotFound, catalogWrongVersion.Rejection);
    }

    [Fact]
    public void C6RepeatedQuestionLabelsAcrossSectionsAndSeparatePapersNeverCrossMatch()
    {
        var otherScope = Fx.Scope(Fx.EmptyBody(), activityId: "activity:other-paper",
            foreignRefs: new[] { "qb5" }, foreignStableIds: new[] { "sid-b5" });
        var questions = Questions(
            new JsonObject
            {
                ["ref"] = "qb5",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            },
            new JsonObject
            {
                ["ref"] = "foreign-stable",
                ["stableId"] = "sid-b5",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            },
            new JsonObject
            {
                ["ref"] = "other-q",
                ["paperSection"] = Fx.PendingFact("B", Fx.EvP2),
                ["printedNumber"] = Fx.PendingFact("5", Fx.EvP2),
            });
        var matcher = new ExamRecordMatcher(new QueuedMatcherStableIdSource("sid-other-paper-5"));
        var result = matcher.Match(otherScope, Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), questions));

        Assert.Equal(ExamRecordRejectionCode.ForeignReference, result.Outcome("qb5")!.Rejection);
        Assert.Equal(ExamRecordRejectionCode.ForeignReference, result.Outcome("foreign-stable")!.Rejection);
        var created = result.Outcome("other-q")!;
        Assert.Equal(ExamRecordMatchOutcome.Created, created.Outcome);
        Assert.Equal("sid-other-paper-5", created.StableId);
        Assert.Empty(result.Lineages);
        Assert.DoesNotContain(result.Containers, container => container.StableId == "sid-b5");
        var createdQuestion = Assert.Single(result.Containers, container => container.StableId == "sid-other-paper-5");
        Assert.True(createdQuestion.Created);
        Assert.Equal("B", createdQuestion.PaperSection);
        Assert.Equal("5", createdQuestion.PrintedNumber);

        var repeatedBody = Fx.BaseBody();
        var subpart = Fx.FindContainer(repeatedBody, "sid-b6-1")!;
        var duplicate = Fx.Clone(Fx.FindContainer(repeatedBody, "sid-b6-1-r1")!);
        duplicate["ref"] = "qb6.1.r2";
        duplicate["stableId"] = "sid-b6-1-r2";
        ((JsonArray)subpart["responsePositions"]!).Add(duplicate);
        var repeatedScope = Fx.Scope(repeatedBody);
        var labelOnly = Questions(new JsonObject
        {
            ["ref"] = "q6",
            ["stableId"] = "sid-b6",
            ["subparts"] = new JsonArray(new JsonObject
            {
                ["ref"] = "s61",
                ["stableId"] = "sid-b6-1",
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "dup-label",
                    ["printedLabel"] = Fx.PendingFact("(1)", Fx.EvP4),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvP4) },
                }),
            }),
        });
        var repeated = new ExamRecordMatcher().Match(repeatedScope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), labelOnly));
        var labelOutcome = repeated.Outcome("dup-label")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, labelOutcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.CompetingBoundaries, labelOutcome.UnresolvedReason);
        Assert.Null(labelOutcome.StableId);
        var labelAlignments = repeated.Alignments.Where(alignment => alignment.SubmittedRef == "dup-label").ToList();
        Assert.Equal(2, labelAlignments.Count);
        Assert.Equal(new[] { "sid-b6-1-r1", "sid-b6-1-r2" },
            labelAlignments.Select(alignment => alignment.ContainerStableId!).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(labelAlignments, alignment => Assert.NotEmpty(alignment.Sources));
        Assert.DoesNotContain(repeated.Containers, container => container.Created);
        Assert.Equal(8, repeated.EffectiveAnswerAreaTotal);
    }

    [Fact]
    public void C6ProvisionalLocatorsNeverBecomePreciseCropsOrBoundaryEvidence()
    {
        var scope = Fx.Scope(Fx.BaseBody());
        var badCoarse = Fx.CoarseEvidence("ev-bad-coarse", Fx.P4, new Fx.MatcherRegion(0.05, 0.90, 0.40, 0.05), Fx.DigestP4);
        var badLocator = badCoarse["locator"]!.AsObject();
        badLocator["regionId"] = Fx.GuidFor("region:bad-coarse");
        badLocator["cropDigest"] = Fx.Sha("crop:bad-coarse");
        var badQuestions = Questions(new JsonObject
        {
            ["ref"] = "read-bad",
            ["paperSection"] = Fx.PendingFact("B", "ev-bad-coarse"),
            ["printedNumber"] = Fx.PendingFact("5", "ev-bad-coarse"),
        });
        var badResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), badQuestions, badCoarse));
        Assert.Equal(ExamRecordRejectionCode.InvalidEvidence, badResult.Outcome("read-bad")!.Rejection);
        Assert.Empty(badResult.NewEvidence);
        Assert.DoesNotContain(badResult.Containers, container => container.Created);

        var goodCoarse = Fx.CoarseEvidence("ev-new-coarse", Fx.P4, new Fx.MatcherRegion(0.05, 0.90, 0.40, 0.05), Fx.DigestP4);
        var newPosition = new JsonObject
        {
            ["ref"] = "new-pos",
            ["printedLabel"] = Fx.TeacherFact("(9)", "transcription", "ev-new-coarse"),
            ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", "ev-new-coarse") },
            ["originalMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = "new-pos.m1",
                ["value"] = Fx.TeacherFact(1, "transcription", "ev-new-coarse"),
                ["maximum"] = Fx.TeacherFact(2, "transcription", "ev-new-coarse"),
                ["basis"] = Fx.TeacherFact("recorded", "transcription", "ev-new-coarse"),
            }),
        };
        var coarseQuestions = Hierarchy("q5", "sid-b5", "s51", "sid-b5-1", newPosition);
        var coarseResult = new ExamRecordMatcher().Match(scope,
            Fx.Submission(ExamRecordActor.Teacher("teacher:demo-01"), coarseQuestions, goodCoarse));
        Assert.Equal(ExamRecordRejectionCode.StaleLineage, coarseResult.Outcome("new-pos")!.Rejection);
        Assert.DoesNotContain(coarseResult.Containers, container => container.Created);
        var binding = Assert.Single(coarseResult.NewEvidence);
        Assert.Equal("ev-new-coarse", binding.Id);
        Assert.Equal("coarse_region", binding.LocatorKind);
        Assert.True(binding.Approximate);
        Assert.Null(binding.RegionId);
        Assert.Null(binding.CropDigest);
    }

    [Fact]
    public void C6HistoricalSourcesStayBoundToTheirOriginalVersion()
    {
        var body = Fx.BaseBody();
        var withoutP4 = new[]
        {
            new ExamRecordPage(Fx.P1, 1, Fx.DigestP1, "v1", "question"),
            new ExamRecordPage(Fx.P2, 2, Fx.DigestP2, "v1", "question"),
            new ExamRecordPage(Fx.P3, 3, Fx.DigestP3, "v1", "question"),
        };
        var reducedScope = Fx.Scope(body, currentPages: withoutP4);
        var baseEvidenceQuestions = Questions(new JsonObject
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
                    ["ref"] = "read-pos",
                    ["printedLabel"] = Fx.PendingFact("(4)", Fx.EvCropB5_4),
                    ["response"] = new JsonObject { ["state"] = Fx.PendingFact("answered", Fx.EvCropB5_4) },
                }),
            }),
        });
        var baseResult = new ExamRecordMatcher().Match(reducedScope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), baseEvidenceQuestions));
        Assert.Equal(ExamRecordMatchOutcome.Matched, baseResult.Outcome("read-pos")!.Outcome);
        Assert.Equal("sid-b5-4-r1", baseResult.Outcome("read-pos")!.StableId);
        Assert.DoesNotContain(baseResult.Containers, container => container.Created);
        Assert.Empty(baseResult.NewEvidence);

        var missingP4 = Fx.CropEvidence("ev-missing-p4", Fx.P4, new Fx.MatcherRegion(0.05, 0.74, 0.40, 0.05),
            Fx.GuidFor("region:missing-p4"), Fx.Sha("crop:missing-p4"), Fx.DigestP4);
        var missingQuestions = Questions(new JsonObject
        {
            ["ref"] = "read-missing",
            ["paperSection"] = Fx.PendingFact("B", "ev-missing-p4"),
            ["printedNumber"] = Fx.PendingFact("5", "ev-missing-p4"),
        });
        var missingResult = new ExamRecordMatcher().Match(reducedScope,
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), missingQuestions, missingP4));
        var missingOutcome = missingResult.Outcome("read-missing")!;
        Assert.Equal(ExamRecordMatchOutcome.Unresolved, missingOutcome.Outcome);
        Assert.Equal(ExamRecordAlignmentReason.MissingSource, missingOutcome.UnresolvedReason);
        Assert.Null(missingOutcome.StableId);
        Assert.NotNull(missingOutcome.Alignment);
        Assert.Equal(ExamRecordAlignmentReason.MissingSource, missingOutcome.Alignment!.Reason);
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
        var staleResult = new ExamRecordMatcher().Match(Fx.Scope(body),
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), staleQuestions, staleP4));
        Assert.Equal(ExamRecordRejectionCode.StaleSource, staleResult.Outcome("read-stale")!.Rejection);
        Assert.DoesNotContain(staleResult.Containers, container => container.Created);
        Assert.Empty(staleResult.NewEvidence);

        var redefined = Fx.CropEvidence(Fx.EvCropB5_4, Fx.P4, new Fx.MatcherRegion(0.01, 0.01, 0.10, 0.10),
            Fx.GuidFor("region:redefined-b5-4"), Fx.Sha("crop:redefined-b5-4"), Fx.DigestP4);
        var redefinedQuestions = Questions(new JsonObject
        {
            ["ref"] = "read-redefined",
            ["paperSection"] = Fx.PendingFact("B", Fx.EvCropB5_4),
            ["printedNumber"] = Fx.PendingFact("5", Fx.EvCropB5_4),
        });
        var redefinedResult = new ExamRecordMatcher().Match(Fx.Scope(body),
            Fx.Submission(ExamRecordActor.Agent("agent:reader-05"), redefinedQuestions, redefined));
        Assert.Equal(ExamRecordRejectionCode.StaleSource, redefinedResult.Outcome("read-redefined")!.Rejection);
        Assert.DoesNotContain(redefinedResult.Containers, container => container.Created);
        Assert.Empty(redefinedResult.NewEvidence);
    }
}
