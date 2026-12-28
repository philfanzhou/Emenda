using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using Emenda.Host.Services.Records;
using Fx = Emenda.Service.Tests.ExamRecordMatcherFixtures;

namespace Emenda.Service.Tests;

public class ExamRecordMergeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-28T10:11:12Z");
    private static readonly ExamRecordActor Agent = ExamRecordActor.Agent("blind-a");
    private static readonly ExamRecordActor Teacher = ExamRecordActor.Teacher("human-ref");
    private const string AnswerPath = "/questions/0/responsePositions/0/response/finalAnswer";

    private static ExamRecordScope Scope(JsonObject? body = null) => new()
    {
        ActivityId = Fx.Activity, BaseRevision = body == null ? 0 : 1, BaseBody = body ?? new(),
        CurrentPages = Fx.CurrentPages()
    };

    private static JsonObject Read(object value, string evidence = "pg", string origin = "transcription") => new()
    {
        ["origin"] = origin, ["value"] = JsonSerializer.SerializeToNode(value), ["evidence"] = new JsonArray(evidence)
    };

    private static JsonObject Delta(string? value = "I₂−I₁ = 2 Ω", string question = "q", string position = "p")
    {
        var response = new JsonObject { ["state"] = Read(value == null ? "blank_answer_line" : "answered") };
        if (value != null) response["finalAnswer"] = Read(value);
        return new JsonObject
        {
            ["evidence"] = new JsonArray(Fx.PageEvidence("pg", Fx.P1, Fx.DigestP1)),
            ["questions"] = new JsonArray(new JsonObject
            {
                ["ref"] = question, ["paperSection"] = Read("A"), ["printedNumber"] = Read("5"),
                ["responsePositions"] = new JsonArray(new JsonObject
                {
                    ["ref"] = position, ["printedLabel"] = Read("5(a)"), ["response"] = response
                })
            })
        };
    }

    private static JsonObject Question(JsonObject body) => body["questions"]![0]!.AsObject();
    private static JsonObject Pos(JsonObject body) => Question(body)["responsePositions"]![0]!.AsObject();
    private static JsonObject Answer(JsonObject body) => Pos(body)["response"]!["finalAnswer"]!.AsObject();
    private static JsonObject Save(JsonObject delta, JsonObject? body = null, ExamRecordActor? actor = null)
    {
        var result = ExamRecordMerge.Apply(Scope(body), actor ?? Agent, delta, Now);
        Assert.True(result.Accepted, JsonSerializer.Serialize(result.Findings));
        return result.Snapshot!;
    }

    [Fact]
    public void ReorderedReplayIsPureAndDoesNotRefreshProvenanceOrUnknownExtensions()
    {
        var input = Delta();
        var untouched = input.DeepClone();
        var body = Save(input);
        Assert.True(JsonNode.DeepEquals(input, untouched));
        Assert.Equal("I₂−I₁ = 2 Ω", Answer(body)["value"]!.GetValue<string>());
        body["extensions"] = new JsonObject { ["demo.future"] = new JsonObject { ["new"] = true } };
        var prior = body.DeepClone();
        var proposal = Delta(question: "another", position: "changed");
        var result = ExamRecordMerge.Apply(Scope(body), ExamRecordActor.Agent("blind-b"), proposal, Now.AddDays(1));
        Assert.True(result.Accepted, JsonSerializer.Serialize(result.Findings));
        Assert.False(result.Changed);
        Assert.True(JsonNode.DeepEquals(result.Snapshot, prior));
        Assert.True(JsonNode.DeepEquals(body, prior));
        Assert.Equal("q", Question(result.NormalizedChanges!)["ref"]!.GetValue<string>());
        Assert.False(Answer(result.NormalizedChanges!).ContainsKey("status"));
        Assert.Equal("blind-a", Answer(result.Snapshot!)["recordedBy"]!["ref"]!.GetValue<string>());
    }

    [Fact]
    public void DifferentReadingsStayPendingAndNoVoteMeansConfirmation()
    {
        var initial = Save(Delta("B"));
        var next = Save(Delta("D"), initial, ExamRecordActor.Agent("second"));
        Assert.Equal("B", Answer(initial)["value"]!.GetValue<string>());
        Assert.Equal("pending", Answer(next)["status"]!.GetValue<string>());
        Assert.Equal("competing_readings", Pos(next)["response"]!["uncertainty"]!["value"]!.GetValue<string>());
        var replay = ExamRecordMerge.Apply(Scope(next), Agent, Delta("D"), Now);
        Assert.False(replay.Changed);
        Assert.Equal("pending", Answer(replay.Snapshot!)["status"]!.GetValue<string>());
    }

    [Fact]
    public void ConfirmOnlyTheSpecifiedFieldThenRequireFreshCorrectionAndExactTarget()
    {
        var baseBody = Save(Delta("B"));
        var confirmation = Delta("B");
        Question(confirmation)["referenceAnswer"] = Read("C", origin: "human_confirmation");
        var confirmed = Save(confirmation, baseBody, Teacher);
        Assert.Equal("unverified", Answer(confirmed)["status"]!.GetValue<string>());
        Assert.Equal("verified", Question(confirmed)["referenceAnswer"]!["status"]!.GetValue<string>());
        var correction = Delta("D");
        correction["evidence"]!.AsArray().Add(Fx.CoarseEvidence("fresh", Fx.P1, Fx.RegionA5, Fx.DigestP1));
        var fact = Read("D", "fresh", "correction");
        fact["supersedes"] = new JsonObject { ["path"] = AnswerPath, ["evidence"] = new JsonArray("fresh") };
        Pos(correction)["response"]!["finalAnswer"] = fact;
        var revised = Save(correction, confirmed, Teacher);
        Assert.Equal("B", Answer(revised)["supersedes"]!["previousValue"]!.GetValue<string>());
        Assert.Equal("human-ref", Answer(revised)["recordedBy"]!["ref"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(Question(confirmed)["referenceAnswer"], Question(revised)["referenceAnswer"]));
        var third = Save(Delta("B"), revised);
        Assert.True(JsonNode.DeepEquals(Answer(revised), Answer(third)));
        Assert.Single(Pos(third)["observations"]!.AsArray());
        var proposed = Save(correction, confirmed, Agent);
        Assert.Equal("unverified", Answer(proposed)["status"]!.GetValue<string>());
        Assert.Equal("blind-a", Answer(proposed)["recordedBy"]!["ref"]!.GetValue<string>());
        var verified = Save(Delta("B"), confirmed);
        var confirmAnswer = Delta("B");
        Answer(confirmAnswer)["origin"] = "human_confirmation";
        verified = Save(confirmAnswer, verified, Teacher);
        Assert.False(ExamRecordMerge.Apply(Scope(verified), Agent, correction, Now).Accepted);
        fact["supersedes"]!["path"] = AnswerPath.Replace("finalAnswer", "state");
        Assert.False(ExamRecordMerge.Apply(Scope(confirmed), Teacher, correction, Now).Accepted);
        fact["supersedes"]!["path"] = AnswerPath;
        fact["supersedes"]!["evidence"] = new JsonArray("pg");
        Assert.False(ExamRecordMerge.Apply(Scope(confirmed), Teacher, correction, Now).Accepted);
    }

    [Fact]
    public void EmptyLineAndCreditRemainIndependentFromAReview()
    {
        var delta = Delta(null);
        Pos(delta)["originalMarking"] = new JsonArray(new JsonObject
        {
            ["id"] = "mark-1", ["value"] = Read(1), ["maximum"] = Read(1), ["basis"] = Read("recorded")
        });
        var body = Save(delta, Save(Delta(null)));
        var addition = Delta(null);
        Pos(addition)["observations"] = new JsonArray(new JsonObject { ["id"] = "review-1", ["text"] = Read("check credit", origin: "review") });
        var after = Save(addition, body);
        Assert.True(JsonNode.DeepEquals(Pos(after)["originalMarking"], Pos(body)["originalMarking"]));
        Assert.Equal("blank_answer_line", Pos(after)["response"]!["state"]!["value"]!.GetValue<string>());
        Assert.False(Pos(after)["response"]!.AsObject().ContainsKey("finalAnswer"));
    }

    [Fact]
    public void SourcesDriftSeparatelyAndRejectWithoutDiscardingEvidence()
    {
        var body = Save(Delta());
        var request = Delta("change");
        var original = body.DeepClone();
        var result = ExamRecordMerge.Apply(Scope(body), Agent, request, Now,
            expected: new("p", "a", "g", "x"), current: new("q", "b", "h", "y"));
        Assert.False(result.Accepted);
        Assert.Null(result.Snapshot);
        Assert.Equal(new[] { "pages", "annotations", "grade", "extraction" },
            result.Findings.Select(f => f.Details!["refresh"]));
        Assert.True(JsonNode.DeepEquals(original, body));
        request["evidence"]![0]!["sourceVersion"] = "wrong";
        Assert.False(ExamRecordMerge.Apply(Scope(body), Agent, request, Now).Accepted);
        Assert.False(ExamRecordMerge.Apply(Scope(body), Agent, body, Now).Accepted);
        body["formatVersion"] = 2;
        Assert.False(ExamRecordMerge.Apply(Scope(body), Agent, Delta(), Now).Accepted);
    }

    [Fact]
    public void IndependentPartialAndWholeCapturesConvergeAndKeepOriginalReferences()
    {
        var whole = Delta();
        Question(whole)["statement"] = Read("Measure resistance");
        var selected = Delta();
        Pos(selected)["response"]!["process"] = Read("R = V / I");
        var forward = Save(whole, Save(selected));
        var reverse = Save(selected, Save(whole));
        foreach (var doc in new[] { forward, reverse })
        {
            Assert.Single(doc["questions"]!.AsArray());
            Assert.Single(Question(doc)["responsePositions"]!.AsArray());
            Assert.Equal("Measure resistance", Question(doc)["statement"]!["value"]!.GetValue<string>());
            Assert.Equal("R = V / I", Pos(doc)["response"]!["process"]!["value"]!.GetValue<string>());
            Assert.False(ExamRecordMerge.Apply(Scope(doc), Agent, whole, Now).Changed);
        }
        Assert.True(JsonNode.DeepEquals(forward["coverage"], reverse["coverage"]));
        Assert.True(JsonNode.DeepEquals(Pos(forward)["response"], Pos(reverse)["response"]));
    }

    [Fact]
    public void OnlyTrustedContextCanBindWorkConditions()
    {
        var input = Delta();
        input["recordContext"] = new JsonObject { ["help"] = Read("hint", origin: "human_confirmation") };
        Assert.False(ExamRecordMerge.Apply(Scope(), Agent, input, Now).Accepted);
        var body = Save(input, actor: Teacher);
        Assert.Equal("verified", body["source"]!["recordContext"]!["help"]!["status"]!.GetValue<string>());
        Assert.Null(body["source"]!["recordContext"]!["attemptCount"]);
        var after = Save(Delta(), body);
        Assert.True(JsonNode.DeepEquals(after, body));
    }

    [Fact]
    public void ConfirmOnePendingReadingWithoutReopeningRelatedFacts()
    {
        var pending = Save(Delta("D"), Save(Delta("B")));
        var confirm = Delta("D");
        Answer(confirm)["origin"] = "human_confirmation";
        var result = Save(confirm, pending, Teacher);
        Assert.Equal("verified", Answer(result)["status"]!.GetValue<string>());
        Assert.Equal("unverified", Pos(result)["response"]!["state"]!["status"]!.GetValue<string>());
        Assert.NotEqual("competing_readings", Pos(result)["response"]!["uncertainty"]?["value"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewCapturePreservesOldCitationsButCannotReuseAStaleId(bool removed)
    {
        var body = Save(Delta());
        var original = body.DeepClone();
        var pages = removed ? Fx.CurrentPages().Skip(1).ToArray() :
            Fx.CurrentPages().Select(p => p with { SourceVersion = "v2" }).ToArray();
        var scope = Scope(body) with { CurrentPages = pages };
        var current = pages.First();
        var context = new ExamRecordValidationContext
        {
            AuthorizedPages = pages.ToDictionary(p => Guid.Parse(p.PageId),
                p => new ExamRecordAuthorizedPage(p.SourceVersion, p.Digest))
        };
        var input = new JsonObject
        {
            ["evidence"] = new JsonArray(Fx.PageEvidence("now", current.PageId, current.Digest, current.SourceVersion!)),
            ["questions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "next", ["printedNumber"] = Read("9", "now"), ["paperSection"] = Read("A", "now")
            })
        };
        var result = ExamRecordMerge.Apply(scope, Agent, input, Now, context);
        Assert.True(result.Accepted, JsonSerializer.Serialize(result.Findings));
        Assert.True(JsonNode.DeepEquals(original, body));
        Assert.True(JsonNode.DeepEquals(body["source"]!["evidence"]![0], result.Snapshot!["source"]!["evidence"]![0]));
        Assert.Equal(pages.Length, result.Snapshot!["pages"]!.AsArray().Count);
        Assert.Equal(1, result.Validation!.Coverage.Pages.Covered);
        var reuse = Delta();
        reuse.Remove("evidence");
        var denied = ExamRecordMerge.Apply(scope, Agent, reuse, Now, context);
        Assert.False(denied.Accepted);
        Assert.Contains(denied.Findings, f => f.Code == "stale_evidence");
    }

    [Theory]
    [InlineData("recordContext")]
    [InlineData("questions")]
    [InlineData("evidence")]
    public void RejectMalformedCollectionsWithoutMutation(string key)
    {
        var input = Delta();
        input[key] = "not a collection";
        var result = ExamRecordMerge.Apply(Scope(), Agent, input, Now);
        Assert.False(result.Accepted);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public void ReplayedMarksAndSharedScoreGroupsAreCountedOnce()
    {
        var input = Delta();
        var other = Pos(input).DeepClone().AsObject();
        other["ref"] = "other";
        other["printedLabel"] = Read("5(b)");
        Question(input)["responsePositions"]!.AsArray().Add(other);
        var withoutScore = Save(input);
        Question(input)["scoreGroups"] = new JsonArray(new JsonObject
        {
            ["id"] = "group", ["members"] = new JsonArray("p", "other"),
            ["earned"] = Read(6), ["maximum"] = Read(6), ["basis"] = Read("recorded")
        });
        var graded = Save(input, withoutScore);
        Question(input)["scoreGroups"]![0]!["members"] = new JsonArray("other", "p");
        var result = ExamRecordMerge.Apply(Scope(graded), Agent, input, Now);
        Assert.True(result.Accepted, JsonSerializer.Serialize(result.Findings));
        Assert.False(result.Changed);
        Assert.Single(Question(result.Snapshot!)["scoreGroups"]!.AsArray());
        Assert.Equal(2, result.Validation!.Coverage.AnswerAreas.Total);
    }

    [Theory]
    [InlineData("recordedBy", "teacher")]
    [InlineData("status", "verified")]
    [InlineData("origin", "human_confirmation")]
    [InlineData("origin", "original_evidence")]
    public void RefusesAgentAuthorityClaims(string key, string value)
    {
        var delta = Delta();
        Answer(delta)[key] = value;
        Assert.False(ExamRecordMerge.Apply(Scope(), Agent, delta, Now).Accepted);
    }
}
