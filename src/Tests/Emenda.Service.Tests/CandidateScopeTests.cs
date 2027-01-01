using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Records;

namespace Emenda.Service.Tests;

public sealed class CandidateScopeTests
{
    private readonly Guid page = Guid.NewGuid();
    private readonly Guid secondPage = Guid.NewGuid();
    private readonly JsonObject document;
    private readonly ExtractionService.ExamCandidate candidate;
    private readonly ExamRecordBaseline.Page[] pages;

    public CandidateScopeTests()
    {
        pages = [new(page, 1, "current", "digest"), new(secondPage, 2, "current", "second")];
        candidate = ExamCandidatesTests.Candidate([page, secondPage]) with
        {
            StudentAnswer = "A", Regions = [new(page, 0, 0, 1, .65)]
        };
        object Area(string id, double y) => new
        {
            id, pageId = page, sourceVersion = "current", sourceDigest = "digest",
            locator = new { kind = "coarse_region", region = new { x = .1, y, width = .3, height = .08 } }
        };
        static object Fact(string value, string id) => new { value, status = "unverified", evidence = new[] { id } };
        static object Position(string stableId, string id) => new
        {
            stableId, response = new { finalAnswer = Fact("A", id), state = Fact("answered", id) }
        };
        document = JsonSerializer.SerializeToNode(new
        {
            source = new { evidence = new object[]
            {
                Area("prompt", .01), Area("a", .15), Area("b", .3), Area("c", .45), Area("other", .8),
                new { id = "page", pageId = page, sourceVersion = "current", sourceDigest = "digest",
                    locator = new { kind = "page" } },
                new { id = "foreign", pageId = secondPage, sourceVersion = "current", sourceDigest = "second",
                    locator = new { kind = "coarse_region", region = new { x = .1, y = .1, width = .3, height = .1 } } }
            } },
            questions = new object[]
            {
                new { stableId = "q", statement = Fact("Q", "prompt"), responsePositions = new[] { Position("p1", "a") },
                    subparts = new[] { new { stableId = "s", responsePositions = new[] { Position("p2", "b"), Position("p3", "c") } } } },
                new { stableId = "q2", responsePositions = new[] { Position("p4", "other") } }
            }
        })!.AsObject();
    }

    [Fact]
    public void IdentityIsIndependentOfLegibilityLossAndUnfinishedWork()
    {
        First["ref"] = "r";
        First["response"]!["state"]!["value"] = "unreadable";
        First["response"]!.AsObject().Remove("finalAnswer");
        document["questions"]![0]!["scoreGroups"] = JsonNode.Parse("""
            [{"members":["r"],"earned":{"value":0},"maximum":{"value":2},"basis":{"value":"direct"}}]
            """);
        var member = Resolve([new { stableId = "p1" }])!.Scope!["positions"]![0]!;
        Assert.Equal("linked", member["state"]!.ToString());
        Assert.Equal("focus", member["role"]!.ToString());
        Assert.Equal("unknown", member["transcription"]!.ToString());
        Assert.Null(Resolve([Position("p1", "undetermined")]));
        First["response"]!["state"]!["value"] = "blank_answer_line";
        document["questions"]![0]!["scoreGroups"]![0]!["earned"]!["value"] = 2;
        Assert.Equal("undetermined", Resolve([new { stableId = "p1" }])!.Scope!["positions"]![0]!["role"]!.ToString());
        document["extensions"] = JsonNode.Parse("""
            {"emenda.locations":{"q":{"material":["foreign"]}}}
            """);
        var extra = new Emenda.Service.Intake.ExtractionRegion(secondPage, 0, 0, 1, .5);
        Assert.NotNull(Resolve([], candidate with { Regions = [.. candidate.Regions, extra] }));
        Assert.False(Resolve([], candidate with { Regions = [extra] })!.HasUniqueEvidence);
    }

    [Fact]
    public void SharedLabelAndDetachedNotesAreNotAnswerAnchors()
    {
        document["extensions"] = JsonNode.Parse("""
            {"emenda.locations":{"q":{"sharedArea":["page"]},"p1":{"marker":["a"]}}}
            """);
        First["response"]!["state"]!["value"] = "no_final_answer";
        First["response"]!["process"] = First["response"]!["finalAnswer"]!.DeepClone();
        First["response"]!["process"]!["value"] = "（2）";
        First["response"]!.AsObject().Remove("finalAnswer");
        string State() => Resolve([new { stableId = "p1" }])!.Scope!["positions"]![0]!["state"]!.ToString();
        Assert.Equal("pending", State());
        var locations = document["extensions"]!["emenda.locations"]!;
        locations["p1"] = JsonNode.Parse("""{"working":["a"]}""");
        Assert.Equal("pending", State());
        First["response"]!["process"]!["value"] = "仅见手写（2），未见后续算式或结论";
        Assert.Equal("pending", State());
        First["response"]!["process"]!["value"] = "6 / 2";
        locations["p1"] = JsonNode.Parse("""{"scratch":["a"]}""");
        Assert.Equal("linked", State());
        locations["p1"] = JsonNode.Parse("""{"marginNote":["a"]}""");
        Assert.Equal("pending", State());
    }

