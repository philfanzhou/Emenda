using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using Emenda.Host.Services.Records;
using ExamRecordJson = Emenda.Host.Services.Records.ExamRecordJson;
using Fx = Emenda.Service.Tests.ExamRecordMatcherFixtures;

namespace Emenda.Service.Tests;

public sealed class ExamRecordScoringTests
{
    private static ExamRecordMergeResult Plan(JsonObject delta, JsonObject? prior = null) => ExamRecordMerge.Apply(
        new ExamRecordScope
        {
            ActivityId = Fx.Activity, BaseRevision = prior == null ? 0 : 1, BaseBody = prior ?? new(),
            CurrentPages = Fx.CurrentPages()
        }, ExamRecordActor.Agent("reader"), delta, DateTimeOffset.UnixEpoch);

    private static ExamRecordMergeResult Accepted(JsonObject delta, JsonObject? prior = null)
    {
        var result = Plan(delta, prior);
        Assert.True(result.Accepted, JsonSerializer.Serialize(result.Findings));
        return result;
    }

    [Fact]
    public void ReplacingUnitRecomputesGeneratedGroupsWithoutMutatingEarlierSnapshot()
    {
        var target = new { question = "q", checks = new[] { "a" } };
        var prior = Accepted(Rules(target), Baseline()).Snapshot!;
        var change = Rules(target);
        change["refreshRules"] = new JsonArray("two");
        change["scoringRules"]![0]!["each"] = 1;
        Assert.False(Plan(change, prior).Accepted);
        change["scoringRules"]![0]!["instruction"] = "每空1分";
        var updated = Accepted(change, prior).Snapshot!;
        Assert.Equal(1m, ExamRecordJson.FactNumber(Assert.Single(Groups(updated))!["earned"]));
        Assert.Equal(2m, ExamRecordJson.FactNumber(Assert.Single(Groups(prior))!["earned"]));
    }

    [Fact]
    public void MarkedSubtotalControlsResidualAndOutlawsDoubleAssignment()
    {
        var prior = Baseline();
        var marks = new Dictionary<(string, string), ScoreSource>
        {
            [(Fx.P1, "subtotal")] = new("subtotal", "page", "本页 4/6", 4, 6, .2m, .2m),
            [(Fx.P1, "zero")] = new("zero", "award", "0/2", 0, 2, .2m, .2m)
        };
        var delta = Rules(new { question = "q", positions = new[] { "a", "b" } });
        delta["scoreSources"] = JsonNode.Parse("""
            [{"evidence":"header","markId":"subtotal","positions":["a","b","c"]},
             {"evidence":"header","markId":"zero","positions":["c"]}]
            """);
        var c = Question(prior)["responsePositions"]!.AsArray().Single(p => ExamRecordJson.Str(p!["ref"]) == "c")!;
        c["originalMarking"] = new JsonArray(new JsonObject
        {
            ["id"] = "zero", ["basis"] = Fx.Fact("direct", "header"),
            ["value"] = Fx.Fact(0, "header"), ["maximum"] = Fx.Fact(2, "header")
        });
        ExamRecordMergeResult Run() => ExamRecordMerge.Apply(new ExamRecordScope
        {
            ActivityId = Fx.Activity, BaseRevision = 1, BaseBody = prior, CurrentPages = Fx.CurrentPages()
        }, ExamRecordActor.Agent("reader"), delta, DateTimeOffset.UnixEpoch, new() { Marks = marks });
        var valid = Run();
        Assert.True(valid.Accepted, JsonSerializer.Serialize(valid.Findings));
        Assert.Equal(2, Groups(valid.Snapshot!).Count);
        delta["scoringRules"]![0]!["targets"]![0]!["earned"] = 3;
        Assert.Contains("control_total_conflict", JsonSerializer.Serialize(Run().Findings));
        delta["scoreSources"]!.AsArray().Add(JsonNode.Parse("""
            {"evidence":"header","markId":"zero","positions":["b"]}
            """));
        Assert.Contains("mark_already_assigned", JsonSerializer.Serialize(Run().Findings));
    }

