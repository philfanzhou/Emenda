using System.Text;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace Emenda.Service.Tests;

public sealed class PaperRecordDocumentTests(ITestOutputHelper output)
{
    public static TheoryData<string, int, int, int, bool> Papers => new()
    {
        { "typical-large", 13, 37, 60, false },
        { "typical-small", 11, 19, 60, false },
        { "long-60-page", 60, 168, 280, false },
        { "partial", 12, 6, 8, true },
    };

    [Theory]
    [MemberData(nameof(Papers))]
    public void DeclaredContainersCoverageEvidenceAndIdentityStayConsistent(
        string name, int pages, int questions, int positions, bool partial)
    {
        var dimensions = new PaperRecordDocuments.Dimensions(pages, questions, positions, partial);
        var text = PaperRecordDocuments.Build(dimensions);
        var document = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(PaperRecordDocuments.Build(dimensions), text); // deterministic fixtures

        Assert.Equal(1, document["formatVersion"]!.GetValue<int>());
        Assert.Equal("2026-12-01", document["rules"]!["version"]!.GetValue<string>());
        Assert.Matches("^[a-f0-9]{64}$", document["rules"]!["digest"]!.GetValue<string>());
        if (partial) Assert.Null(document["guidance"]);
        else Assert.Equal("emenda-exam-records", document["guidance"]!["name"]!.GetValue<string>());

        var pageList = document["pages"]!.AsArray();
        var questionList = document["questions"]!.AsArray();
        Assert.Equal(pages, pageList.Count);
        Assert.Equal(questions, questionList.Count);
        var positionList = questionList.SelectMany(question => question!["responsePositions"]!.AsArray()).ToList();
        Assert.Equal(positions, positionList.Count);

        // Coverage totals equal the declared containers and each slice accounts for every item once.
        var coverage = document["coverage"]!;
        Assert.Equal("declared_inventory", coverage["basis"]!.GetValue<string>());
        void Slice(string slice, int total)
        {
            var entry = coverage[slice]!;
            Assert.Equal(total, entry["total"]!.GetValue<int>());
            var covered = entry["covered"]!.GetValue<int>();
            var gaps = entry["gaps"]!.AsArray().Sum(gap => gap!["count"]!.GetValue<int>());
            Assert.Equal(total, covered + gaps);
            Assert.True(gaps == 0 || entry["gaps"]!.AsArray().All(gap => gap!["count"]!.GetValue<int>() > 0));
            if (partial)
            {
                Assert.True(covered < total);
                Assert.NotEmpty(entry["gaps"]!.AsArray());
            }
            else
            {
                Assert.Equal(total, covered);
                Assert.Empty(entry["gaps"]!.AsArray());
            }
        }
        Slice("pages", pages);
        Slice("questions", questions);
        Slice("answerAreas", positions);
        Slice("evaluation", positions);

        // Every cited evidence id resolves, every descriptor cites a declared page, and non-derivation
        // origins always cite at least one piece of evidence.
        var pageIds = pageList.Select(page => page!["pageId"]!.GetValue<string>()).ToList();
        Assert.Equal(pageIds.Count, pageIds.Distinct().Count());
        var evidence = document["source"]!["evidence"]!.AsArray();
        var evidenceIds = evidence.Select(item => item!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(evidenceIds.Count, evidenceIds.Distinct().Count());
        Assert.All(evidence, item => Assert.Contains(item!["pageId"]!.GetValue<string>(), pageIds));
        foreach (var fact in Facts(document))
        {
            var cited = fact["evidence"]!.AsArray().Select(item => item!.GetValue<string>()).ToList();
            if (fact["origin"]!.GetValue<string>() != "derivation") Assert.NotEmpty(cited);
            Assert.All(cited, id => Assert.Contains(id, evidenceIds));
        }

        // Declared-but-uncaptured containers carry no fact; captured responses carry facts.
        Assert.All(questionList, question =>
        {
            var declaredOnly = question!["statement"] is null;
            Assert.Equal(declaredOnly, question["referenceAnswer"] is null);
            Assert.All(question["responsePositions"]!.AsArray(), position =>
                Assert.Equal(declaredOnly, position!["response"]!.AsObject().Count == 0));
        });
        if (partial) Assert.Contains(questionList, question => question!["statement"] is null);
        else Assert.All(questionList, question => Assert.NotNull(question!["statement"]));

        // No identity key the gateway forbids appears at any depth.
        var forbidden = Keys(document).Where(PaperRecordDocuments.ForbiddenIdentityKeys.Contains).ToList();
        Assert.Empty(forbidden);

        // Document-local references are unique within the document.
        var refs = questionList.Select(question => question!["ref"]!.GetValue<string>())
            .Concat(positionList.Select(position => position!["ref"]!.GetValue<string>())).ToList();
        Assert.Equal(refs.Count, refs.Distinct().Count());

        var bytes = Encoding.UTF8.GetByteCount(text);
        Assert.InRange(bytes, 1, 4 * 1024 * 1024);
        output.WriteLine($"paper={name} pages={pages} questions={questions} positions={positions} serializedBytes={bytes} bytesPerPosition={bytes / positions}");
    }

    [Fact]
    public void SuccessiveCorrectionsSupersedeOnePathOfThePreviousSnapshot()
    {
        foreach (var dimensions in new[]
        {
            PaperRecordDocuments.TypicalLarge, PaperRecordDocuments.TypicalSmall,
            PaperRecordDocuments.Long, PaperRecordDocuments.Partial,
        })
        {
            var first = PaperRecordDocuments.Build(dimensions, 0);
            var second = PaperRecordDocuments.Build(dimensions, 1);
            var third = PaperRecordDocuments.Build(dimensions, 2);
            Assert.NotEqual(first, second);
            Assert.NotEqual(second, third);
            Assert.NotEqual(PaperRecordDocuments.Digest(first), PaperRecordDocuments.Digest(second));

            JsonNode Resolve(JsonNode root, string pointer)
            {
                var node = root;
                foreach (var token in pointer.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    node = node is JsonArray array ? array[int.Parse(token)]! : node[token]!;
                return node;
            }

            var previous = JsonNode.Parse(first)!;
            foreach (var (variant, text) in new[] { (1, second), (2, third) })
            {
                var current = JsonNode.Parse(text)!;
                var corrections = Facts(current)
                    .Where(fact => fact["origin"]!.GetValue<string>() == "correction").ToList();
                var fact = Assert.Single(corrections);
                var supersedes = fact["supersedes"]!;
                var path = supersedes["path"]!.GetValue<string>();
                Assert.Equal($"corrected-answer-{variant}", fact["value"]!.GetValue<string>());
                Assert.Equal(
                    Resolve(previous, path)["value"]!.GetValue<string>(),
                    supersedes["previousValue"]!.GetValue<string>());
                Assert.NotEmpty(supersedes["evidence"]!.AsArray());
                Assert.Equal($"corrected-answer-{variant}", Resolve(current, path)["value"]!.GetValue<string>());
                previous = current;
            }
        }
    }

    private static IEnumerable<JsonObject> Facts(JsonNode node)
    {
        if (node is JsonObject item)
        {
            if (item["origin"] is not null && item["recordedBy"] is not null) yield return item;
            foreach (var (_, child) in item)
                if (child is not null)
                    foreach (var fact in Facts(child))
                        yield return fact;
        }
        else if (node is JsonArray array)
            foreach (var child in array)
                if (child is not null)
                    foreach (var fact in Facts(child))
                        yield return fact;
    }

    private static IEnumerable<string> Keys(JsonNode node)
    {
        if (node is JsonObject item)
            foreach (var (key, child) in item)
            {
                yield return key;
                if (child is not null)
                    foreach (var nested in Keys(child))
                        yield return nested;
            }
        else if (node is JsonArray array)
            foreach (var child in array)
                if (child is not null)
                    foreach (var nested in Keys(child))
                        yield return nested;
    }
}
