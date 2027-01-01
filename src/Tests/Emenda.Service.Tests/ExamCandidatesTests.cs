using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using static Emenda.Host.Services.Extraction.ExtractionService;

namespace Emenda.Service.Tests;

public sealed class ExamCandidatesTests
{
    [Fact]
    public void APositionNeedsUniqueCurrentEvidenceAndCannotInheritACandidateFromAnotherBoundary()
    {
        var pages = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var candidate = Candidate(pages);
        var page = new ExamRecordBaseline.Page(pages[1], 2, "version", "digest");
        var answer = new { value = "4", status = "unverified", evidence = new[] { "page" } };
        var document = JsonSerializer.SerializeToNode(new
        {
            source = new { evidence = new[] { new { id = "page", page.PageId, page.SourceVersion,
                sourceDigest = page.Digest, locator = new { kind = "coarse_region",
                    region = new { x = .1, y = .7, width = .1, height = .1 } } } } },
            questions = new[] { new { responsePositions = new[] { new
            {
                stableId = "selected", response = new { finalAnswer = answer },
                externalLinks = new[] { new { value = new { kind = "catalog", targetId = "changed" } } }
            } } } }
        }, JsonSerializerOptions.Web)!.AsObject();
        var positions = document["questions"]![0]!["responsePositions"]!.AsArray();
        var selected = positions[0]!.AsObject();
        ExamCandidateAssociation? Resolve() => ExamCandidateAssociation.Resolve(document, "selected", 1, [page], candidate);
        Assert.True(Resolve()!.HasUniqueEvidence);
        Assert.Null(ExamCandidateAssociation.Resolve(document, "selected", 1, [], candidate));
        Assert.False(ExamCandidateAssociation.Resolve(document, "selected", 1, [page],
            candidate with { Regions = [new(pages[1], 0, 0, 1, .5)] })!.HasUniqueEvidence);
        selected["unresolvedAlignment"] = new JsonObject();
        Assert.False(Resolve()!.HasUniqueEvidence);
        selected.Remove("unresolvedAlignment");
        var second = selected.DeepClone().AsObject();
        second["stableId"] = "second";
        positions.Add(second);
        Assert.False(Resolve()!.HasUniqueEvidence);
        var itemId = Guid.NewGuid();
        second["externalLinks"]![0]!["status"] = "verified";
        second["externalLinks"]![0]!["value"] = new JsonObject
            { ["kind"] = "candidate", ["targetId"] = itemId.ToString() };
        Assert.Null(ExamCandidateAssociation.Resolve(document, "selected", 1, [page], candidate, itemId));
        Assert.Equal("changed", selected["externalLinks"]![0]!["value"]!["targetId"]!.GetValue<string>());
    }

    internal static ExamCandidate Candidate(Guid[] pages) => new(Guid.NewGuid(), "Q1. Add 2 and 3", "4", "5",
        "Recount from 2 in three steps.", "The last line on page 2 says 4.", "incorrect",
        [new(pages[0], 0, 0, 1, .5), new(pages[1], 0, .5, 1, 1)]);

    [Fact]
    public void RejectsInvalidBindingsDuplicateQuestionsAndStoragePaths()
    {
        var pages = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var sources = pages.Select(p => new ExtractionSource(Guid.NewGuid(), "", "image/png", 1, "", 200, 300, null)).ToList();
        var q = Candidate(pages);
        List<ExtractionQuestionDraft> Map(params ExamCandidate[] input) =>
            MapCandidates(new(0, "hash", input.ToList()), 2, sources, pages);
        var mapped = Assert.Single(Map(q));
        Assert.Equal(sources.Select(p => p.Id), mapped.Regions.Select(r => r.SourceId));
        Assert.Equal(2, mapped.Subject);
        Assert.Throws<ExtractionException>(() => Map(q, q));
        Assert.Throws<ExtractionException>(() => Map(q, q with { QuestionId = Guid.NewGuid() }));
        Assert.Throws<ExtractionException>(() => Map(q with { Regions = [q.Regions[0], q.Regions[0]] }));
        Assert.Throws<ExtractionException>(() => Map(q with { Regions = [q.Regions[1], q.Regions[0]] }));
        Assert.Throws<ExtractionException>(() => Map(q with { Regions = [q.Regions[0] with { SourceId = Guid.NewGuid() }] }));
        Assert.Throws<ExtractionException>(() => Map(q with { Regions = [q.Regions[0] with { X1 = 1.1 }] }));
        Assert.Throws<ExtractionException>(() => Map(q with { Evidence = "" }));
        Assert.Throws<ExtractionException>(() => Map(q with { StudentAnswer = null }));
        var injection = JsonSerializer.SerializeToElement(new { q.QuestionId, q.Statement, q.StudentAnswer, q.ReferenceAnswer,
            q.Explanation, q.Evidence, q.Outcome, q.Regions, path = "arbitrary" }, JsonSerializerOptions.Web);
        Assert.ThrowsAny<JsonException>(() => injection.Read<ExamCandidate>());
    }
}