    [Fact]
    public void ParseWholeAnnotationsAndRequireExplicitUnit()
    {
        Assert.True(UnitInstruction.Matches("每个小题 3 分", 3));
        Assert.True(UnitInstruction.Matches("每 个 空 2 分", 2));
        var scope = Rules(new { question = "q", checks = new[] { "a" } });
        scope["scoringRules"]![0]!["instruction"] = "每个小题 2 分";
        Assert.Contains("question_unit_cannot_price_blanks", JsonSerializer.Serialize(Plan(scope, Baseline()).Findings));
        var marks = new[] { "½/1", "本页 8/12", "暂评 8/12", "D 占 4/5", "5.28×12/44" }
            .Select((text, i) => new { id = i.ToString(), type = "text", text, x = .1, y = .5 });
        var sources = ScoreSource.Read(JsonSerializer.SerializeToElement(new { marks })).ToArray();
        Assert.Equal(new[] { "award", "page", "estimate" }, sources.Select(o => o.Kind));
        Assert.Equal(.5m, sources[0].Earned);
        var delta = Rules(new { question = "q", checks = new[] { "a" } });
        delta["scoringRules"]![0]!["instruction"] = "本题共6分";
        Assert.False(Plan(delta, Baseline()).Accepted);
    }

    private static object Read(object value, string page = "header") =>
        new { origin = "transcription", value, evidence = new[] { page } };

    private static JsonObject Baseline()
    {
        static object Position(string id, string page) => new
        {
            @ref = id, printedLabel = Read(id, page), response = new { state = Read("answered", page) }
        };
        return Accepted(JsonSerializer.SerializeToNode(new
        {
            evidence = new[] { Fx.CoarseEvidence("header", Fx.P1, new(.1, .1, .4, .4), Fx.DigestP1), Fx.PageEvidence("next", Fx.P2, Fx.DigestP2) },
            questions = new object[]
            {
                new { @ref = "q", printedNumber = Read("1"), paperSection = Read("A"),
                    responsePositions = new[] { Position("a", "header"), Position("b", "header"), Position("c", "header") } },
                new { @ref = "r", printedNumber = Read("2", "next"), paperSection = Read("A", "next"),
                    subparts = new[] { new { @ref = "s", printedPath = Read("(i)", "next"),
                        responsePositions = new[] { Position("d", "next"), Position("e", "next") } } } }
            }
        })!.AsObject()).Snapshot!;
    }

    private static JsonObject Rules(params object[] targets) => JsonSerializer.SerializeToNode(new
    {
        scoringRules = new[] { new { id = "two", each = 2, instruction = "2 points each", evidence = new[] { "header" }, targets } }
    })!.AsObject();

    private static JsonObject Question(JsonObject body, string id = "q") =>
        body["questions"]!.AsArray().OfType<JsonObject>().Single(q => ExamRecordJson.Str(q["ref"]) == id);
    private static JsonArray Groups(JsonObject body, int index = 0) => Question(body, index == 0 ? "q" : "r")["scoreGroups"]!.AsArray();

    [Fact]
    public void OneHeadingSpansPagesAndReplaysWithoutReplacingTheEarlierTarget()
    {
        var baseline = Baseline();
        var first = Rules(new { question = "q", checks = new[] { "a" }, earned = 5, maximum = 6 });
        var original = first.DeepClone();
        var result = Accepted(first, baseline);
        Assert.True(JsonNode.DeepEquals(original, first));
        Assert.Equal(5m, result.Validation!.Reconciliation.Overall.Earned);
        var groups = Groups(result.Snapshot!);
        Assert.Equal(2, groups.Count);
        var shared = groups.Single(g => g!["members"]!.AsArray().Count == 2)!;
        Assert.Equal(3m, ExamRecordJson.FactNumber(shared["earned"]));
        Assert.Equal("reconstructed", ExamRecordJson.FactBasis(shared["basis"]));
        var second = Rules(new { question = "r", subpart = "s", earned = 4, evidence = new[] { "next" } });
        var later = Accepted(second, result.Snapshot);
        Assert.Equal(9m, later.Validation!.Reconciliation.Overall.Earned);
        Assert.Equal(2, Groups(later.Snapshot!, 1).Count);
        Assert.Equal(2, Groups(later.Snapshot!, 1)[0]!["earned"]!["evidence"]!.AsArray().Count);
        Assert.Equal(2, later.Snapshot!["extensions"]!["emenda.scoring-rules"]![0]!["targets"]!.AsArray().Count);
        Assert.True(JsonNode.DeepEquals(groups, Groups(later.Snapshot!)));
        Assert.False(Accepted(second, later.Snapshot).Changed);
    }

