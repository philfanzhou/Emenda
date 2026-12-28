using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.Records;

namespace Emenda.Service.Tests;

public sealed class ExamRecordValidationTests
{
    public static IEnumerable<object[]> RuleCodes =>
        ExamRecordRuleCatalogue.All.Select(rule => new object[] { rule.Code });

    private static (IReadOnlyList<ExamRecordFinding> Findings, bool Accepted, ExamRecordValidationResult? Validation, ExamRecordChangeResult? Change) Run(ExamRecordFixtures.Fixture fixture)
    {
        if (fixture.Change is not null)
        {
            var change = ExamRecordValidator.ValidateChange(fixture.Baseline, fixture.Change, fixture.Context);
            return (change.Findings, change.Accepted, null, change);
        }
        var validation = ExamRecordValidator.Validate(fixture.Baseline, fixture.Document!, fixture.Context);
        return (validation.Findings, validation.Accepted, validation, null);
    }

    [Fact]
    public void CleanDocumentProducesNoFindings()
    {
        var result = ExamRecordValidator.Validate(null, ExamRecordFixtures.Clean());
        Assert.Empty(result.Findings);
        Assert.True(result.Accepted);
        Assert.Equal(ExamRecordOutcome.Accepted, result.Outcome);
        Assert.Equal(ExamRecordRuleCatalogue.Version, result.RuleVersion);
        Assert.Equal(ExamRecordRuleCatalogue.Digest, result.RuleDigest);
        Assert.Equal("declared_inventory", result.Coverage.Basis);
        Assert.Equal(1, result.Coverage.Pages.Total);
        Assert.Equal(1, result.Coverage.AnswerAreas.Covered);
        Assert.Empty(result.PendingItems);
    }

    [Fact]
    public void CatalogueIsVersionedStableAndSelfDescribing()
    {
        Assert.Equal(1, ExamRecordRuleCatalogue.FormatVersion);
        Assert.Equal("2026-12-28", ExamRecordRuleCatalogue.Version);
        Assert.Matches("^[a-f0-9]{64}$", ExamRecordRuleCatalogue.Digest);
        Assert.Equal("125f62873d40461e9230e7ea901afb357610dd8d4924cd772f1b67ffcfebfc82", ExamRecordRuleCatalogue.Digest);

        var rules = ExamRecordRuleCatalogue.All;
        Assert.Equal(50, rules.Count);
        Assert.Equal(rules.Count, rules.Select(rule => rule.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(rules.Count, rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            rules.OrderBy(rule => rule.Id, StringComparer.Ordinal).Select(rule => rule.Id),
            rules.Select(rule => rule.Id));
        foreach (var rule in rules)
        {
            Assert.Equal("emenda.exam-record." + rule.Code, rule.Id);
            Assert.Equal(rule.Id, ExamRecordRuleCatalogue.RuleId(rule.Code));
            Assert.Equal(rule, ExamRecordRuleCatalogue.Require(rule.Code));
            Assert.Equal(rule, ExamRecordRuleCatalogue.Find(rule.Id));
            Assert.Matches("^[a-z][a-z0-9_]*$", rule.Code);
            Assert.Contains(rule.Severity, new[] { "error", "warning", "info" });
            Assert.Contains(rule.Layer, new[] { "schema", "provider", "agent" });
            Assert.False(string.IsNullOrWhiteSpace(rule.Scope));
            Assert.False(string.IsNullOrWhiteSpace(rule.Trigger));
            Assert.False(string.IsNullOrWhiteSpace(rule.EvidenceRequirement));
            Assert.False(string.IsNullOrWhiteSpace(rule.Repair));
            Assert.False(string.IsNullOrWhiteSpace(rule.PositiveFixture));
            Assert.False(string.IsNullOrWhiteSpace(rule.NegativeFixture));
            Assert.NotEqual(rule.PositiveFixture, rule.NegativeFixture);
            Assert.Contains(rule.Severity, rule.ExpectedFinding);
            Assert.Contains(rule.Code, rule.ExpectedFinding);
            Assert.NotEmpty(rule.Repair);
        }
        var fixtureNames = rules.SelectMany(rule => new[] { rule.PositiveFixture, rule.NegativeFixture }).ToList();
        Assert.Equal(fixtureNames.Count, fixtureNames.Distinct(StringComparer.Ordinal).Count());

        var published = JsonNode.Parse(ExamRecordRuleCatalogue.Json)!.AsObject();
        Assert.Equal(1, published["formatVersion"]!.GetValue<int>());
        Assert.Equal(ExamRecordRuleCatalogue.Version, published["version"]!.GetValue<string>());
        Assert.Equal(ExamRecordRuleCatalogue.Digest, published["digest"]!.GetValue<string>());
        Assert.Equal(rules.Count, published["rules"]!.AsArray().Count);

        // The digest is the SHA-256 of the canonical body without the digest member.
        var body = published.DeepClone().AsObject();
        body.Remove("digest");
        var canonical = body.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false });
        var recomputed = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        Assert.Equal(recomputed, ExamRecordRuleCatalogue.Digest);
    }

    [Theory]
    [MemberData(nameof(RuleCodes))]
    public void CatalogueRuleHasPositiveAndNegativeFixtures(string code)
    {
        var rule = ExamRecordRuleCatalogue.Require(code);

        var positive = ExamRecordFixtures.Build(rule.PositiveFixture);
        var positiveRun = Run(positive);
        var hit = positiveRun.Findings.FirstOrDefault(finding => finding.Code == rule.Code);
        Assert.True(hit is not null, $"Positive fixture '{rule.PositiveFixture}' for {rule.Code} did not produce the expected finding.");
        Assert.Equal(rule.Severity, hit!.Severity);
        Assert.Equal(rule.Id, hit.RuleId);
        Assert.Equal(ExamRecordRuleCatalogue.Version, hit.RuleVersion);
        Assert.Equal(rule.Repair, hit.Repair);
        Assert.StartsWith("/", hit.Pointer);
        if (positiveRun.Change is not null)
        {
            Assert.Equal(ExamRecordRuleCatalogue.Version, positiveRun.Change.RuleVersion);
            Assert.Equal(ExamRecordRuleCatalogue.Digest, positiveRun.Change.RuleDigest);
        }
        else
        {
            Assert.Equal(ExamRecordRuleCatalogue.Version, positiveRun.Validation!.RuleVersion);
            Assert.Equal(ExamRecordRuleCatalogue.Digest, positiveRun.Validation.RuleDigest);
        }

        var negative = ExamRecordFixtures.Build(rule.NegativeFixture);
        var negativeRun = Run(negative);
        Assert.True(
            negativeRun.Accepted,
            $"Negative fixture '{rule.NegativeFixture}' for {rule.Code} was rejected: " + string.Join("; ", negativeRun.Findings.Select(finding => finding.Code + "@" + finding.Pointer)));
        Assert.DoesNotContain(negativeRun.Findings, finding => finding.Code == rule.Code);
    }

