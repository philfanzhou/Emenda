using System.Text.Json;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using static Emenda.Host.Services.Extraction.ExtractionService;

namespace Emenda.Service.Tests;

public sealed class ExamCandidatesTests
{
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