    [Fact]
    public void ExistingDirectZeroIsDeductedOnceAndOnlyTheUniqueRemainderIsAllocated()
    {
        var baseline = Baseline();
        var delta = Rules(new { question = "q", earned = 4 });
        delta["questions"] = JsonSerializer.SerializeToNode(new[]
        {
            new { @ref = "q", stableId = Question(baseline)["stableId"], responsePositions = new[]
            {
                new { @ref = "a", stableId = Question(baseline)["responsePositions"]!.AsArray()
                    .Single(p => ExamRecordJson.Str(p!["ref"]) == "a")!["stableId"], originalMarking = new[]
                    { new { id = "zero", value = Read(0), maximum = Read(2), basis = Read("direct") } } }
            } }
        });
        var result = Accepted(delta, baseline);
        Assert.Equal(2, Groups(result.Snapshot!).Count);
        Assert.All(Groups(result.Snapshot!), g => Assert.DoesNotContain("a", g!["members"]!.AsArray().Select(ExamRecordJson.Str)));
        var q = result.Validation!.Reconciliation.Questions.Single(x => x.Ref == "q");
        Assert.Equal(4m, q.Earned);
        Assert.Equal(6m, q.Maximum);
        Assert.Contains(q.ByBasis, x => x.Basis == "direct" && x.Earned == 0);
        Assert.Contains(q.ByBasis, x => x.Basis == "reconstructed" && x.Earned == 4);
    }

    [Fact]
    public void NoUnitLeavesCheckUnpricedAndPreservesSharedCredit()
    {
        var delta = Rules(new { question = "q", checks = new[] { "a" } },
            new { question = "r", earned = 2, maximum = 2 });
        delta["scoringRules"]![0]!.AsObject().Remove("each");
        var result = Accepted(delta, Baseline());
        Assert.Null(result.Validation!.Reconciliation.Questions.Single(x => x.Ref == "q").Earned);
        Assert.Null(Question(result.Snapshot!)["scoreGroups"]);
        var shared = Assert.Single(Groups(result.Snapshot!, 1));
        Assert.Equal(2, shared!["members"]!.AsArray().Count);
        Assert.Equal("direct", ExamRecordJson.FactBasis(shared["basis"]));
    }

    [Fact]
    public void UnscoredAndEstimatedNeverBecomeOfficialCredit()
    {
        var estimated = Rules(new { question = "q", basis = "estimated", positions = new[] { "b" }, earned = 1 });
        var baseline = Baseline();
        var result = Accepted(estimated, baseline);
        Assert.Null(result.Validation!.Reconciliation.Overall.Earned);
        Assert.Contains(result.Validation.Reconciliation.Questions.Single(x => x.Ref == "q").ByBasis, x => x.Basis == "estimated");
        baseline["source"]!["recordContext"]!["scoreStatus"] = Fx.Fact("unscored", "header");
        var unscored = Accepted(Rules(new { question = "q", checks = new[] { "b" } }), baseline);
        Assert.True(unscored.Validation!.Reconciliation.Overall.Unscored);
        Assert.Null(unscored.Validation.Reconciliation.Overall.Earned);
    }

