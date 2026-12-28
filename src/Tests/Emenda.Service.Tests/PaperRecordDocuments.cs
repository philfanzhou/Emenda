using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Emenda.Service.Tests;

/// <summary>
/// Synthetic formatVersion 1 paper record bodies for the private paper record storage tests.
/// Every identifier, answer, mark and timestamp is synthetic; no real student material is used.
/// Shapes follow docs/design/ExamRecords.md and docs/design/ExamRecords.v1.schema.json.
/// </summary>
internal static class PaperRecordDocuments
{
    internal sealed record Dimensions(int Pages, int Questions, int Positions, bool Partial = false)
    {
        public override string ToString() =>
            $"{(Partial ? "partial-" : "")}{Pages}x{Questions}x{Positions}";
    }

    // The E15 planning dimensions: a typical pair of papers and a 60-page paper.
    internal static readonly Dimensions TypicalLarge = new(13, 37, 60);
    internal static readonly Dimensions TypicalSmall = new(11, 19, 60);
    internal static readonly Dimensions Long = new(60, 168, 280);
    internal static readonly Dimensions Partial = new(12, 6, 8, Partial: true);

    // Identity keys the gateway rejects in nested payloads: the body never carries them.
    internal static readonly IReadOnlySet<string> ForbiddenIdentityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "actor", "actorId", "teacherId", "reviewerId", "accountId", "student", "studentId",
        "learner", "learnerId", "grantId", "caller", "examId", "subject", "subjectId", "operation",
    };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly DateTimeOffset Origin = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
    private const string BaseRecordedAt = "2026-12-28T00:00:00Z";

    internal static string Serialize(JsonNode body) => body.ToJsonString(Compact);

    internal static string Digest(string body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    internal static DateTimeOffset CreatedAt(int variant) => Origin.AddMinutes(variant);

    internal static string Build(Dimensions dimensions, int variant = 0) => Serialize(Document(dimensions, variant));

    internal static Guid[] PageIds(Dimensions dimensions) =>
        Enumerable.Range(0, dimensions.Pages).Select(index => PageId(dimensions, index)).ToArray();

    internal static JsonObject Document(Dimensions dimensions, int variant = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(variant);
        var allocation = Allocate(dimensions);
        var capturedQuestions = dimensions.Partial ? Math.Max(1, dimensions.Questions / 4) : dimensions.Questions;
        var inspectedPages = dimensions.Partial ? Math.Max(1, dimensions.Pages / 4) : dimensions.Pages;
        var captured = Captured(dimensions, allocation, capturedQuestions);
        var correctedSlot = captured[^1];
        var stamp = CreatedAt(variant);
        var persistenceTime = Timestamp(variant);
        var analysisTime = Timestamp(variant - 1);

        var pages = new JsonArray();
        var evidence = new JsonArray();
        for (var index = 0; index < dimensions.Pages; index++)
        {
            var pageId = PageId(dimensions, index);
            var digest = Hex($"page-digest:{dimensions}:{index}");
            pages.Add(new JsonObject
            {
                ["pageId"] = pageId.ToString(),
                ["order"] = index + 1,
                ["digest"] = digest,
                ["sourceVersion"] = "page-v1",
                ["role"] = "mixed",
                ["width"] = 1240,
                ["height"] = 1754,
            });
            if (index < inspectedPages)
                evidence.Add(new JsonObject
                {
                    ["id"] = $"ev-p{index + 1}",
                    ["pageId"] = pageId.ToString(),
                    ["sourceVersion"] = "page-v1",
                    ["sourceDigest"] = digest,
                    ["locator"] = new JsonObject { ["kind"] = "page" },
                });
        }
        foreach (var slot in captured)
        {
            var page = PositionPage(dimensions, slot, inspectedPages);
            evidence.Add(new JsonObject
            {
                ["id"] = PositionEvidence(slot),
                ["pageId"] = PageId(dimensions, page).ToString(),
                ["sourceVersion"] = "page-v1",
                ["sourceDigest"] = Hex($"page-digest:{dimensions}:{page}"),
                ["locator"] = new JsonObject
                {
                    ["kind"] = "verified_crop",
                    ["region"] = new JsonObject
                    {
                        ["x"] = 0.08,
                        ["y"] = Math.Round(Math.Min(0.8, 0.1 + 0.05 * slot.Index), 2),
                        ["width"] = 0.84,
                        ["height"] = 0.18,
                    },
                    ["regionId"] = StableGuid($"region:{dimensions}:{slot.Question}:{slot.Index}").ToString(),
                    ["cropDigest"] = Hex($"crop-digest:{dimensions}:{slot.Question}:{slot.Index}"),
                },
            });
        }

        const string pageEvidence = "ev-p1";
        var recordContext = new JsonObject
        {
            ["stage"] = Fact(dimensions.Partial ? "practice" : "formal_exam", "original_evidence", BaseRecordedAt, pageEvidence),
            ["scoreStatus"] = Fact(dimensions.Partial ? "pending" : "recorded", "original_evidence", BaseRecordedAt, pageEvidence),
            ["confirmationScope"] = Fact(dimensions.Partial ? "none" : "full_record", "human_confirmation", BaseRecordedAt, pageEvidence),
        };
        if (!dimensions.Partial)
        {
            recordContext["independence"] = Fact("independent", "human_confirmation", BaseRecordedAt, pageEvidence);
            recordContext["help"] = Fact("none", "human_confirmation", BaseRecordedAt, pageEvidence);
            recordContext["attemptCount"] = Fact(1, "human_confirmation", BaseRecordedAt, pageEvidence);
            recordContext["performanceTime"] = Fact(
                new JsonObject { ["seconds"] = 5400, ["precision"] = "approximate" }, "human_confirmation", BaseRecordedAt, pageEvidence);
            recordContext["reviewOrigin"] = Fact("teacher", "human_confirmation", BaseRecordedAt, pageEvidence);
            recordContext["markOrigin"] = Fact("teacher", "human_confirmation", BaseRecordedAt, pageEvidence);
        }
        var times = new JsonObject
        {
            ["examDate"] = "2026-06-10",
            ["analysisTime"] = analysisTime,
            ["persistenceTime"] = persistenceTime,
        };
        if (!dimensions.Partial) times["markingTime"] = "2026-06-11T09:00:00Z";

        var questions = new JsonArray();
        var global = 0;
        for (var question = 0; question < dimensions.Questions; question++)
        {
            var positions = new JsonArray();
            for (var index = 0; index < allocation[question]; index++, global++)
            {
                var slot = new Slot(question, index, global);
                if (question >= capturedQuestions)
                {
                    // Declared from inspection but not captured: the container exists, no fact is recorded.
                    positions.Add(new JsonObject
                    {
                        ["ref"] = $"q{question + 1}.r{index + 1}",
                        ["response"] = new JsonObject(),
                    });
                    continue;
                }
                var crop = PositionEvidence(slot);
                var mark = (question + index) % 5;
                var corrected = variant > 0 && slot == correctedSlot;
                var finalAnswer = corrected
                    ? Fact($"corrected-answer-{variant}", "correction", Timestamp(variant), crop)
                    : Fact($"answer-{question + 1}-{index + 1}", "transcription", BaseRecordedAt, crop);
                if (corrected)
                {
                    finalAnswer["note"] = $"Synthetic correction {variant} of a mistranscribed final answer.";
                    finalAnswer["supersedes"] = new JsonObject
                    {
                        ["path"] = $"/questions/{question}/responsePositions/{index}/response/finalAnswer",
                        ["evidence"] = new JsonArray(crop),
                        ["previousValue"] = variant == 1 ? $"answer-{question + 1}-{index + 1}" : $"corrected-answer-{variant - 1}",
                        ["note"] = $"Restores the value recorded at revision {variant}.",
                    };
                }
                var position = new JsonObject
                {
                    ["ref"] = $"q{question + 1}.r{index + 1}",
                    ["printedLabel"] = Fact($"({index + 1})", "transcription", BaseRecordedAt, crop),
                    ["response"] = new JsonObject
                    {
                        ["state"] = Fact("answered", "transcription", BaseRecordedAt, crop),
                        ["verbatimText"] = Fact($"Synthetic working for position {question + 1}.{index + 1}", "transcription", BaseRecordedAt, crop),
                        ["normalizedText"] = Fact($"synthetic-working-{question + 1}-{index + 1}", "derivation", BaseRecordedAt, crop),
                        ["process"] = Fact($"Step {question + 1}.{index + 1} of the synthetic working", "transcription", BaseRecordedAt, crop),
                        ["finalAnswer"] = finalAnswer,
                        ["uncertainty"] = Fact("none", "transcription", BaseRecordedAt, crop),
                        ["images"] = new JsonArray(),
                    },
                    ["originalMarking"] = new JsonArray(new JsonObject
                    {
                        ["id"] = $"q{question + 1}.m{index + 1}",
                        ["value"] = Fact(mark, "transcription", BaseRecordedAt, crop),
                        ["maximum"] = Fact(5, "transcription", BaseRecordedAt, crop),
                        ["basis"] = Fact("recorded", "original_evidence", BaseRecordedAt, crop),
                        ["notation"] = Fact($"{mark}/5", "transcription", BaseRecordedAt, crop),
                    }),
                };
                if (index == 0)
                    position["reviewMarking"] = new JsonArray(new JsonObject
                    {
                        ["id"] = $"q{question + 1}.rm1",
                        ["value"] = Fact(mark, "review", BaseRecordedAt, crop),
                        ["maximum"] = Fact(5, "review", BaseRecordedAt, crop),
                    });
                positions.Add(position);
            }
            if (question >= capturedQuestions)
            {
                questions.Add(new JsonObject { ["ref"] = $"q{question + 1}", ["responsePositions"] = positions });
                continue;
            }
            var page = QuestionPage(dimensions, allocation, question, inspectedPages);
            var questionEvidence = $"ev-p{page + 1}";
            questions.Add(new JsonObject
            {
                ["ref"] = $"q{question + 1}",
                ["paperSection"] = Fact(question < dimensions.Questions / 2 ? "A" : "B", "original_evidence", BaseRecordedAt, questionEvidence),
                ["printedNumber"] = Fact($"{question + 1}", "original_evidence", BaseRecordedAt, questionEvidence),
                ["statement"] = Fact($"Synthetic question {question + 1}. Write √{((question * 7) % 9) + 1} + ₂ in the designated area.",
                    "original_evidence", BaseRecordedAt, questionEvidence),
                ["referenceAnswer"] = Fact($"Synthetic reference answer {question + 1}", "original_evidence", BaseRecordedAt, questionEvidence),
                ["maximumScore"] = Fact(5, "original_evidence", BaseRecordedAt, questionEvidence),
                ["responsePositions"] = positions,
            });
        }

        var body = new JsonObject
        {
            ["formatVersion"] = 1,
            ["rules"] = new JsonObject { ["version"] = "2026-12-01", ["digest"] = Hex("rules:2026-12-01") },
            ["source"] = new JsonObject
            {
                ["recordContext"] = recordContext,
                ["times"] = times,
                ["evidence"] = evidence,
            },
            ["coverage"] = new JsonObject
            {
                ["basis"] = "declared_inventory",
                ["pages"] = Slice(dimensions.Pages, inspectedPages),
                ["questions"] = Slice(dimensions.Questions, capturedQuestions),
                ["answerAreas"] = Slice(dimensions.Positions, captured.Count),
                ["evaluation"] = Slice(dimensions.Positions, captured.Count),
            },
            ["pages"] = pages,
            ["questions"] = questions,
            ["extensions"] = new JsonObject
            {
                ["synthetic.fixture"] = new JsonObject { ["tag"] = "synthetic-paper-record", ["variant"] = variant },
            },
        };
        if (dimensions.Partial) body["guidance"] = null; // Explicitly no guidance package was applied.
        else
            body["guidance"] = new JsonObject
            {
                ["name"] = "emenda-exam-records",
                ["version"] = "1.0.0",
                ["digest"] = Hex("guidance:1.0.0"),
            };
        return body;
    }

    internal static JsonObject Slice(int total, int covered)
    {
        var gaps = new JsonArray();
        if (covered < total) gaps.Add(new JsonObject { ["kind"] = "unchecked", ["count"] = total - covered });
        return new JsonObject { ["total"] = total, ["covered"] = covered, ["gaps"] = gaps };
    }

    internal static string Timestamp(int variant) =>
        Origin.AddMinutes(variant).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "Z";

    private readonly record struct Slot(int Question, int Index, int Global);

    private static int[] Allocate(Dimensions dimensions)
    {
        var allocation = new int[dimensions.Questions];
        for (var index = 0; index < dimensions.Positions; index++) allocation[index % dimensions.Questions]++;
        return allocation;
    }

    private static List<Slot> Captured(Dimensions dimensions, int[] allocation, int capturedQuestions)
    {
        var slots = new List<Slot>();
        var global = 0;
        for (var question = 0; question < dimensions.Questions; question++)
        for (var index = 0; index < allocation[question]; index++, global++)
            if (question < capturedQuestions) slots.Add(new Slot(question, index, global));
        return slots;
    }

    private static int PositionPage(Dimensions dimensions, Slot slot, int inspectedPages) =>
        (int)Math.Min(inspectedPages - 1, (long)slot.Global * dimensions.Pages / dimensions.Positions);

    private static int QuestionPage(Dimensions dimensions, int[] allocation, int question, int inspectedPages)
    {
        var first = 0;
        for (var index = 0; index < question; index++) first += allocation[index];
        return allocation[question] > 0
            ? (int)Math.Min(inspectedPages - 1, (long)first * dimensions.Pages / dimensions.Positions)
            : (int)Math.Min(inspectedPages - 1, (long)question * dimensions.Pages / Math.Max(1, dimensions.Questions));
    }

    private static string PositionEvidence(Slot slot) => $"ev-q{slot.Question + 1}-r{slot.Index + 1}";

    private static JsonObject Fact(string value, string origin, string recordedAt, params string[] evidence) =>
        Fact(JsonValue.Create(value), origin, recordedAt, evidence);

    private static JsonObject Fact(int value, string origin, string recordedAt, params string[] evidence) =>
        Fact(JsonValue.Create(value), origin, recordedAt, evidence);

    private static JsonObject Fact(JsonNode? value, string origin, string recordedAt, params string[] evidence)
    {
        var (role, reference) = origin switch
        {
            "transcription" => ("agent", "agent:reader-01"),
            "review" or "correction" or "human_confirmation" => ("teacher", "teacher:demo-01"),
            _ => ("service", "service:emenda-archive"),
        };
        return new JsonObject
        {
            ["value"] = value,
            ["origin"] = origin,
            ["status"] = "verified",
            ["evidence"] = new JsonArray(evidence.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["recordedBy"] = new JsonObject { ["role"] = role, ["ref"] = reference },
            ["recordedAt"] = recordedAt,
        };
    }

    private static Guid PageId(Dimensions dimensions, int index) => StableGuid($"page:{dimensions}:{index}");

    private static Guid StableGuid(string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-paper-record:" + key)).AsSpan(0, 16), bigEndian: true);

    private static string Hex(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-paper-record:" + key)));
}
