using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;

namespace Emenda.Service.Tests;

/// <summary>
/// Synthetic P1 paper record fixture from docs/design/ExamRecordIdentityExamples.md.
/// Every identifier, page, answer and mark is synthetic. The base snapshot contains the
/// expected containers of P1 before any disputed lower area under 5(3) or split under 6(1).
/// </summary>
internal static class ExamRecordMatcherFixtures
{
    public const string Activity = "activity-p1";
    public const string OtherActivity = "activity-p2";

    public const string P1 = "11111111-1111-4111-8111-111111111101";
    public const string P2 = "11111111-1111-4111-8111-111111111102";
    public const string P3 = "11111111-1111-4111-8111-111111111103";
    public const string P4 = "11111111-1111-4111-8111-111111111104";

    public const string EvP1 = "ev-p1";
    public const string EvP2 = "ev-p2";
    public const string EvP3 = "ev-p3";
    public const string EvP4 = "ev-p4";
    public const string EvA5 = "ev-a5";
    public const string EvCropB5_1 = "ev-crop-b5-1";
    public const string EvCropB5_2 = "ev-crop-b5-2";
    public const string EvCropB5_3 = "ev-crop-b5-3";
    public const string EvCropB5_4 = "ev-crop-b5-4";
    public const string EvCoarseB6_1 = "ev-coarse-b6-1";
    public const string EvCropB6_2 = "ev-crop-b6-2";

    public static readonly string DigestP1 = Sha("page:p1");
    public static readonly string DigestP2 = Sha("page:p2");
    public static readonly string DigestP3 = Sha("page:p3");
    public static readonly string DigestP4 = Sha("page:p4");

    internal sealed record MatcherRegion(double X, double Y, double Width, double Height);

    public static readonly MatcherRegion RegionA5 = new(0.10, 0.20, 0.70, 0.10);
    public static readonly MatcherRegion RegionB5_1 = new(0.05, 0.60, 0.40, 0.06);
    public static readonly MatcherRegion RegionB5_2 = new(0.05, 0.68, 0.40, 0.06);
    public static readonly MatcherRegion RegionB5_3 = new(0.05, 0.76, 0.40, 0.06);
    public static readonly MatcherRegion RegionB5_4 = new(0.05, 0.84, 0.40, 0.06);
    public static readonly MatcherRegion RegionB6_1 = new(0.55, 0.60, 0.40, 0.20);
    public static readonly MatcherRegion RegionB6_2 = new(0.55, 0.84, 0.40, 0.06);

    public static readonly string RegionIdB5_1 = GuidFor("region:b5-1");
    public static readonly string RegionIdB5_2 = GuidFor("region:b5-2");
    public static readonly string RegionIdB5_3 = GuidFor("region:b5-3");
    public static readonly string RegionIdB5_4 = GuidFor("region:b5-4");
    public static readonly string RegionIdB6_2 = GuidFor("region:b6-2");

    public static readonly string CropDigestB5_1 = Sha("crop:b5-1");
    public static readonly string CropDigestB5_2 = Sha("crop:b5-2");
    public static readonly string CropDigestB5_3 = Sha("crop:b5-3");
    public static readonly string CropDigestB5_4 = Sha("crop:b5-4");
    public static readonly string CropDigestB6_2 = Sha("crop:b6-2");