    [Fact]
    public void AcceptanceCaseDerivesOneResidualGroupWithoutAddingControlAgain()
    {
        var document = ExamRecordFixtures.AcceptanceResidualDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.Empty(result.Findings);
        Assert.True(result.Accepted);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal("q1", question.Ref);
        Assert.Equal(9m, question.Earned!.Value);
        Assert.Equal(13m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        Assert.True(question.Complete);
        Assert.False(question.Unscored);

        var control = question.Groups.Single(group => group.Id == "g-control");
        Assert.Equal("recorded", control.Basis);
        Assert.Equal(9m, control.DeclaredEarned!.Value);
        Assert.Equal(13m, control.DeclaredMaximum!.Value);
        Assert.True(control.CountsTowardQuestionTotal);
        Assert.False(control.DerivedFromControlTotal);

        var residual = question.Groups.Single(group => group.DerivedFromControlTotal);
        Assert.Equal("g-control.residual", residual.Id);
        Assert.Equal("reconstructed", residual.Basis);
        Assert.Equal(8m, residual.DeclaredEarned!.Value);
        Assert.Equal(8m, residual.DeclaredMaximum!.Value);
        Assert.Equal(8m, residual.ComputedEarned!.Value);
        Assert.Equal(8m, residual.ComputedMaximum!.Value);
        Assert.Equal(new[] { "p6" }, residual.Members);
        Assert.Equal(new[] { "p6" }, residual.ScoredPositions);
        Assert.False(residual.CountsTowardQuestionTotal);
        Assert.False(residual.IndependentCorroboration);
        Assert.True(residual.Complete);

        Assert.Equal(3, question.ByBasis.Count);
        var recordedBasis = question.ByBasis.Single(basis => basis.Basis == "recorded");
        Assert.Equal(9m, recordedBasis.Earned);
        Assert.Equal(13m, recordedBasis.Maximum!.Value);
        Assert.Equal(1, recordedBasis.Groups);
        var directBasis = question.ByBasis.Single(basis => basis.Basis == "direct");
        Assert.Equal(1m, directBasis.Earned);
        Assert.Equal(5m, directBasis.Maximum!.Value);
        Assert.Equal(1, directBasis.Groups);
        var reconstructedBasis = question.ByBasis.Single(basis => basis.Basis == "reconstructed");
        Assert.Equal(8m, reconstructedBasis.Earned);
        Assert.Equal(8m, reconstructedBasis.Maximum!.Value);
        Assert.True(reconstructedBasis.IncludesDerivedResidual);

        // The control total is never added again and the shared mark is counted once.
        Assert.Equal(9m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(13m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.Equal(1m, directBasis.Earned);
        Assert.NotEqual(5m, directBasis.Earned);
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "control_score_reuse" or "score_mismatch" or "duplicate_group");
    }

    [Fact]
    public void CoverageKeepsSlicesSeparateAndAllowsFullPagesWithPartialAnswerAreas()
    {
        var document = ExamRecordFixtures.Clean();
        document["pages"] = new JsonArray(
            ExamRecordFixtures.Page(),
            ExamRecordFixtures.Page(ExamRecordFixtures.PageId2, ExamRecordFixtures.DigestB, order: 2));
        document["source"]!.AsObject()["evidence"]!.AsArray().Add(
            ExamRecordFixtures.PageEvidence("ev-2", ExamRecordFixtures.PageId2, ExamRecordFixtures.DigestB));
        var question = document["questions"]!.AsArray()[0]!.AsObject();
        var second = ExamRecordFixtures.Position("q1.r2", "sid-q1-r2", withMark: false);
        second["response"] = new JsonObject
        {
            ["state"] = ExamRecordFixtures.TextFact("missing_answer_region", "transcription", "verified", new[] { "ev-2" }),
            ["missingEvidence"] = new JsonArray(ExamRecordFixtures.TextFact("missing_region", "transcription", "verified", new[] { "ev-2" })),
        };
        question["responsePositions"]!.AsArray().Add(second);
        document["coverage"] = ExamRecordFixtures.Coverage(
            ExamRecordFixtures.Slice(2, 2),
            ExamRecordFixtures.Slice(1, 1),
            ExamRecordFixtures.Slice(2, 1, ("missing_region", 1)),
            ExamRecordFixtures.Slice(2, 1, ("missing_region", 1)));

        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Equal(ExamRecordOutcome.AcceptedWithGaps, result.Outcome);
        Assert.Equal("declared_inventory", result.Coverage.Basis);

        Assert.Equal(2, result.Coverage.Pages.Total);
        Assert.Equal(2, result.Coverage.Pages.Covered);
        Assert.Empty(result.Coverage.Pages.Gaps);

        Assert.Equal(1, result.Coverage.Questions.Total);
        Assert.Equal(1, result.Coverage.Questions.Covered);
        Assert.Empty(result.Coverage.Questions.Gaps);

        Assert.Equal(2, result.Coverage.AnswerAreas.Total);
        Assert.Equal(1, result.Coverage.AnswerAreas.Covered);
        Assert.Contains(result.Coverage.AnswerAreas.Gaps, gap => gap.Kind == "missing_region" && gap.Count == 1);

        Assert.Equal(2, result.Coverage.Evaluation.Total);
        Assert.Equal(1, result.Coverage.Evaluation.Covered);
        Assert.Contains(result.Coverage.Evaluation.Gaps, gap => gap.Kind == "missing_region" && gap.Count == 1);

        Assert.Contains(result.Findings, finding => finding.Code == "missing_evidence" && finding.Severity == "warning");
        Assert.Contains(result.Findings, finding => finding.Code == "incomplete_coverage" && finding.Severity == "warning");
        Assert.DoesNotContain(result.Findings, finding => finding.Severity == "error");
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "coverage_gap_mismatch" or "coverage_total_mismatch");
        Assert.Contains(result.PendingItems, item => item.Kind == "missing_region" && item.Pointer == "/coverage/answerAreas");
    }

    [Fact]
    public void CoverageDistinguishesUncheckedCheckedBlankUnreadableAndInaccessiblePages()
    {
        const string page2 = "44444444-4444-4444-8444-444444444444";
        const string page3 = "55555555-5555-4555-8555-555555555555";
        const string page4 = "66666666-6666-4666-8666-666666666666";
        const string page5 = "77777777-7777-4777-8777-777777777777";
        var document = ExamRecordFixtures.Clean();
        document["pages"] = new JsonArray(
            ExamRecordFixtures.Page(ExamRecordFixtures.PageId, ExamRecordFixtures.DigestA, order: 1),
            ExamRecordFixtures.Page(page2, ExamRecordFixtures.DigestB, order: 2),
            ExamRecordFixtures.Page(page3, ExamRecordFixtures.DigestB, order: 3),
            ExamRecordFixtures.Page(page4, ExamRecordFixtures.DigestB, order: 4),
            ExamRecordFixtures.Page(page5, ExamRecordFixtures.DigestB, order: 5));
        document["coverage"] = ExamRecordFixtures.Coverage(
            ExamRecordFixtures.Slice(5, 1, ("checked_blank", 1), ("unreadable", 1), ("inaccessible", 1), ("unchecked", 1)),
            ExamRecordFixtures.Slice(1, 1),
            ExamRecordFixtures.Slice(1, 1),
            ExamRecordFixtures.Slice(1, 1));
        var context = new ExamRecordValidationContext
        {
            PageStates = new Dictionary<Guid, PageInspectionState>
            {
                [Guid.Parse(ExamRecordFixtures.PageId)] = PageInspectionState.Checked,
                [Guid.Parse(page2)] = PageInspectionState.CheckedBlank,
                [Guid.Parse(page3)] = PageInspectionState.Unreadable,
                [Guid.Parse(page4)] = PageInspectionState.Inaccessible,
            },
        };

        var result = ExamRecordValidator.Validate(null, document, context);

        Assert.Equal("declared_inventory", result.Coverage.Basis);
        Assert.Equal(5, result.Coverage.Pages.Total);
        Assert.Equal(1, result.Coverage.Pages.Covered);
        Assert.Collection(result.Coverage.Pages.Gaps,
            gap => { Assert.Equal("unchecked", gap.Kind); Assert.Equal(1, gap.Count); },
            gap => { Assert.Equal("unreadable", gap.Kind); Assert.Equal(1, gap.Count); },
            gap => { Assert.Equal("inaccessible", gap.Kind); Assert.Equal(1, gap.Count); },
            gap => { Assert.Equal("checked_blank", gap.Kind); Assert.Equal(1, gap.Count); });
        // The other slices are reported separately and are never derived from page coverage.
        Assert.Equal(1, result.Coverage.Questions.Total);
        Assert.Equal(1, result.Coverage.AnswerAreas.Total);
        Assert.Equal(1, result.Coverage.Evaluation.Total);
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "coverage_total_mismatch" or "coverage_gap_mismatch");
    }