    [Fact]
    public void EstimateOnTheSamePositionDoesNotConsumeTheOriginalMark()
    {
        var baseline = Baseline();
        var position = Question(baseline)["responsePositions"]!.AsArray().Single(p => ExamRecordJson.Str(p!["ref"]) == "a")!;
        position["originalMarking"] = new JsonArray(new JsonObject
        {
            ["id"] = "old", ["basis"] = Fx.Fact("direct", "header"), ["value"] = Fx.Fact(0, "header"),
            ["maximum"] = Fx.Fact(2, "header")
        });
        var estimate = Rules(new { question = "q", basis = "estimated", positions = new[] { "a" }, earned = 2 });
        var result = Accepted(estimate, baseline);
        var q = result.Validation!.Reconciliation.Questions.Single(x => x.Ref == "q");
        Assert.Equal(0m, q.Earned);
        Assert.Equal(2m, q.Maximum);
        Assert.Contains(q.ByBasis, x => x.Basis == "estimated" && x.Earned == 2);
        Assert.Equal("review", Groups(result.Snapshot!)[0]!["earned"]!["origin"]!.ToString());
        Assert.Equal("unverified", Groups(result.Snapshot!)[0]!["earned"]!["status"]!.ToString());
    }

    [Fact]
    public void OldControlAndItsDirectMarkAreAlreadyAccountedFor()
    {
        var baseline = Baseline();
        var question = Question(baseline);
        var position = question["responsePositions"]!.AsArray().Single(p => ExamRecordJson.Str(p!["ref"]) == "a")!;
        position["originalMarking"] = new JsonArray(new JsonObject
        {
            ["id"] = "old", ["basis"] = Fx.Fact("direct", "header"), ["value"] = Fx.Fact(1, "header"),
            ["maximum"] = Fx.Fact(2, "header")
        });
        question["scoreGroups"] = new JsonArray(new JsonObject
        {
            ["id"] = "control", ["stableId"] = "control-id", ["basis"] = Fx.Fact("recorded", "header"),
            ["earned"] = Fx.Fact(5, "header"), ["maximum"] = Fx.Fact(6, "header"),
            ["members"] = new JsonArray("a", "b", "c")
        });
        var result = Accepted(Rules(new { question = "q", earned = 5 }), baseline);
        Assert.Single(Groups(result.Snapshot!));
        var q = result.Validation!.Reconciliation.Questions.Single(x => x.Ref == "q");
        Assert.Equal(5m, q.Earned);
        Assert.Equal(6m, q.Maximum);
        Assert.Single(q.Groups, g => g.CountsTowardQuestionTotal);
        Assert.Contains(q.Groups, g => g.DerivedFromControlTotal && g.DeclaredEarned == 4);
        Assert.False(Plan(Rules(new { question = "q", earned = 4 }), baseline).Accepted);
    }

    [Fact]
    public void UnknownAndPartialPriorClaimsCannotBeOverwrittenOrRepriced()
    {
        var prior = Accepted(Rules(new { question = "q", positions = new[] { "b" } }), Baseline()).Snapshot!;
        var newer = Rules(new { question = "q", checks = new[] { "b" } });
        newer["scoringRules"]![0]!["id"] = "other";
        newer["scoringRules"]![0]!["each"] = 1;
        Assert.False(Plan(newer, prior).Accepted);
        var shared = Accepted(Rules(new { question = "q", earned = 3 }), prior);
        Assert.False(Plan(Rules(new { question = "q", positions = new[] { "a" }, earned = 1 }), shared.Snapshot).Accepted);
        Assert.Single(Groups(shared.Snapshot!));
    }

    [Fact]
    public void BadScopesContradictionsAndOverlappingRulesAreAtomic()
    {
        var prior = Baseline();
        var baseline = prior.DeepClone();
        foreach (var invalid in new[]
        {
            Rules(new { question = "q", checks = new[] { "a" }, earned = 1 }),
            Rules(new { question = "q", checks = new[] { "d" } }),
            Rules(new { question = "r", subpart = "s", positions = new[] { "b" } }),
            Rules(new { question = "q", maximum = 7 }),
            Rules(new { question = "q", earned = 1, evidence = new[] { "missing" } }),
            Rules(new { question = "q" }, new { question = "q", positions = new[] { "a" } })
        })
        {
            var result = Plan(invalid, prior);
            Assert.False(result.Accepted);
            Assert.Null(result.Snapshot);
            Assert.Contains(result.Findings, x => x.Pointer.StartsWith("/delta/scoringRules/", StringComparison.Ordinal));
            Assert.True(JsonNode.DeepEquals(prior, baseline));
        }
    }
}