    public static string Sha(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-e06:" + text)));

    public static string GuidFor(string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-e06:" + key));
        return new Guid(bytes.AsSpan(0, 16), bigEndian: true).ToString();
    }

    public static IReadOnlyList<ExamRecordPage> CurrentPages() => new[]
    {
        new ExamRecordPage(P1, 1, DigestP1, "v1", "question"),
        new ExamRecordPage(P2, 2, DigestP2, "v1", "question"),
        new ExamRecordPage(P3, 3, DigestP3, "v1", "question"),
        new ExamRecordPage(P4, 4, DigestP4, "v1", "answer_card"),
    };

    public static JsonObject PageEvidence(string id, string pageId, string digest, string sourceVersion = "v1") => new()
    {
        ["id"] = id,
        ["pageId"] = pageId,
        ["sourceVersion"] = sourceVersion,
        ["sourceDigest"] = digest,
        ["locator"] = new JsonObject { ["kind"] = "page" },
    };

    public static JsonObject CoarseEvidence(string id, string pageId, MatcherRegion region, string digest, string sourceVersion = "v1") => new()
    {
        ["id"] = id,
        ["pageId"] = pageId,
        ["sourceVersion"] = sourceVersion,
        ["sourceDigest"] = digest,
        ["locator"] = new JsonObject
        {
            ["kind"] = "coarse_region",
            ["region"] = RegionNode(region),
        },
    };

    public static JsonObject CropEvidence(string id, string pageId, MatcherRegion region, string regionId, string cropDigest,
        string digest, string sourceVersion = "v1") => new()
    {
        ["id"] = id,
        ["pageId"] = pageId,
        ["sourceVersion"] = sourceVersion,
        ["sourceDigest"] = digest,
        ["locator"] = new JsonObject
        {
            ["kind"] = "verified_crop",
            ["region"] = RegionNode(region),
            ["regionId"] = regionId,
            ["cropDigest"] = cropDigest,
        },
    };

    private static JsonObject RegionNode(MatcherRegion region) => new()
    {
        ["x"] = region.X,
        ["y"] = region.Y,
        ["width"] = region.Width,
        ["height"] = region.Height,
    };

    public static JsonObject Fact(string value, params string[] evidence) =>
        FactCore(JsonValue.Create(value), "transcription", "verified", "agent", "agent:reader-01", evidence, null);

    public static JsonObject Fact(int value, params string[] evidence) =>
        FactCore(JsonValue.Create(value), "transcription", "verified", "agent", "agent:reader-01", evidence, null);

    public static JsonObject PendingFact(string value, params string[] evidence) =>
        FactCore(JsonValue.Create(value), "transcription", "pending", "agent", "agent:reader-01", evidence, null);

    public static JsonObject PendingFact(int value, params string[] evidence) =>
        FactCore(JsonValue.Create(value), "transcription", "pending", "agent", "agent:reader-01", evidence, null);

    public static JsonObject ConfirmedFact(string value, params string[] evidence) =>
        FactCore(JsonValue.Create(value), "human_confirmation", "verified", "teacher", "teacher:demo-01", evidence, null);

    public static JsonObject TeacherFact(string value, string origin, params string[] evidence) =>
        FactCore(JsonValue.Create(value), origin, "verified", "teacher", "teacher:demo-01", evidence, null);

    public static JsonObject TeacherFact(int value, string origin, params string[] evidence) =>
        FactCore(JsonValue.Create(value), origin, "verified", "teacher", "teacher:demo-01", evidence, null);

    public static JsonObject CorrectionFact(string value, string[] evidence, string path, string previousValue, string[] justification)
    {
        var supersedes = new JsonObject
        {
            ["path"] = path,
            ["previousValue"] = previousValue,
            ["evidence"] = new JsonArray(justification.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
        };
        return FactCore(JsonValue.Create(value), "correction", "verified", "teacher", "teacher:demo-01", evidence, supersedes);
    }

    public static JsonObject CorrectionFact(int value, string[] evidence, string path, int previousValue, string[] justification)
    {
        var supersedes = new JsonObject
        {
            ["path"] = path,
            ["previousValue"] = previousValue,
            ["evidence"] = new JsonArray(justification.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
        };
        return FactCore(JsonValue.Create(value), "correction", "verified", "teacher", "teacher:demo-01", evidence, supersedes);
    }

    private static JsonObject FactCore(JsonNode? value, string origin, string status, string role, string reference,
        string[] evidence, JsonObject? supersedes)
    {
        var fact = new JsonObject
        {
            ["value"] = value,
            ["origin"] = origin,
            ["status"] = status,
            ["evidence"] = new JsonArray(evidence.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["recordedBy"] = new JsonObject { ["role"] = role, ["ref"] = reference },
            ["recordedAt"] = "2026-12-28T00:00:00Z",
        };
        if (supersedes is not null) fact["supersedes"] = supersedes;
        return fact;
    }

    public static JsonObject Clone(JsonObject body) => JsonNode.Parse(body.ToJsonString())!.AsObject();

    public static JsonObject BaseBody() => BuildBody("5");

    public static JsonObject BaseBodyWithRenumberedB5() => BuildBody("15");

    public static JsonObject EmptyBody()
    {
        var body = BaseBody();
        body["questions"] = new JsonArray();
        body["coverage"] = Coverage(4, 0, 0);
        return body;
    }

    private static JsonObject BuildBody(string b5PrintedNumber)
    {
        var questions = new JsonArray(QuestionA5(), QuestionB5(b5PrintedNumber), QuestionB6());
        return new JsonObject
        {
            ["formatVersion"] = 1,
            ["rules"] = new JsonObject { ["version"] = "2026-12-01", ["digest"] = Sha("rules") },
            ["source"] = new JsonObject
            {
                ["evidence"] = BaseEvidence(),
            },
            ["coverage"] = Coverage(4, 3, 7),
            ["pages"] = PageList(),
            ["questions"] = questions,
        };
    }

    private static JsonArray PageList() => new(
        PageNode(P1, 1, "question", DigestP1),
        PageNode(P2, 2, "question", DigestP2),
        PageNode(P3, 3, "question", DigestP3),
        PageNode(P4, 4, "answer_card", DigestP4));

    private static JsonObject PageNode(string pageId, int order, string role, string digest) => new()
    {
        ["pageId"] = pageId,
        ["order"] = order,
        ["digest"] = digest,
        ["sourceVersion"] = "v1",
        ["role"] = role,
        ["width"] = 1240,
        ["height"] = 1754,
    };

    private static JsonObject Coverage(int pages, int questions, int positions) => new()
    {
        ["basis"] = "declared_inventory",
        ["pages"] = new JsonObject { ["total"] = pages, ["covered"] = pages, ["gaps"] = new JsonArray() },
        ["questions"] = new JsonObject { ["total"] = questions, ["covered"] = questions, ["gaps"] = new JsonArray() },
        ["answerAreas"] = new JsonObject { ["total"] = positions, ["covered"] = positions, ["gaps"] = new JsonArray() },
        ["evaluation"] = new JsonObject { ["total"] = positions, ["covered"] = positions, ["gaps"] = new JsonArray() },
    };

    private static JsonArray BaseEvidence() => new(
        PageEvidence(EvP1, P1, DigestP1),
        PageEvidence(EvP2, P2, DigestP2),
        PageEvidence(EvP3, P3, DigestP3),
        PageEvidence(EvP4, P4, DigestP4),
        CoarseEvidence(EvA5, P1, RegionA5, DigestP1),
        CropEvidence(EvCropB5_1, P4, RegionB5_1, RegionIdB5_1, CropDigestB5_1, DigestP4),
        CropEvidence(EvCropB5_2, P4, RegionB5_2, RegionIdB5_2, CropDigestB5_2, DigestP4),
        CropEvidence(EvCropB5_3, P4, RegionB5_3, RegionIdB5_3, CropDigestB5_3, DigestP4),
        CropEvidence(EvCropB5_4, P4, RegionB5_4, RegionIdB5_4, CropDigestB5_4, DigestP4),
        CoarseEvidence(EvCoarseB6_1, P4, RegionB6_1, DigestP4),
        CropEvidence(EvCropB6_2, P4, RegionB6_2, RegionIdB6_2, CropDigestB6_2, DigestP4));

    private static JsonObject QuestionA5() => new()
    {
        ["ref"] = "qa5",
        ["stableId"] = "sid-a5",
        ["paperSection"] = Fact("A", EvP1),
        ["printedNumber"] = Fact("5", EvP1),
        ["statement"] = Fact("Synthetic Section A item 5", EvP1),
        ["responsePositions"] = new JsonArray(
            PositionNode("qa5.r1", "sid-a5-r1", "5", EvA5, "5")),
    };

    private static JsonObject QuestionB5(string printedNumber)
    {
        var subparts = new JsonArray(
            SubpartNode("qb5.1", "sid-b5-1", "5(1)", PositionNode("qb5.1.r1", "sid-b5-1-r1", "(1)", EvCropB5_1, "1")),
            SubpartNode("qb5.2", "sid-b5-2", "5(2)", PositionNode("qb5.2.r1", "sid-b5-2-r1", "(2)", EvCropB5_2, "2")),
            SubpartNode("qb5.3", "sid-b5-3", "5(3)", PositionNode("qb5.3.r1", "sid-b5-3-r1", "(3)", EvCropB5_3, "3", originalMarking: true)),
            SubpartNode("qb5.4", "sid-b5-4", "5(4)", PositionNode("qb5.4.r1", "sid-b5-4-r1", "(4)", EvCropB5_4, "4", originalMarking: true, reviewMarking: true)));
        return new JsonObject
        {
            ["ref"] = "qb5",
            ["stableId"] = "sid-b5",
            ["paperSection"] = Fact("B", EvP2),
            ["printedNumber"] = Fact(printedNumber, EvP2),
            ["statement"] = Fact("Synthetic Section B item 5 repeated number", EvP2),
            ["subparts"] = subparts,
        };
    }

    private static JsonObject QuestionB6()
    {
        var subparts = new JsonArray(
            SubpartNode("qb6.1", "sid-b6-1", "6(1)", PositionNode("qb6.1.r1", "sid-b6-1-r1", "(1)", EvCoarseB6_1, "8")),
            SubpartNode("qb6.2", "sid-b6-2", "6(2)", PositionNode("qb6.2.r1", "sid-b6-2-r1", "(2)", EvCropB6_2, "9")));
        return new JsonObject
        {
            ["ref"] = "qb6",
            ["stableId"] = "sid-b6",
            ["paperSection"] = Fact("B", EvP2),
            ["printedNumber"] = Fact("6", EvP2),
            ["statement"] = Fact("Synthetic Section B item 6 repeated number", EvP2, EvP3),
            ["subparts"] = subparts,
        };
    }

    private static JsonObject SubpartNode(string reference, string stableId, string path, JsonObject position)
    {
        var subpart = new JsonObject
        {
            ["ref"] = reference,
            ["stableId"] = stableId,
            ["printedPath"] = Fact(path, EvP2),
            ["responsePositions"] = new JsonArray(position),
        };
        return subpart;
    }

    private static JsonObject PositionNode(string reference, string stableId, string label, string evidence, string answer,
        bool originalMarking = false, bool reviewMarking = false)
    {
        var position = new JsonObject
        {
            ["ref"] = reference,
            ["stableId"] = stableId,
            ["printedLabel"] = Fact(label, evidence),
            ["response"] = new JsonObject
            {
                ["state"] = Fact("answered", evidence),
                ["verbatimText"] = Fact("Synthetic working for " + reference, evidence),
                ["finalAnswer"] = Fact(answer, evidence),
                ["uncertainty"] = Fact("none", evidence),
            },
        };
        if (originalMarking)
        {
            position["originalMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = reference + ".m1",
                ["value"] = Fact(1, evidence),
                ["maximum"] = Fact(2, evidence),
                ["basis"] = Fact("recorded", evidence),
                ["notation"] = Fact("1/2", evidence),
            });
        }
        if (reviewMarking)
        {
            position["reviewMarking"] = new JsonArray(new JsonObject
            {
                ["id"] = reference + ".rm1",
                ["value"] = Fact(2, evidence),
                ["maximum"] = Fact(2, evidence),
                ["basis"] = Fact("review", evidence),
            });
        }
        return position;
    }

    public static JsonObject BaseBodyWithAlignment(string stableId, string reason, string[] sources, string[] candidates)
    {
        var body = BaseBody();
        var container = FindContainer(body, stableId) ??
            throw new InvalidOperationException("fixture container not found: " + stableId);
        container["unresolvedAlignment"] = new JsonObject
        {
            ["reason"] = reason,
            ["sources"] = new JsonArray(sources.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["candidates"] = new JsonArray(candidates.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["note"] = "Synthetic unresolved alignment fixture.",
        };
        return body;
    }

    public static JsonObject BaseBodyWithQuestion6Membership()
    {
        var body = BaseBody();
        var question = FindContainer(body, "sid-b6")!;
        question["sharedMarks"] = new JsonArray(new JsonObject
        {
            ["id"] = "qb6.sm1",
            ["stableId"] = "sid-b6-1-sm1",
            ["value"] = Fact(1, EvCoarseB6_1),
            ["maximum"] = Fact(2, EvCoarseB6_1),
            ["basis"] = Fact("recorded", EvCoarseB6_1),
            ["notation"] = Fact("1/2", EvCoarseB6_1),
            ["appliesTo"] = new JsonArray("qb6.1.r1", "qb6.2.r1"),
        });
        question["scoreGroups"] = new JsonArray(new JsonObject
        {
            ["id"] = "qb6.sg1",
            ["stableId"] = "sid-b6-sg1",
            ["earned"] = Fact(1, EvCoarseB6_1),
            ["maximum"] = Fact(4, EvCoarseB6_1),
            ["basis"] = Fact("reconstructed", EvCoarseB6_1),
            ["members"] = new JsonArray("qb6.1.r1", "qb6.2.r1"),
        });
        return body;
    }

    public static JsonObject BaseBodyAfterB6Split()
    {
        var body = BaseBody();
        var question = FindContainer(body, "sid-b6")!;
        var subpart = FindContainer(body, "sid-b6-1")!;
        subpart["responsePositions"] = new JsonArray(
            SplitPositionNode("qb6.1.r1a", "sid-b6-1-r1a", "(1)", EvCropB6_1a, "8", "sid-b6-1-r1", EvCropB6_1a),
            SplitPositionNode("qb6.1.r1b", "sid-b6-1-r1b", "(1)", EvCropB6_1b, "8", "sid-b6-1-r1", EvCropB6_1b));
        question["sharedMarks"] = new JsonArray(new JsonObject
        {
            ["id"] = "qb6.sm1",
            ["stableId"] = "sid-b6-1-sm1",
            ["value"] = Fact(1, EvCropB6_1a),
            ["maximum"] = Fact(2, EvCropB6_1a),
            ["basis"] = Fact("recorded", EvCropB6_1a),
            ["notation"] = Fact("1/2", EvCropB6_1a),
            ["appliesTo"] = new JsonArray("qb6.1.r1a", "qb6.1.r1b"),
        });
        ((JsonArray)body["source"]!["evidence"]!).Add(CropEvidence(EvCropB6_1a, P4, RegionB6_1a, RegionIdB6_1a, CropDigestB6_1a, DigestP4));
        ((JsonArray)body["source"]!["evidence"]!).Add(CropEvidence(EvCropB6_1b, P4, RegionB6_1b, RegionIdB6_1b, CropDigestB6_1b, DigestP4));
        body["coverage"] = Coverage(4, 3, 8);
        return body;
    }

    public const string EvCropB6_1a = "ev-crop-6-1a";
    public const string EvCropB6_1b = "ev-crop-6-1b";
    public static readonly MatcherRegion RegionB6_1a = new(0.55, 0.60, 0.40, 0.09);
    public static readonly MatcherRegion RegionB6_1b = new(0.55, 0.70, 0.40, 0.09);
    public static readonly string RegionIdB6_1a = GuidFor("region:6-1a");
    public static readonly string RegionIdB6_1b = GuidFor("region:6-1b");
    public static readonly string CropDigestB6_1a = Sha("crop:6-1a");
    public static readonly string CropDigestB6_1b = Sha("crop:6-1b");

    private static JsonObject SplitPositionNode(string reference, string stableId, string label, string evidence, string answer,
        string lineageStableId, string lineageEvidence)
    {
        var position = PositionNode(reference, stableId, label, evidence, answer);
        position["lineage"] = new JsonObject
        {
            ["predecessors"] = new JsonArray(new JsonObject
            {
                ["kind"] = "split",
                ["stableId"] = lineageStableId,
                ["evidence"] = new JsonArray(lineageEvidence),
            }),
        };
        return position;
    }

    public static JsonObject? FindContainer(JsonObject body, string stableId)
    {
        if (body["questions"] is not JsonArray questions) return null;
        foreach (var question in questions.OfType<JsonObject>())
        {
            if (string.Equals((string?)question["stableId"], stableId, StringComparison.Ordinal)) return question;
            if (question["subparts"] is JsonArray subparts)
            {
                foreach (var subpart in subparts.OfType<JsonObject>())
                {
                    if (string.Equals((string?)subpart["stableId"], stableId, StringComparison.Ordinal)) return subpart;
                    if (subpart["responsePositions"] is JsonArray subPositions)
                        foreach (var position in subPositions.OfType<JsonObject>())
                            if (string.Equals((string?)position["stableId"], stableId, StringComparison.Ordinal)) return position;
                }
            }
            if (question["responsePositions"] is JsonArray positions)
                foreach (var position in positions.OfType<JsonObject>())
                    if (string.Equals((string?)position["stableId"], stableId, StringComparison.Ordinal)) return position;
            if (question["sharedMarks"] is JsonArray marks)
                foreach (var mark in marks.OfType<JsonObject>())
                    if (string.Equals((string?)mark["stableId"], stableId, StringComparison.Ordinal)) return mark;
            if (question["scoreGroups"] is JsonArray groups)
                foreach (var group in groups.OfType<JsonObject>())
                    if (string.Equals((string?)group["stableId"], stableId, StringComparison.Ordinal)) return group;
        }
        return null;
    }

    public static ExamRecordSubmission Submission(ExamRecordActor actor, JsonArray questions, params JsonObject[] evidence) => new()
    {
        Actor = actor,
        Questions = (JsonArray)questions.DeepClone(),
        Evidence = new JsonArray(evidence.Select(item => (JsonNode?)item.DeepClone()).ToArray()),
    };

    public static ExamRecordScope Scope(
        JsonObject body,
        string activityId = Activity,
        int baseRevision = 1,
        IReadOnlyList<ExamRecordPage>? currentPages = null,
        IEnumerable<string>? retired = null,
        IEnumerable<ExamRecordEarlierReceipt>? receipts = null,
        IEnumerable<string>? foreignRefs = null,
        IEnumerable<string>? foreignStableIds = null,
        IEnumerable<string>? expiredRefs = null,
        IEnumerable<JsonObject>? priorRevisions = null) => new()
    {
        ActivityId = activityId,
        BaseRevision = baseRevision,
        BaseBody = body,
        CurrentPages = currentPages,
        RetiredStableIds = new HashSet<string>(retired ?? Array.Empty<string>(), StringComparer.Ordinal),
        EarlierReceipts = receipts?.ToList() ?? new List<ExamRecordEarlierReceipt>(),
        ForeignLocalRefs = new HashSet<string>(foreignRefs ?? Array.Empty<string>(), StringComparer.Ordinal),
        ForeignStableIds = new HashSet<string>(foreignStableIds ?? Array.Empty<string>(), StringComparer.Ordinal),
        ExpiredLocalRefs = new HashSet<string>(expiredRefs ?? Array.Empty<string>(), StringComparer.Ordinal),
        PriorRevisions = priorRevisions?.ToList() ?? new List<JsonObject>(),
    };

    public static JsonObject Document(string heading)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ExamRecordIdentityExamples.md");
        var lines = File.ReadAllLines(path);
        var index = Array.FindIndex(lines, line => line.StartsWith("### " + heading, StringComparison.Ordinal));
        if (index < 0) throw new InvalidOperationException("example document heading not found: " + heading);
        while (index < lines.Length && lines[index].Trim() != "```json") index++;
        var start = index + 1;
        index++;
        while (index < lines.Length && lines[index].Trim() != "```") index++;
        return JsonNode.Parse(string.Join("\n", lines[start..index]))!.AsObject();
    }
}

internal sealed class QueuedMatcherStableIdSource(params string[] ids) : IExamRecordStableIdSource
{
    private readonly Queue<string> _ids = new(ids);

    public string Next() => _ids.Count > 0 ? _ids.Dequeue() : throw new InvalidOperationException("stable identifier queue exhausted");
}