    [Fact]
    public void EstimatedScoreStaysSeparateAndNeverBecomesTheOfficialTotal()
    {
        var document = ExamRecordFixtures.AcceptanceResidualDocument();
        document["questions"]!.AsArray()[0]!.AsObject()["scoreGroups"]!.AsArray()
            .Add(ExamRecordFixtures.Group("g-est", new[] { "p6" }, 4, 4, "estimated"));

        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(9m, question.Earned!.Value);
        Assert.Equal(13m, question.Maximum!.Value);
        var estimatedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "estimated");
        Assert.Equal(4m, estimatedBasis.Earned);
        Assert.Equal(4m, estimatedBasis.Maximum!.Value);
        Assert.Equal(1, estimatedBasis.Groups);
        var estimatedGroup = question.Groups.Single(group => group.Id == "g-est");
        Assert.False(estimatedGroup.CountsTowardQuestionTotal);
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");
    }

    [Fact]
    public void EstimatedOnlyQuestionNeverBecomesTheOfficialTotal()
    {
        var document = ExamRecordFixtures.ImplicitEstimatedOnlyDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Null(question.Earned);
        Assert.Null(question.Maximum);
        Assert.False(question.HasScore);
        Assert.False(question.Complete);
        Assert.Equal("none", question.OfficialBasis);
        var group = Assert.Single(question.Groups);
        Assert.Equal("estimated", group.Basis);
        Assert.False(group.CountsTowardQuestionTotal);
        Assert.Equal(4m, group.ComputedEarned!.Value);
        Assert.Equal(5m, group.ComputedMaximum!.Value);
        var estimatedBasis = Assert.Single(question.ByBasis);
        Assert.Equal("estimated", estimatedBasis.Basis);
        Assert.Equal(4m, estimatedBasis.Earned);
        Assert.Equal(5m, estimatedBasis.Maximum!.Value);
        Assert.Equal(1, estimatedBasis.Groups);
        Assert.Null(result.Reconciliation.Overall.Earned);
        Assert.Null(result.Reconciliation.Overall.Maximum);
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");
    }

    [Fact]
    public void MixedBasisQuestionKeepsEveryBasisSeparate()
    {
        var document = ExamRecordFixtures.ImplicitMixedBasisDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal("mixed", question.OfficialBasis);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(10m, question.Maximum!.Value);
        Assert.Equal(4, question.Groups.Count);
        Assert.Equal(4, question.ByBasis.Count);
        foreach (var (basis, earned, maximum) in new[] { ("recorded", 2m, 5m), ("direct", 1m, 2m), ("reconstructed", 2m, 3m), ("estimated", 4m, 4m) })
        {
            var group = Assert.Single(question.Groups, candidate => candidate.Basis == basis);
            Assert.Equal(earned, group.ComputedEarned!.Value);
            Assert.Equal(maximum, group.ComputedMaximum!.Value);
            Assert.Equal(basis != "estimated", group.CountsTowardQuestionTotal);
            var total = Assert.Single(question.ByBasis, candidate => candidate.Basis == basis);
            Assert.Equal(earned, total.Earned);
            Assert.Equal(maximum, total.Maximum!.Value);
            Assert.Equal(1, total.Groups);
        }
        Assert.Equal(5m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(10m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");
    }

    [Fact]
    public void UnknownBasisMarkStaysUnofficialAndIsNotRelabelled()
    {
        var document = ExamRecordFixtures.ImplicitUnknownBasisDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(2m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        var recordedGroup = Assert.Single(question.Groups, candidate => candidate.Basis == "recorded");
        Assert.True(recordedGroup.CountsTowardQuestionTotal);
        Assert.Equal(2m, recordedGroup.ComputedEarned!.Value);
        var unknownGroup = Assert.Single(question.Groups, candidate => candidate.Basis == "unknown");
        Assert.False(unknownGroup.CountsTowardQuestionTotal);
        Assert.Equal(3m, unknownGroup.ComputedEarned!.Value);
        Assert.Equal(4m, unknownGroup.ComputedMaximum!.Value);
        var unknownBasis = Assert.Single(question.ByBasis, candidate => candidate.Basis == "unknown");
        Assert.Equal(3m, unknownBasis.Earned);
        Assert.Equal(4m, unknownBasis.Maximum!.Value);
        Assert.Equal(1, unknownBasis.Groups);
        Assert.DoesNotContain(question.ByBasis, candidate => candidate.Basis == "reconstructed");
        Assert.Equal(2m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(5m, result.Reconciliation.Overall.Maximum!.Value);
    }

    [Fact]
    public void UnscoredPaperIsValidAndDoesNotReportZeroScore()
    {
        var document = ExamRecordFixtures.Clean();
        document["source"]!.AsObject()["recordContext"]!.AsObject()["scoreStatus"] =
            ExamRecordFixtures.TextFact("unscored", "original_evidence");
        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.True(question.Unscored);
        Assert.Null(question.Earned);
        Assert.Null(question.Maximum);
        Assert.Equal("unscored", question.OfficialBasis);
        Assert.True(result.Reconciliation.Overall.Unscored);
        Assert.Null(result.Reconciliation.Overall.Earned);
        Assert.Null(result.Reconciliation.Overall.Maximum);
        Assert.False(result.Reconciliation.Overall.Complete);
    }

    [Fact]
    public void PartialPaperReconcilesSectionsAndOverallSeparately()
    {
        var document = ExamRecordFixtures.Clean();
        var questions = document["questions"]!.AsArray();
        var first = questions[0]!.AsObject();
        first["paperSection"] = ExamRecordFixtures.TextFact("Section A");
        var firstPosition = first["responsePositions"]!.AsArray()[0]!.AsObject();
        firstPosition["originalMarking"] = new JsonArray(ExamRecordFixtures.Mark("m1", 5, 5));
        first["scoreGroups"] = new JsonArray(ExamRecordFixtures.Group("g-recorded", new[] { "q1.r1" }, 5, 5, "recorded"));

        var secondPosition = ExamRecordFixtures.Position("q2.r1", "sid-q2-r1", withMark: false);
        secondPosition["response"] = new JsonObject();
        questions.Add(new JsonObject
        {
            ["ref"] = "q2",
            ["stableId"] = "sid-q2",
            ["paperSection"] = ExamRecordFixtures.TextFact("Section B"),
            ["responsePositions"] = new JsonArray(secondPosition),
        });
        document["coverage"] = ExamRecordFixtures.Coverage(
            ExamRecordFixtures.Slice(1, 1),
            ExamRecordFixtures.Slice(2, 2),
            ExamRecordFixtures.Slice(2, 1, ("unchecked", 1)),
            ExamRecordFixtures.Slice(2, 1, ("unchecked", 1)));

        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Equal(ExamRecordOutcome.AcceptedWithGaps, result.Outcome);
        Assert.DoesNotContain(result.Findings, finding => finding.Severity == "error");

        var firstQuestion = result.Reconciliation.Questions.Single(question => question.Ref == "q1");
        Assert.Equal("Section A", firstQuestion.Section);
        Assert.Equal(5m, firstQuestion.Earned!.Value);
        Assert.Equal(5m, firstQuestion.Maximum!.Value);
        Assert.True(firstQuestion.Complete);
        var secondQuestion = result.Reconciliation.Questions.Single(question => question.Ref == "q2");
        Assert.Equal("Section B", secondQuestion.Section);
        Assert.Null(secondQuestion.Earned);
        Assert.Null(secondQuestion.Maximum);
        Assert.False(secondQuestion.Complete);

        Assert.Equal(2, result.Reconciliation.Sections.Count);
        var sectionA = result.Reconciliation.Sections.Single(section => section.Section == "Section A");
        Assert.Equal(5m, sectionA.Earned!.Value);
        Assert.Equal(5m, sectionA.Maximum!.Value);
        Assert.True(sectionA.Complete);
        Assert.Equal(1, sectionA.QuestionCount);
        Assert.Equal(1, sectionA.EvaluatedQuestionCount);
        var sectionB = result.Reconciliation.Sections.Single(section => section.Section == "Section B");
        Assert.Null(sectionB.Earned);
        Assert.Null(sectionB.Maximum);
        Assert.False(sectionB.Complete);
        Assert.Equal(1, sectionB.QuestionCount);
        Assert.Equal(0, sectionB.EvaluatedQuestionCount);

        var overall = result.Reconciliation.Overall;
        Assert.Equal(5m, overall.Earned!.Value);
        Assert.Equal(5m, overall.Maximum!.Value);
        Assert.False(overall.Complete);
        Assert.Equal(2, overall.QuestionCount);
        Assert.Equal(1, overall.EvaluatedQuestionCount);
    }

    [Fact]
    public void UnknownContextAndAnswerStayUnknownWithoutInference()
    {
        var document = ExamRecordFixtures.Clean();
        var source = document["source"]!.AsObject();
        var recordContext = source["recordContext"]!.AsObject();
        recordContext.Remove("help");
        recordContext.Remove("attemptCount");
        recordContext.Remove("independence");
        recordContext.Remove("performanceTime");
        source.Remove("times");
        document["questions"]!.AsArray()[0]!.AsObject()["responsePositions"]!.AsArray()[0]!.AsObject()["response"]!.AsObject().Remove("finalAnswer");
        var before = document.ToJsonString();

        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Equal(ExamRecordOutcome.Accepted, result.Outcome);
        Assert.All(result.Findings, finding => Assert.Equal("info", finding.Severity));
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_help" && finding.Pointer == "/source/recordContext/help");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_help" && finding.Pointer == "/source/recordContext/attemptCount");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_activity_context" && finding.Pointer == "/source/recordContext/independence");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_activity_context" && finding.Pointer == "/source/recordContext/performanceTime");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_activity_context" && finding.Pointer == "/source/times/examDate");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_answer" && finding.Pointer == "/questions/0/responsePositions/0/response/finalAnswer");
        Assert.Equal(before, document.ToJsonString());
    }

    [Fact]
    public void AbsentRecordContextEmitsUnknownContextFindingsWithoutDefaults()
    {
        var document = ExamRecordFixtures.MissingRecordContextDocument();
        var before = document.ToJsonString();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Equal(ExamRecordOutcome.Accepted, result.Outcome);
        Assert.All(result.Findings, finding => Assert.Equal("info", finding.Severity));
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_help" && finding.Pointer == "/source/recordContext/help");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_help" && finding.Pointer == "/source/recordContext/attemptCount");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_activity_context" && finding.Pointer == "/source/recordContext/independence");
        Assert.Contains(result.Findings, finding => finding.Code == "unknown_activity_context" && finding.Pointer == "/source/recordContext/performanceTime");
        Assert.DoesNotContain(result.Findings, finding => finding.Pointer == "/source/times/examDate");
        Assert.Equal(before, document.ToJsonString());
        Assert.False(document["source"]!.AsObject().ContainsKey("recordContext"));

        var withoutTimes = document.DeepClone().AsObject();
        withoutTimes["source"]!.AsObject().Remove("times");
        var withoutTimesResult = ExamRecordValidator.Validate(null, withoutTimes);
        Assert.Contains(withoutTimesResult.Findings, finding => finding.Code == "unknown_activity_context" && finding.Pointer == "/source/times/examDate");
    }

    [Fact]
    public void ScoreIsNeverInferredFromMarkCount()
    {
        var document = ExamRecordFixtures.Clean();
        var marks = new JsonArray();
        for (var index = 1; index <= 4; index++)
            marks.Add(ExamRecordFixtures.Mark($"m{index}", 0, 1));
        document["questions"]!.AsArray()[0]!.AsObject()["responsePositions"]!.AsArray()[0]!.AsObject()["originalMarking"] = marks;

        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(0m, question.Earned!.Value);
        Assert.Equal(4m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        Assert.DoesNotContain(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.NotEqual(4m, question.Earned.Value);
    }

    [Fact]
    public void RecordedNegativeDeductionIsAcceptedAndKeepsItsValue()
    {
        var document = ExamRecordFixtures.RecordedDeductionDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(-1m, question.Earned!.Value);
        Assert.Equal(0m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);

        var withoutMaximum = ExamRecordFixtures.RecordedDeductionWithoutMaximumDocument();
        var withoutMaximumResult = ExamRecordValidator.Validate(null, withoutMaximum);
        Assert.True(withoutMaximumResult.Accepted);
        Assert.Empty(withoutMaximumResult.Findings);
        var deduction = Assert.Single(withoutMaximumResult.Reconciliation.Questions);
        Assert.Equal(-1m, deduction.Earned!.Value);
        Assert.Null(deduction.Maximum);
        Assert.False(deduction.Complete);
    }

    [Fact]
    public void NegativeDeductionAgainstPositiveMaximumIsRejected()
    {
        var document = ExamRecordFixtures.NegativeDeductionWithPositiveMaximumDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.False(result.Accepted);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("invalid_range", finding.Code);
        Assert.Equal("error", finding.Severity);
        Assert.Equal("/questions/0/responsePositions/0/originalMarking/0/value", finding.Pointer);
        Assert.Equal(ExamRecordRuleCatalogue.Require("invalid_range").Repair, finding.Repair);
    }

    [Fact]
    public void ScoreAboveMaximumIsStillRejected()
    {
        var zeroMaximum = ExamRecordFixtures.Build("score_above_zero_maximum_rejected");
        var zeroResult = ExamRecordValidator.Validate(null, zeroMaximum.Document!);
        Assert.False(zeroResult.Accepted);
        var zeroFinding = Assert.Single(zeroResult.Findings);
        Assert.Equal("invalid_range", zeroFinding.Code);
        Assert.Equal("/questions/0/responsePositions/0/originalMarking/0/value", zeroFinding.Pointer);

        var positiveMaximum = ExamRecordFixtures.Build("score_above_positive_maximum_rejected");
        var positiveResult = ExamRecordValidator.Validate(null, positiveMaximum.Document!);
        Assert.False(positiveResult.Accepted);
        var positiveFinding = Assert.Single(positiveResult.Findings);
        Assert.Equal("invalid_range", positiveFinding.Code);
        Assert.Equal("/questions/0/responsePositions/0/originalMarking/0/value", positiveFinding.Pointer);
    }

    [Fact]
    public void UnresolvedAlignmentBlocksDeltaMarkWithWireFindingShape()
    {
        var fixture = ExamRecordFixtures.Build("mark_change_on_unresolved_scope_blocked");
        var result = ExamRecordValidator.ValidateChange(fixture.Baseline, fixture.Change!);
        Assert.False(result.Accepted);
        Assert.Equal(ExamRecordOutcome.Rejected, result.Outcome);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("unresolved_alignment_blocks_scope", finding.Code);
        Assert.Equal("error", finding.Severity);
        Assert.Equal("emenda.exam-record.unresolved_alignment_blocks_scope", finding.RuleId);
        Assert.Equal(ExamRecordRuleCatalogue.Version, finding.RuleVersion);
        Assert.Equal("/delta/questions/0/responsePositions/0/originalMarking", finding.Pointer);
        Assert.NotNull(finding.Location);
        Assert.Equal("sid-q1-r2", finding.Location!.Container);
        Assert.Equal(ExamRecordRuleCatalogue.Require("unresolved_alignment_blocks_scope").Repair, finding.Repair);

        var json = JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal("unresolved_alignment_blocks_scope", root.GetProperty("code").GetString());
        Assert.Equal("error", root.GetProperty("severity").GetString());
        Assert.Equal("emenda.exam-record.unresolved_alignment_blocks_scope", root.GetProperty("ruleId").GetString());
        Assert.Equal(ExamRecordRuleCatalogue.Version, root.GetProperty("ruleVersion").GetString());
        Assert.Equal("/delta/questions/0/responsePositions/0/originalMarking", root.GetProperty("pointer").GetString());
        Assert.Equal("sid-q1-r2", root.GetProperty("location").GetProperty("container").GetString());
        Assert.True(root.TryGetProperty("repair", out _));
    }

    [Fact]
    public void UnresolvedAlignmentBlocksSnapshotMarkChange()
    {
        var baseline = ExamRecordFixtures.UnresolvedBaseline();
        var proposed = baseline.DeepClone().AsObject();
        var position = proposed["questions"]!.AsArray()[0]!.AsObject()["responsePositions"]!.AsArray()[0]!.AsObject();
        position["originalMarking"] = new JsonArray(ExamRecordFixtures.Mark("m1", 3, 5));

        var result = ExamRecordValidator.Validate(baseline, proposed);
        Assert.False(result.Accepted);
        var finding = result.Findings.Single(candidate => candidate.Code == "unresolved_alignment_blocks_scope");
        Assert.Equal("/questions/0/responsePositions/0/originalMarking", finding.Pointer);
        Assert.Equal("sid-q1-r2", finding.Location!.Container);
    }

    [Fact]
    public void QuestionLevelUnresolvedAlignmentMakesDescendantEvaluationPendingReview()
    {
        var document = ExamRecordFixtures.QuestionAlignmentDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.DoesNotContain(result.Findings, finding => finding.Severity == "error");
        Assert.Equal(ExamRecordOutcome.AcceptedWithGaps, result.Outcome);
        Assert.Equal(1, result.Coverage.AnswerAreas.Total);
        Assert.Equal(1, result.Coverage.AnswerAreas.Covered);
        Assert.Empty(result.Coverage.AnswerAreas.Gaps);
        Assert.Equal(1, result.Coverage.Evaluation.Total);
        Assert.Equal(0, result.Coverage.Evaluation.Covered);
        var gap = Assert.Single(result.Coverage.Evaluation.Gaps);
        Assert.Equal("pending_review", gap.Kind);
        Assert.Equal(1, gap.Count);
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "coverage_total_mismatch" or "coverage_gap_mismatch");
    }

    [Fact]
    public void SubpartLevelUnresolvedAlignmentMakesDescendantPositionsPendingReview()
    {
        var document = ExamRecordFixtures.SubpartAlignmentDocument();
        var result = ExamRecordValidator.Validate(null, document);
        Assert.DoesNotContain(result.Findings, finding => finding.Severity == "error");
        Assert.Equal(ExamRecordOutcome.AcceptedWithGaps, result.Outcome);
        Assert.Equal(2, result.Coverage.AnswerAreas.Total);
        Assert.Equal(1, result.Coverage.AnswerAreas.Covered);
        var answerGap = Assert.Single(result.Coverage.AnswerAreas.Gaps);
        Assert.Equal("pending_review", answerGap.Kind);
        Assert.Equal(1, answerGap.Count);
        Assert.Equal(2, result.Coverage.Evaluation.Total);
        Assert.Equal(0, result.Coverage.Evaluation.Covered);
        var evaluationGap = Assert.Single(result.Coverage.Evaluation.Gaps);
        Assert.Equal("pending_review", evaluationGap.Kind);
        Assert.Equal(2, evaluationGap.Count);
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "coverage_total_mismatch" or "coverage_gap_mismatch");
    }

    [Fact]
    public void EstimatedMemberInReconstructedGroupStaysEstimatedAndUnofficial()
    {
        var document = ExamRecordFixtures.EstimatedMemberInReconstructedGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete" && finding.Severity == "warning");
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Null(question.Earned);
        Assert.Null(question.Maximum);
        Assert.Equal("none", question.OfficialBasis);
        Assert.False(question.Complete);

        var reconstructed = Assert.Single(question.Groups, group => group.Id == "g-reconstructed");
        Assert.Equal("reconstructed", reconstructed.Basis);
        Assert.Null(reconstructed.ComputedEarned);
        Assert.Null(reconstructed.ComputedMaximum);
        Assert.False(reconstructed.Complete);
        Assert.False(reconstructed.CountsTowardQuestionTotal);

        var estimated = Assert.Single(question.ByBasis, basis => basis.Basis == "estimated");
        Assert.Equal(4m, estimated.Earned);
        Assert.Equal(4m, estimated.Maximum!.Value);
        Assert.Equal(1, estimated.Groups);
        Assert.DoesNotContain(question.ByBasis, basis => basis.Basis == "reconstructed");

        var estimatedGroup = Assert.Single(question.Groups, group => group.Basis == "estimated");
        Assert.False(estimatedGroup.CountsTowardQuestionTotal);
        Assert.Equal(4m, estimatedGroup.ComputedEarned!.Value);
        Assert.Equal(4m, estimatedGroup.ComputedMaximum!.Value);
    }

    [Fact]
    public void DirectMemberInRecordedGroupKeepsDirectBasisAndRecordedGroupIncomplete()
    {
        var document = ExamRecordFixtures.DirectMemberInRecordedGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete" && finding.Severity == "warning");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(3m, question.Earned!.Value);
        Assert.Equal(4m, question.Maximum!.Value);
        Assert.Equal("direct", question.OfficialBasis);
        Assert.True(question.Complete);

        var recorded = Assert.Single(question.Groups, group => group.Id == "g-recorded");
        Assert.Equal("recorded", recorded.Basis);
        Assert.Null(recorded.ComputedEarned);
        Assert.Null(recorded.ComputedMaximum);
        Assert.False(recorded.Complete);
        Assert.False(recorded.CountsTowardQuestionTotal);

        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(3m, direct.Earned);
        Assert.Equal(4m, direct.Maximum!.Value);
        Assert.Equal(1, direct.Groups);
        Assert.DoesNotContain(question.ByBasis, basis => basis.Basis == "recorded");
    }

    [Fact]
    public void AbsentDeclaredMaximumKeepsGroupIncompleteWithoutScoreMismatch()
    {
        var document = ExamRecordFixtures.GroupWithAbsentDeclaredMaximumDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Pointer == "/questions/0/scoreGroups/0/maximum");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(2m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("reconstructed", question.OfficialBasis);
        Assert.False(question.Complete);

        var group = Assert.Single(question.Groups, candidate => candidate.Id == "g-reconstructed");
        Assert.Equal(2m, group.DeclaredEarned!.Value);
        Assert.Null(group.DeclaredMaximum);
        Assert.Equal(5m, group.ComputedMaximum!.Value);
        Assert.False(group.Complete);

        var basis = Assert.Single(question.ByBasis, candidate => candidate.Basis == "reconstructed");
        Assert.Equal(2m, basis.Earned);
        Assert.Equal(5m, basis.Maximum!.Value);
        Assert.False(basis.Complete);
    }

    [Fact]
    public void MixedBasisGroupMissingMaximumKeepsEveryBasisInOfficialTotal()
    {
        var document = ExamRecordFixtures.MixedBasisGroupReproductionDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Severity == "warning"
            && finding.Pointer == "/questions/0/scoreGroups/0/maximum");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);
        Assert.True(question.HasScore);
        Assert.False(question.Complete);
        Assert.Equal(5m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(7m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.False(result.Reconciliation.Overall.Complete);

        var reconstructed = Assert.Single(question.Groups, group => group.Id == "g-recon");
        Assert.Equal("reconstructed", reconstructed.Basis);
        Assert.Equal(3m, reconstructed.ComputedEarned!.Value);
        Assert.Equal(5m, reconstructed.ComputedMaximum!.Value);
        Assert.True(reconstructed.CountsTowardQuestionTotal);
        Assert.False(reconstructed.Complete);

        var direct = Assert.Single(question.Groups, group => group.Basis == "direct");
        Assert.Equal("(marks:direct)", direct.Id);
        Assert.Equal(2m, direct.ComputedEarned!.Value);
        Assert.Equal(2m, direct.ComputedMaximum!.Value);
        Assert.True(direct.CountsTowardQuestionTotal);
        Assert.False(direct.Complete);

        Assert.Equal(2, question.ByBasis.Count);
        var reconstructedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(3m, reconstructedBasis.Earned);
        Assert.Equal(5m, reconstructedBasis.Maximum!.Value);
        Assert.False(reconstructedBasis.Complete);
        Assert.Equal(1, reconstructedBasis.Groups);
        var directBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, directBasis.Earned);
        Assert.Equal(2m, directBasis.Maximum!.Value);
        Assert.False(directBasis.Complete);
        Assert.Equal(1, directBasis.Groups);
    }

    [Fact]
    public void MixedBasisGroupWithDeclaredValuesReconcilesAsOneDeclaredGroup()
    {
        var document = ExamRecordFixtures.MixedBasisGroupWithDeclaredValuesDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("reconstructed", question.OfficialBasis);
        Assert.True(question.Complete);
        Assert.Equal(5m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(7m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.True(result.Reconciliation.Overall.Complete);

        var group = Assert.Single(question.Groups, candidate => candidate.Id == "g-recon");
        Assert.Equal("reconstructed", group.Basis);
        Assert.Equal(5m, group.DeclaredEarned!.Value);
        Assert.Equal(7m, group.DeclaredMaximum!.Value);
        Assert.Equal(5m, group.ComputedEarned!.Value);
        Assert.Equal(7m, group.ComputedMaximum!.Value);
        Assert.True(group.CountsTowardQuestionTotal);
        Assert.True(group.Complete);

        var basis = Assert.Single(question.ByBasis);
        Assert.Equal("reconstructed", basis.Basis);
        Assert.Equal(5m, basis.Earned);
        Assert.Equal(7m, basis.Maximum!.Value);
        Assert.True(basis.Complete);
        Assert.Equal(1, basis.Groups);
    }

    [Fact]
    public void MixedBasisGroupWithCapturedMembersAndNoDeclarationsStaysIncomplete()
    {
        var document = ExamRecordFixtures.MixedBasisGroupWithCapturedMembersDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Severity == "warning"
            && finding.Pointer == "/questions/0/scoreGroups/0/earned");
        Assert.Equal(2, result.Coverage.AnswerAreas.Covered);
        Assert.Empty(result.Coverage.AnswerAreas.Gaps);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);
        Assert.False(question.Complete);
        Assert.Equal(5m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(7m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.False(result.Reconciliation.Overall.Complete);

        var reconstructed = Assert.Single(question.Groups, group => group.Id == "g-recon");
        Assert.Equal("reconstructed", reconstructed.Basis);
        Assert.Null(reconstructed.DeclaredEarned);
        Assert.Null(reconstructed.DeclaredMaximum);
        Assert.Equal(3m, reconstructed.ComputedEarned!.Value);
        Assert.Equal(5m, reconstructed.ComputedMaximum!.Value);
        Assert.True(reconstructed.CountsTowardQuestionTotal);
        Assert.False(reconstructed.Complete);

        var direct = Assert.Single(question.Groups, group => group.Basis == "direct");
        Assert.Equal("(marks:direct)", direct.Id);
        Assert.Equal(2m, direct.ComputedEarned!.Value);
        Assert.Equal(2m, direct.ComputedMaximum!.Value);
        Assert.True(direct.CountsTowardQuestionTotal);
        Assert.False(direct.Complete);

        Assert.Equal(2, question.ByBasis.Count);
        var reconstructedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(3m, reconstructedBasis.Earned);
        Assert.Equal(5m, reconstructedBasis.Maximum!.Value);
        Assert.False(reconstructedBasis.Complete);
        Assert.Equal(1, reconstructedBasis.Groups);
        var directBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, directBasis.Earned);
        Assert.Equal(2m, directBasis.Maximum!.Value);
        Assert.False(directBasis.Complete);
        Assert.Equal(1, directBasis.Groups);
    }

    [Fact]
    public void RecordedControlWithOnlyDirectMembersReportsDirectBreakdown()
    {
        var document = ExamRecordFixtures.ControlWithAllMembersDirectlyScoredDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(3m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        Assert.True(question.Complete);
        Assert.Equal(3m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(5m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.True(result.Reconciliation.Overall.Complete);

        var control = Assert.Single(question.Groups, group => group.Id == "g-control");
        Assert.Equal("recorded", control.Basis);
        Assert.Equal(3m, control.DeclaredEarned!.Value);
        Assert.Equal(5m, control.DeclaredMaximum!.Value);
        Assert.True(control.CountsTowardQuestionTotal);
        Assert.False(control.DerivedFromControlTotal);

        var direct = Assert.Single(question.Groups, group => group.Id == "g-control.direct");
        Assert.Equal("direct", direct.Basis);
        Assert.Null(direct.DeclaredEarned);
        Assert.Null(direct.DeclaredMaximum);
        Assert.Equal(3m, direct.ComputedEarned!.Value);
        Assert.Equal(5m, direct.ComputedMaximum!.Value);
        Assert.True(direct.Complete);
        Assert.False(direct.CountsTowardQuestionTotal);
        Assert.False(direct.DerivedFromControlTotal);
        Assert.Equal(new[] { "p1", "p2" }, direct.Members);
        Assert.Equal(new[] { "p1", "p2" }, direct.ScoredPositions);

        Assert.Equal(2, question.ByBasis.Count);
        var recordedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(3m, recordedBasis.Earned);
        Assert.Equal(5m, recordedBasis.Maximum!.Value);
        Assert.True(recordedBasis.Complete);
        Assert.Equal(1, recordedBasis.Groups);
        var directBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(3m, directBasis.Earned);
        Assert.Equal(5m, directBasis.Maximum!.Value);
        Assert.True(directBasis.Complete);
        Assert.Equal(1, directBasis.Groups);
    }

    [Fact]
    public void ControlDirectContributionIsKeptWhenAnExplicitDirectGroupExists()
    {
        var document = ExamRecordFixtures.ControlWithExplicitDirectGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(9m, question.Earned!.Value);
        Assert.Equal(13m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);

        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(3m, direct.Earned);
        Assert.Equal(8m, direct.Maximum!.Value);
        Assert.Equal(2, direct.Groups);
        var reconstructed = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(8m, reconstructed.Earned);
        Assert.Equal(8m, reconstructed.Maximum!.Value);
        Assert.True(reconstructed.IncludesDerivedResidual);
    }

    [Fact]
    public void UngroupedMarkStaysInOfficialTotalBesideRecordedControl()
    {
        var document = ExamRecordFixtures.UngroupedMarkKeptBesideRecordedControlDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "score_mismatch" or "score_incomplete");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.True(question.HasScore);
        Assert.True(question.Complete);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(9m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(2m, recorded.Earned);
        Assert.Equal(5m, recorded.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(5m, direct.Earned);
        Assert.Equal(9m, direct.Maximum!.Value);
        Assert.Equal(2, direct.Groups);

        var ungrouped = Assert.Single(question.Groups, group => group.Id == "(marks:direct)");
        Assert.Equal(new[] { "p2" }, ungrouped.ScoredPositions);
        Assert.True(ungrouped.CountsTowardQuestionTotal);
        Assert.Equal(3m, ungrouped.ComputedEarned!.Value);
        Assert.Equal(4m, ungrouped.ComputedMaximum!.Value);
    }

    [Fact]
    public void UngroupedMarkStaysInOfficialTotalBesideExplicitGroup()
    {
        var document = ExamRecordFixtures.UngroupedMarkKeptBesideExplicitGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "score_mismatch" or "score_incomplete");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.True(question.Complete);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(9m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);

        var reconstructed = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(2m, reconstructed.Earned);
        Assert.Equal(5m, reconstructed.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(3m, direct.Earned);
        Assert.Equal(4m, direct.Maximum!.Value);
    }

    [Fact]
    public void UngroupedRecordedMarkSurvivesAnEstimatedGroup()
    {
        var document = ExamRecordFixtures.UngroupedRecordedMarkKeptBesideEstimatedGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");
        Assert.DoesNotContain(result.Findings, finding => finding.Code is "score_mismatch" or "score_incomplete");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.True(question.HasScore);
        Assert.True(question.Complete);
        Assert.Equal(3m, question.Earned!.Value);
        Assert.Equal(4m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(3m, recorded.Earned);
        Assert.Equal(4m, recorded.Maximum!.Value);
        var estimated = Assert.Single(question.ByBasis, basis => basis.Basis == "estimated");
        Assert.Equal(2m, estimated.Earned);
        Assert.Equal(5m, estimated.Maximum!.Value);

        var estimatedGroup = Assert.Single(question.Groups, group => group.Id == "g-est");
        Assert.False(estimatedGroup.CountsTowardQuestionTotal);
        var recordedGroup = Assert.Single(question.Groups, group => group.Id == "(marks:recorded)");
        Assert.True(recordedGroup.CountsTowardQuestionTotal);
    }

    [Fact]
    public void UngroupedSharedMarkIsCountedOnceBesideExplicitGroup()
    {
        var document = ExamRecordFixtures.SharedMarkKeptBesideExplicitGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.True(question.Complete);
        Assert.Equal(3m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(2m, recorded.Earned);
        Assert.Equal(2m, recorded.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(1m, direct.Earned);
        Assert.Equal(5m, direct.Maximum!.Value);

        var sharedGroup = Assert.Single(question.Groups, group => group.Id == "(marks:direct)");
        Assert.Equal(new[] { "sm1" }, sharedGroup.Members);
        Assert.Equal(new[] { "p1", "p2" }, sharedGroup.ScoredPositions);
        Assert.True(sharedGroup.CountsTowardQuestionTotal);
        Assert.Equal(1m, sharedGroup.ComputedEarned!.Value);
    }

    [Fact]
    public void PartiallyDeclaredMixedBasisGroupDeclaringEarnedCountsMembersOnce()
    {
        var document = ExamRecordFixtures.MixedBasisGroupPartiallyDeclaredEarnedDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Severity == "warning"
            && finding.Pointer == "/questions/0/scoreGroups/0/maximum");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);
        Assert.False(question.Complete);
        Assert.Equal(5m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(7m, result.Reconciliation.Overall.Maximum!.Value);
        Assert.False(result.Reconciliation.Overall.Complete);

        var group = Assert.Single(question.Groups, candidate => candidate.Id == "g-recon");
        Assert.Equal(5m, group.DeclaredEarned!.Value);
        Assert.Null(group.DeclaredMaximum);
        Assert.Equal(3m, group.ComputedEarned!.Value);
        Assert.Equal(5m, group.ComputedMaximum!.Value);
        Assert.True(group.CountsTowardQuestionTotal);
        Assert.False(group.Complete);

        var direct = Assert.Single(question.Groups, candidate => candidate.Id == "(marks:direct)");
        Assert.Equal(2m, direct.ComputedEarned!.Value);
        Assert.Equal(2m, direct.ComputedMaximum!.Value);
        Assert.True(direct.CountsTowardQuestionTotal);
        Assert.False(direct.Complete);

        var reconstructedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(3m, reconstructedBasis.Earned);
        Assert.Equal(5m, reconstructedBasis.Maximum!.Value);
        Assert.False(reconstructedBasis.Complete);
        var directBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, directBasis.Earned);
        Assert.Equal(2m, directBasis.Maximum!.Value);
        Assert.False(directBasis.Complete);
    }

    [Fact]
    public void PartiallyDeclaredMixedBasisGroupDeclaringMaximumCountsMembersOnce()
    {
        var document = ExamRecordFixtures.MixedBasisGroupPartiallyDeclaredMaximumDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Severity == "warning"
            && finding.Pointer == "/questions/0/scoreGroups/0/earned");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);
        Assert.False(question.Complete);

        var group = Assert.Single(question.Groups, candidate => candidate.Id == "g-recon");
        Assert.Null(group.DeclaredEarned);
        Assert.Equal(7m, group.DeclaredMaximum!.Value);
        Assert.Equal(3m, group.ComputedEarned!.Value);
        Assert.Equal(5m, group.ComputedMaximum!.Value);
        Assert.True(group.CountsTowardQuestionTotal);
        Assert.False(group.Complete);

        var reconstructedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(3m, reconstructedBasis.Earned);
        Assert.Equal(5m, reconstructedBasis.Maximum!.Value);
        Assert.False(reconstructedBasis.Complete);
        var directBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, directBasis.Earned);
        Assert.Equal(2m, directBasis.Maximum!.Value);
        Assert.False(directBasis.Complete);
    }

    [Fact]
    public void PartiallyDeclaredRecordedMixedBasisGroupCountsMembersOnce()
    {
        var document = ExamRecordFixtures.RecordedMixedBasisGroupPartiallyDeclaredDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Pointer == "/questions/0/scoreGroups/0/maximum");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(5m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("mixed", question.OfficialBasis);
        Assert.False(question.Complete);

        var group = Assert.Single(question.Groups, candidate => candidate.Id == "g-rec");
        Assert.Equal(3m, group.ComputedEarned!.Value);
        Assert.Equal(5m, group.ComputedMaximum!.Value);
        Assert.True(group.CountsTowardQuestionTotal);
        Assert.False(group.Complete);

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(3m, recorded.Earned);
        Assert.Equal(5m, recorded.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, direct.Earned);
        Assert.Equal(2m, direct.Maximum!.Value);
    }

    [Fact]
    public void RecordedGroupDeclaringOneFieldStillReportsMismatch()
    {
        var document = ExamRecordFixtures.RecordedGroupPartiallyDeclaredMismatchDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        var mismatch = Assert.Single(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Equal("warning", mismatch.Severity);
        Assert.Equal("/questions/0/scoreGroups/0", mismatch.Pointer);
        Assert.Contains(result.Findings, finding => finding.Code == "score_incomplete"
            && finding.Pointer == "/questions/0/scoreGroups/0/maximum");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(4m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        Assert.False(question.Complete);
    }

    [Fact]
    public void DuplicateMemberIsNeverCountedTwiceInReconciliation()
    {
        var fixture = ExamRecordFixtures.Build("duplicate_score_group_member_rejected");
        var result = ExamRecordValidator.Validate(null, fixture.Document!);

        Assert.False(result.Accepted);
        var error = Assert.Single(result.Findings, finding => finding.Code == "duplicate_member");
        Assert.Equal("error", error.Severity);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(2m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
    }

    [Fact]
    public void ControlWithNegativeResidualKeepsDirectContributionVisible()
    {
        var document = ExamRecordFixtures.ControlWithNegativeResidualDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        var mismatch = Assert.Single(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Equal("/questions/0/scoreGroups/0", mismatch.Pointer);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(1m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);

        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, direct.Earned);
        Assert.Equal(3m, direct.Maximum!.Value);
        Assert.True(direct.Complete);
    }

    [Fact]
    public void EstimatedMemberInFullyDeclaredGroupStaysVisibleAndUnofficial()
    {
        var document = ExamRecordFixtures.EstimatedMemberInFullyDeclaredGroupDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(3m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        Assert.True(question.Complete);

        var group = Assert.Single(question.Groups, candidate => candidate.Id == "g-recorded");
        Assert.Equal(3m, group.DeclaredEarned!.Value);
        Assert.Equal(3m, group.ComputedEarned!.Value);
        Assert.True(group.CountsTowardQuestionTotal);

        var estimated = Assert.Single(question.Groups, candidate => candidate.Basis == "estimated");
        Assert.Equal("(marks:estimated)", estimated.Id);
        Assert.False(estimated.CountsTowardQuestionTotal);
        Assert.Equal(1m, estimated.ComputedEarned!.Value);
        Assert.Equal(2m, estimated.ComputedMaximum!.Value);
        Assert.Equal(new[] { "p2" }, estimated.ScoredPositions);

        var recordedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(3m, recordedBasis.Earned);
        Assert.Equal(7m, recordedBasis.Maximum!.Value);
        var estimatedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "estimated");
        Assert.Equal(1m, estimatedBasis.Earned);
        Assert.Equal(2m, estimatedBasis.Maximum!.Value);
        Assert.Equal(1, estimatedBasis.Groups);
        Assert.Equal(3m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(7m, result.Reconciliation.Overall.Maximum!.Value);
    }

    [Fact]
    public void UnknownMemberInRecordedControlStaysVisibleAndUnofficial()
    {
        var document = ExamRecordFixtures.UnknownMemberInRecordedControlDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.DoesNotContain(result.Findings, finding => finding.Code == "score_mismatch");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(3m, question.Earned!.Value);
        Assert.Equal(7m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);

        var control = Assert.Single(question.Groups, candidate => candidate.Id == "g-control");
        Assert.Equal(3m, control.DeclaredEarned!.Value);
        Assert.Equal(3m, control.ComputedEarned!.Value);
        Assert.True(control.CountsTowardQuestionTotal);

        var unknown = Assert.Single(question.Groups, candidate => candidate.Basis == "unknown");
        Assert.Equal("(marks:unknown)", unknown.Id);
        Assert.False(unknown.CountsTowardQuestionTotal);
        Assert.Equal(1m, unknown.ComputedEarned!.Value);
        Assert.Equal(2m, unknown.ComputedMaximum!.Value);
        Assert.Equal(new[] { "p2" }, unknown.ScoredPositions);

        var recordedBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(3m, recordedBasis.Earned);
        Assert.Equal(7m, recordedBasis.Maximum!.Value);
        var unknownBasis = Assert.Single(question.ByBasis, basis => basis.Basis == "unknown");
        Assert.Equal(1m, unknownBasis.Earned);
        Assert.Equal(2m, unknownBasis.Maximum!.Value);
        Assert.Equal(1, unknownBasis.Groups);
        Assert.Equal(3m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(7m, result.Reconciliation.Overall.Maximum!.Value);
    }

    [Fact]
    public void UnscoredPaperWithMarksKeepsContributionsVisibleWithoutOfficialScore()
    {
        var document = ExamRecordFixtures.UnscoredPaperWithMarksDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.Contains(result.Findings, finding => finding.Code == "estimated_score" && finding.Severity == "info");
        Assert.DoesNotContain(result.Findings, finding => finding.Severity == "error");

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.True(question.Unscored);
        Assert.Null(question.Earned);
        Assert.Null(question.Maximum);
        Assert.False(question.HasScore);
        Assert.Equal("unscored", question.OfficialBasis);
        Assert.Equal(3, question.Groups.Count);
        Assert.All(question.Groups, group => Assert.False(group.CountsTowardQuestionTotal));

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(3m, recorded.Earned);
        Assert.Equal(5m, recorded.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(1m, direct.Earned);
        Assert.Equal(2m, direct.Maximum!.Value);
        var estimated = Assert.Single(question.ByBasis, basis => basis.Basis == "estimated");
        Assert.Equal(4m, estimated.Earned);
        Assert.Equal(4m, estimated.Maximum!.Value);
        Assert.Equal(3, question.ByBasis.Count);

        Assert.Null(result.Reconciliation.Overall.Earned);
        Assert.Null(result.Reconciliation.Overall.Maximum);
        Assert.True(result.Reconciliation.Overall.Unscored);
        Assert.False(result.Reconciliation.Overall.Complete);
    }

    [Fact]
    public void OverlappingBasisGroupsKeepRecordedPrecedenceAndEveryContributionVisible()
    {
        var document = ExamRecordFixtures.OverlappingBasisGroupsDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        Assert.Empty(result.Findings);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(2m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);
        Assert.True(question.Complete);

        Assert.Equal(3, question.Groups.Count);
        Assert.True(Assert.Single(question.Groups, group => group.Id == "g-rec").CountsTowardQuestionTotal);
        Assert.False(Assert.Single(question.Groups, group => group.Id == "g-dir").CountsTowardQuestionTotal);
        Assert.False(Assert.Single(question.Groups, group => group.Id == "g-recon").CountsTowardQuestionTotal);

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(2m, recorded.Earned);
        Assert.Equal(5m, recorded.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(2m, direct.Earned);
        Assert.Equal(5m, direct.Maximum!.Value);
        var reconstructed = Assert.Single(question.ByBasis, basis => basis.Basis == "reconstructed");
        Assert.Equal(2m, reconstructed.Earned);
        Assert.Equal(5m, reconstructed.Maximum!.Value);
        Assert.Equal(2m, result.Reconciliation.Overall.Earned!.Value);
        Assert.Equal(5m, result.Reconciliation.Overall.Maximum!.Value);
    }

    [Fact]
    public void RecordedControlWithMismatchingDirectSumKeepsDeclaredTotalAndDirectContribution()
    {
        var document = ExamRecordFixtures.ControlWithMismatchingDirectSumDocument();
        var result = ExamRecordValidator.Validate(null, document);

        Assert.True(result.Accepted);
        var mismatch = Assert.Single(result.Findings, finding => finding.Code == "score_mismatch");
        Assert.Equal("warning", mismatch.Severity);
        Assert.Equal("/questions/0/scoreGroups/0", mismatch.Pointer);

        var question = Assert.Single(result.Reconciliation.Questions);
        Assert.Equal(2m, question.Earned!.Value);
        Assert.Equal(5m, question.Maximum!.Value);
        Assert.Equal("recorded", question.OfficialBasis);

        var recorded = Assert.Single(question.ByBasis, basis => basis.Basis == "recorded");
        Assert.Equal(2m, recorded.Earned);
        Assert.Equal(5m, recorded.Maximum!.Value);
        var direct = Assert.Single(question.ByBasis, basis => basis.Basis == "direct");
        Assert.Equal(4m, direct.Earned);
        Assert.Equal(7m, direct.Maximum!.Value);
        Assert.True(direct.Complete);
    }

    [Fact]
    public void SnapshotRejectsBaselineStableIdMovedToAnotherContainerKind()
    {
        var baseline = ExamRecordFixtures.Clean();
        var proposed = baseline.DeepClone().AsObject();
        var question = proposed["questions"]!.AsArray()[0]!.AsObject();
        question.Remove("stableId");
        var position = question["responsePositions"]!.AsArray()[0]!.AsObject();
        position["stableId"] = "sid-q1";

        var result = ExamRecordValidator.Validate(baseline, proposed);
        Assert.False(result.Accepted);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("retired_stable_id", finding.Code);
        Assert.Equal("error", finding.Severity);
        Assert.Equal("/questions/0/responsePositions/0/stableId", finding.Pointer);
    }

    [Fact]
    public void DeltaRejectsBaselineStableIdSuppliedOnAnotherContainerKind()
    {
        var baseline = ExamRecordFixtures.Clean();
        var change = new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "q1",
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "q1.r1",
                    ["stableId"] = "sid-q1",
                }),
            }),
        };

        var result = ExamRecordValidator.ValidateChange(baseline, change);
        Assert.False(result.Accepted);
        var finding = Assert.Single(result.Findings, candidate => candidate.Code == "unknown_stable_id");
        Assert.Equal("error", finding.Severity);
        Assert.Equal("/delta/questions/0/responsePositions/0/stableId", finding.Pointer);
    }

    [Fact]
    public void DeltaPathDoesNotEvaluateResponseContentWhileFullValidationRejectsConflict()
    {
        var baseline = ExamRecordFixtures.Clean();
        var change = new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "q1",
                ["stableId"] = "sid-q1",
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = "q1.r1",
                    ["stableId"] = "sid-q1-r1",
                    ["response"] = new JsonObject
                    {
                        ["state"] = ExamRecordFixtures.TextFact("blank_answer_line"),
                        ["verbatimText"] = ExamRecordFixtures.TextFact("42"),
                    },
                }),
            }),
        };

        var changeResult = ExamRecordValidator.ValidateChange(baseline, change);
        Assert.True(changeResult.Accepted);
        Assert.DoesNotContain(changeResult.Findings, finding => finding.Code == "response_state_conflict");

        var proposed = baseline.DeepClone().AsObject();
        var position = proposed["questions"]!.AsArray()[0]!.AsObject()["responsePositions"]!.AsArray()[0]!.AsObject();
        position["response"]!.AsObject()["state"] = ExamRecordFixtures.TextFact("blank_answer_line");
        var fullResult = ExamRecordValidator.Validate(null, proposed);
        Assert.False(fullResult.Accepted);
        Assert.Contains(fullResult.Findings, finding => finding.Code == "response_state_conflict"
            && finding.Pointer == "/questions/0/responsePositions/0/response/verbatimText");
    }

    [Fact]
    public void ComputeCoverageAndReconcileMatchValidateResults()
    {
        var document = ExamRecordFixtures.AcceptanceResidualDocument();
        var coverage = ExamRecordValidator.ComputeCoverage(document);
        var reconciliation = ExamRecordValidator.Reconcile(document);
        var result = ExamRecordValidator.Validate(null, document);
        Assert.Equal(JsonSerializer.Serialize(result.Coverage), JsonSerializer.Serialize(coverage));
        Assert.Equal(JsonSerializer.Serialize(result.Reconciliation), JsonSerializer.Serialize(reconciliation));
    }
}