    [Fact]
    public void OffLineWritingRequiresAnExplicitDisposition()
    {
        document["extensions"] = JsonNode.Parse("""
            {"emenda.locations":{"p1":{"answerArea":["other"],"response":["a"]}}}
            """);
        string State() => Resolve([new { stableId = "p1" }])!.Scope!["positions"]![0]!["state"]!.ToString();
        Assert.Equal("pending", State());
        First["response"]!["state"]!["value"] = "answer_outside_box";
        Assert.Equal("linked", State());
    }

    [Fact]
    public void InsertionsSupplementTheBodyButCannotReplaceIt()
    {
        document["extensions"] = JsonNode.Parse("""
            {"emenda.locations":{"p1":{"response":["a"],"insertion":["other"]}}}
            """);
        First["response"]!["finalAnswer"]!["evidence"] = new JsonArray("page");
        string State() => Resolve([new { stableId = "p1" }])!.Scope!["positions"]![0]!["state"]!.ToString();
        Assert.Equal("linked", State());
        var bindings = document["extensions"]!["emenda.locations"]!.AsObject();
        bindings["p2"] = JsonNode.Parse("""{"insertion":["other"]}""");
        Assert.Equal("pending", State());
        bindings.Remove("p2");
        bindings["p1"]!.AsObject().Remove("response");
        Assert.Equal("pending", State());
    }

    private JsonObject First => document["questions"]![0]!["responsePositions"]![0]!.AsObject();

    private static object Position(string stableId, string role = "error") => new { stableId, role };

    private ExamCandidateAssociation? Resolve(object[] positions, ExtractionService.ExamCandidate? input = null,
        Guid? item = null) => ExamCandidateAssociation.ResolveScope(document, JsonSerializer.SerializeToElement(new
        {
            questionStableId = "q", revision = 2, positions
        }), 2, pages, input ?? candidate, item);

    [Fact]
    public void WholeQuestionDoesNotSelectEverySibling()
    {
        var scope = Resolve([])!.Scope!;
        Assert.Equal("question", scope["scope"]!.ToString());
        Assert.Empty(scope["positions"]!.AsArray());
        Assert.Null(Resolve([], candidate with { Regions = [new(page, 0, 0, 1, 1)] }));
        Assert.Null(Resolve([], candidate with { Regions = [new(page, 0, .8, 1, .99)] }));
        Assert.Null(Resolve([Position("p1")], candidate with { Regions = [new(page, 0, .3, 1, .4)] }));
        Assert.Null(Resolve([Position("p1")], candidate with { Regions = [new(page, 0, .2, 1, .25)] }));
    }

    [Fact]
    public void RepeatedAnswersUseDistinctAreasAndRolesWithoutParsingTheCandidateText()
    {
        var scope = Resolve([Position("p1"), Position("p2", "partial"), Position("p3", "context")],
            candidate with { StudentAnswer = "A\nA" })!.Scope!;
        Assert.Equal("positions", scope["scope"]!.ToString());
        Assert.Equal(3, scope["positions"]!.AsArray().Count);
        Assert.All(scope["positions"]!.AsArray(), p =>
        {
            Assert.Equal("linked", p!["state"]!.ToString());
            Assert.Equal("unknown", p["transcription"]!.ToString());
        });
        var single = Resolve([Position("p1")], candidate with { StudentAnswer = "B" })!.Scope!["positions"]![0]!;
        Assert.Equal("conflict", single["transcription"]!.ToString());
        Assert.Equal("linked", single["state"]!.ToString());
        Assert.Equal("A", First["response"]!["finalAnswer"]!["value"]!.ToString());
        Assert.Null(First["externalLinks"]);
    }

    [Fact]
    public void ResponseLocationsNarrowTheOriginalPageAndCannotRelocateTheAnswer()
    {
        var fact = First["response"]!["finalAnswer"]!;
        fact["evidence"] = new JsonArray("page");
        var location = new JsonArray("a");
        document["extensions"] = new JsonObject
        {
            [ExamRecordLocations.Key] = new JsonObject { ["p1"] = new JsonObject { ["response"] = location } }
        };
        string State() => Resolve([Position("p1")])!.Scope!["positions"]![0]!["state"]!.ToString();
        Assert.Equal("linked", State());
        location[0] = "foreign";
        Assert.Equal("pending", State());
        location[0] = "b";
        Assert.Equal("pending", State());
        fact["evidence"] = new JsonArray("a");
        location[0] = "c";
        Assert.Equal("pending", State());
    }

    [Fact]
    public void AmbiguityPendingIntentAndDrawingsAreIndependent()
    {
        First["response"]!["finalAnswer"]!["evidence"] = new JsonArray("b");
        var members = Resolve([Position("p1"), Position("p2", "pending"), Position("p3")])!.Scope!["positions"]!;
        Assert.Equal("no_unique_region", members[0]!["reason"]!.ToString());
        Assert.Equal("requested_pending", members[1]!["reason"]!.ToString());
        Assert.Equal("linked", members[2]!["state"]!.ToString());
        First["response"]!.AsObject().Remove("finalAnswer");
        var drawing = Resolve([Position("p1")])!.Scope!["positions"]![0]!;
        Assert.Equal("linked", drawing["state"]!.ToString());
        Assert.Equal("unknown", drawing["transcription"]!.ToString());
        First["unresolvedAlignment"] = new JsonObject();
        Assert.Equal("unresolved_alignment", Resolve([Position("p1")])!.Scope!["positions"]![0]!["reason"]!.ToString());
    }

    [Fact]
    public void RejectsScopeEscalationRetiredEvidenceAndForgedAuthority()
    {
        Assert.Null(Resolve([Position("p4")]));
        Assert.Null(Resolve([Position("p2"), Position("p2", "context")]));
        Assert.Null(Resolve([Position("p2", "verified")]));
        Assert.Null(Resolve([new { stableId = "p2", role = "error", confirmed = true }]));
        Assert.Null(Resolve([Position("p2")], candidate with { Outcome = "correct" }));
        document["source"]!["evidence"]![1]!["sourceVersion"] = "retired";
        Assert.Null(Resolve([Position("p1")]));
    }

    [Fact]
    public void PreviewReusesOnlyOneVerifiedBindingAndCannotAuthorizeADifferentItem()
    {
        var item = Guid.NewGuid();
        var reference = JsonSerializer.SerializeToElement(new
        {
            revision = 2, questionStableId = "q", positions = new[] { new { stableId = "p1" }, new { stableId = "p2" } }
        });
        var link = JsonSerializer.SerializeToNode(new
        {
            status = "verified", recordedBy = new { role = "service" },
            value = new { kind = "candidate", targetId = item.ToString("D") }
        })!;
        document["questions"]![0]!["externalLinks"] = new JsonArray(link);
        First["externalLinks"] = new JsonArray(link.DeepClone());
        var original = document.DeepClone();
        JsonObject Preview() => ExamCandidateAssociation.PreviewScope(document, reference, 2, pages, candidate);
        var verified = ExamCandidateAssociation.ResolveScope(document, reference, 2, pages, candidate, item);
        Assert.NotNull(verified);
        Assert.True(JsonNode.DeepEquals(verified.Scope, Preview()));
        Assert.True(JsonNode.DeepEquals(original, document));
        Assert.Null(ExamCandidateAssociation.ResolveScope(document, reference, 2, pages, candidate));
        Assert.Null(ExamCandidateAssociation.ResolveScope(document, reference, 2, pages, candidate, Guid.NewGuid()));
        link["status"] = "superseded";
        Assert.Equal("rejected", Preview()["state"]!.ToString());
        link["status"] = "verified";
        link["value"]!["targetId"] = Guid.NewGuid().ToString("D");
        Assert.Equal("rejected", Preview()["state"]!.ToString());
    }

    [Fact]
    public void LegacyPromotionRetainsTheBoundItemAndCannotMoveIt()
    {
        var item = Guid.NewGuid();
        First["externalLinks"] = JsonSerializer.SerializeToNode(new[] { new
        {
            status = "verified", recordedBy = new { role = "service" },
            value = new { kind = "candidate", targetId = item.ToString("D") }
        } });
        Assert.Null(Resolve([Position("p2")]));
        Assert.Null(Resolve([Position("p2")], item: item));
        Assert.Null(Resolve([Position("p1")], item: Guid.NewGuid()));
        Assert.True(Resolve([Position("p1"), Position("p2")], item: item)!.HasUniqueEvidence);
        First["externalLinks"]![0]!["status"] = "superseded";
        Assert.Null(Resolve([Position("p1")], item: item));
        Assert.Null(Resolve([Position("p2")]));
    }
}
