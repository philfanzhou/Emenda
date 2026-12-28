using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Emenda.Host.Services.ExamRecords;

/// <summary>Service-issued stable identifier source. Values are opaque and never derived from paper facts.</summary>
public interface IExamRecordStableIdSource
{
    string Next();
}

public sealed class ExamRecordStableIdSource : IExamRecordStableIdSource
{
    public string Next() => "sid-" + Guid.NewGuid().ToString("N");
}

internal static class ExamRecordJson
{
    private static readonly HashSet<string> ChildContainerKeys = new(StringComparer.Ordinal)
    {
        "subparts", "responsePositions", "sharedMarks", "scoreGroups",
        "lineage", "unresolvedAlignment", "externalLinks",
    };

    private static readonly Regex LocalIdPattern = new("^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex Sha256Pattern = new("^[a-f0-9]{64}$", RegexOptions.Compiled);

    public static bool IsLocalId(string? value) => value is not null && LocalIdPattern.IsMatch(value);
    public static bool IsSha256(string? value) => value is not null && Sha256Pattern.IsMatch(value);

    public static string? FactString(JsonObject? container, string member)
    {
        if (container?[member] is not JsonObject fact) return null;
        return fact["value"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    public static string? StringMember(JsonObject? container, string member)
    {
        if (container?[member] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }

    public static bool TryNumber(JsonNode? node, out double result)
    {
        result = 0;
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<double>(out result)) return true;
        if (value.TryGetValue<long>(out var integer)) { result = integer; return true; }
        if (value.TryGetValue<int>(out var small)) { result = small; return true; }
        return false;
    }

    public static string PrimaryLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var trimmed = label.Trim();
        if (trimmed.StartsWith('('))
        {
            var close = trimmed.IndexOf(')');
            if (close > 0) return trimmed[..(close + 1)];
        }
        var space = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        return space > 0 ? trimmed[..space] : trimmed;
    }

    public static bool IsFact(JsonObject node) =>
        node.ContainsKey("value") && node.ContainsKey("origin") && node.ContainsKey("status") && node.ContainsKey("evidence");

    public static void CollectEvidenceIds(JsonNode? node, ICollection<string> ids)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (ChildContainerKeys.Contains(key)) continue;
                    if (key == "evidence" && value is JsonArray array)
                    {
                        foreach (var item in array)
                            if (item is JsonValue scalar && scalar.TryGetValue<string>(out var id) && id.Length > 0)
                                ids.Add(id);
                        continue;
                    }
                    CollectEvidenceIds(value, ids);
                }
                break;
            case JsonArray array:
                foreach (var item in array) CollectEvidenceIds(item, ids);
                break;
        }
    }

    public static List<JsonObject> Facts(JsonObject node)
    {
        var facts = new List<JsonObject>();
        CollectFacts(node, facts);
        return facts;
    }

    private static void CollectFacts(JsonNode? node, List<JsonObject> facts)
    {
        switch (node)
        {
            case JsonObject obj:
                if (IsFact(obj))
                {
                    facts.Add(obj);
                    return;
                }
                foreach (var (key, value) in obj)
                {
                    if (ChildContainerKeys.Contains(key)) continue;
                    CollectFacts(value, facts);
                }
                break;
            case JsonArray array:
                foreach (var item in array) CollectFacts(item, facts);
                break;
        }
    }

    public static bool HasMarks(JsonObject node) =>
        node["originalMarking"] is JsonArray original && original.Count > 0 ||
        node["reviewMarking"] is JsonArray review && review.Count > 0;

    public static bool HasVerifiedFact(JsonObject node) =>
        Facts(node).Any(fact => StringMember(fact, "status") == "verified");

    public static bool HasCorrectionFact(JsonObject node) =>
        Facts(node).Any(fact => StringMember(fact, "origin") == "correction");

    public static bool HasServiceOnlyMember(JsonObject node) =>
        node.ContainsKey("unresolvedAlignment") || node.ContainsKey("externalLinks");

    public static IReadOnlyList<string> FactEvidenceIds(JsonObject fact)
    {
        var ids = new List<string>();
        if (fact["evidence"] is JsonArray array)
            foreach (var item in array)
                if (item is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0)
                    ids.Add(id);
        if (fact["supersedes"] is JsonObject supersedes && supersedes["evidence"] is JsonArray justification)
            foreach (var item in justification)
                if (item is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0)
                    ids.Add(id);
        return ids;
    }

    public static IReadOnlyList<string> FactValues(JsonObject container, string member) =>
        container[member] is JsonArray array
            ? array.OfType<JsonObject>().Select(item => StringMember(item, "id")).Where(id => id is not null).Select(id => id!).ToList()
            : [];

    public static IEnumerable<string> MemberRefs(JsonObject container, string member) =>
        container[member] is JsonArray array
            ? array.OfType<JsonValue>().Select(item => item.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Select(s => s!)
            : [];
}

internal enum EvidenceError
{
    None,
    Invalid,
    StaleSource,
    MissingSource,
}

internal sealed record EvidenceDescriptorInfo
{
    public required string Id { get; init; }
    public required string PageId { get; init; }
    public required string SourceVersion { get; init; }
    public required string SourceDigest { get; init; }
    public required string LocatorKind { get; init; }
    public string? RegionId { get; init; }
    public string? CropDigest { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public bool Approximate { get; init; }
    public bool FromBase { get; init; }
    public bool Fresh { get; init; }
    public int? PageOrder { get; init; }
    public string? PageRole { get; init; }

    public ExamRecordEvidenceBinding ToBinding() => new(
        Id, PageId, SourceVersion, SourceDigest, LocatorKind, RegionId, CropDigest,
        X, Y, Width, Height, Approximate, Fresh);

    public string ShapeKey() => string.Join("|",
        Id, PageId, SourceVersion, SourceDigest, LocatorKind, RegionId ?? "", CropDigest ?? "",
        X.ToString("R", CultureInfo.InvariantCulture), Y.ToString("R", CultureInfo.InvariantCulture),
        Width.ToString("R", CultureInfo.InvariantCulture), Height.ToString("R", CultureInfo.InvariantCulture));

    public bool HasRegion => LocatorKind is "coarse_region" or "verified_crop";
}

internal sealed record PageBaseline(string PageId, int Order, string Digest, string? SourceVersion, string? Role);

internal static class ExamRecordEvidenceReader
{
    private static readonly HashSet<string> PageKeys = new(StringComparer.Ordinal) { "kind" };
    private static readonly HashSet<string> CoarseKeys = new(StringComparer.Ordinal) { "kind", "region" };
    private static readonly HashSet<string> CropKeys = new(StringComparer.Ordinal) { "kind", "region", "regionId", "cropDigest" };
    private static readonly HashSet<string> RegionKeys = new(StringComparer.Ordinal) { "x", "y", "width", "height" };

    public static EvidenceError TryParse(JsonObject descriptor, out EvidenceDescriptorInfo? info, out string detail)
    {
        info = null;
        detail = "";
        var id = ExamRecordJson.StringMember(descriptor, "id");
        var pageId = ExamRecordJson.StringMember(descriptor, "pageId");
        var sourceVersion = ExamRecordJson.StringMember(descriptor, "sourceVersion");
        var sourceDigest = ExamRecordJson.StringMember(descriptor, "sourceDigest");
        if (!ExamRecordJson.IsLocalId(id)) { detail = "evidence id is not a document-local identifier"; return EvidenceError.Invalid; }
        if (pageId is null || !Guid.TryParse(pageId, out _)) { detail = "evidence pageId is not a UUID"; return EvidenceError.Invalid; }
        if (string.IsNullOrEmpty(sourceVersion) || sourceVersion.Length > 128) { detail = "evidence sourceVersion is missing or too long"; return EvidenceError.Invalid; }
        if (!ExamRecordJson.IsSha256(sourceDigest)) { detail = "evidence sourceDigest is not a lower-case SHA-256"; return EvidenceError.Invalid; }
        if (descriptor["locator"] is not JsonObject locator) { detail = "evidence locator is missing"; return EvidenceError.Invalid; }
        var kind = ExamRecordJson.StringMember(locator, "kind");
        if (kind is null) { detail = "evidence locator kind is missing"; return EvidenceError.Invalid; }
        var allowed = kind switch
        {
            "page" => PageKeys,
            "coarse_region" => CoarseKeys,
            "verified_crop" => CropKeys,
            _ => null,
        };
        if (allowed is null) { detail = "evidence locator kind is unsupported"; return EvidenceError.Invalid; }
        if (locator.Any(pair => !allowed.Contains(pair.Key))) { detail = "evidence locator carries members not allowed for its kind"; return EvidenceError.Invalid; }
        double x = 0, y = 0, width = 0, height = 0;
        string? regionId = null;
        string? cropDigest = null;
        if (kind is "coarse_region" or "verified_crop")
        {
            if (locator["region"] is not JsonObject region) { detail = "evidence region is missing"; return EvidenceError.Invalid; }
            if (region.Any(pair => !RegionKeys.Contains(pair.Key))) { detail = "evidence region carries unknown members"; return EvidenceError.Invalid; }
            if (!ExamRecordJson.TryNumber(region["x"], out x) || !ExamRecordJson.TryNumber(region["y"], out y) ||
                !ExamRecordJson.TryNumber(region["width"], out width) || !ExamRecordJson.TryNumber(region["height"], out height))
            { detail = "evidence region is malformed"; return EvidenceError.Invalid; }
            if (x < 0 || x > 1 || y < 0 || y > 1 || width <= 0 || width > 1 || height <= 0 || height > 1)
            { detail = "evidence region is outside the normalized page"; return EvidenceError.Invalid; }
        }
        if (kind == "verified_crop")
        {
            regionId = ExamRecordJson.StringMember(locator, "regionId");
            cropDigest = ExamRecordJson.StringMember(locator, "cropDigest");
            if (regionId is null || !Guid.TryParse(regionId, out _)) { detail = "verified crop regionId is not a UUID"; return EvidenceError.Invalid; }
            if (!ExamRecordJson.IsSha256(cropDigest)) { detail = "verified crop cropDigest is not a lower-case SHA-256"; return EvidenceError.Invalid; }
        }
        info = new EvidenceDescriptorInfo
        {
            Id = id!,
            PageId = pageId,
            SourceVersion = sourceVersion,
            SourceDigest = sourceDigest!,
            LocatorKind = kind,
            RegionId = regionId,
            CropDigest = cropDigest,
            X = x, Y = y, Width = width, Height = height,
            Approximate = kind == "coarse_region",
            FromBase = false,
            Fresh = false,
        };
        return EvidenceError.None;
    }

    public static EvidenceDescriptorInfo WithBaseline(
        EvidenceDescriptorInfo info,
        IReadOnlyList<PageBaseline> pages,
        bool fromBase,
        bool fresh,
        out EvidenceError error,
        out string detail)
    {
        detail = "";
        var page = pages.FirstOrDefault(p => string.Equals(p.PageId, info.PageId, StringComparison.OrdinalIgnoreCase));
        if (!fromBase)
        {
            if (page is null)
            {
                error = EvidenceError.MissingSource;
                detail = "the cited page is not part of the current evidence baseline";
                return info;
            }
            if (!string.Equals(page.Digest, info.SourceDigest, StringComparison.Ordinal))
            {
                error = EvidenceError.StaleSource;
                detail = "the evidence digest does not match the current baseline page";
                return info;
            }
            if (page.SourceVersion is not null && !string.Equals(page.SourceVersion, info.SourceVersion, StringComparison.Ordinal))
            {
                error = EvidenceError.StaleSource;
                detail = "the evidence sourceVersion does not match the current baseline page";
                return info;
            }
        }
        error = EvidenceError.None;
        return info with
        {
            FromBase = fromBase,
            Fresh = fresh,
            PageOrder = page?.Order,
            PageRole = page?.Role,
        };
    }

    public static List<PageBaseline> ReadPages(JsonObject body)
    {
        var pages = new List<PageBaseline>();
        if (body["pages"] is not JsonArray array) return pages;
        foreach (var item in array.OfType<JsonObject>())
        {
            var pageId = ExamRecordJson.StringMember(item, "pageId") ?? "";
            var digest = ExamRecordJson.StringMember(item, "digest") ?? "";
            if (item["order"] is JsonValue orderValue && orderValue.TryGetValue<int>(out var order))
                pages.Add(new PageBaseline(pageId, order, digest, ExamRecordJson.StringMember(item, "sourceVersion"),
                    ExamRecordJson.StringMember(item, "role")));
        }
        return pages;
    }
}

internal sealed class BaseContainer
{
    public required ExamRecordContainerKind Kind { get; init; }
    public string? StableId { get; set; }
    public required string Ref { get; init; }
    public required JsonObject Node { get; init; }
    public required string JsonPath { get; init; }
    public string? PaperSection { get; init; }
    public string? PrintedNumber { get; init; }
    public string? PrintedPath { get; init; }
    public string? PrintedLabel { get; init; }
    public string? PrimaryLabel { get; init; }
    public BaseContainer? OwnerQuestion { get; init; }
    public BaseContainer? OwnerSubpart { get; init; }
    public required List<string> EvidenceIds { get; init; }
    public ExamRecordAlignmentReason? AlignmentReason { get; init; }
    public List<string> AlignmentSources { get; init; } = [];
    public bool DeclaredButUncaptured { get; init; }
    public bool HasAlignment => AlignmentReason is not null;

    public bool IsResponsePositionUnderQuestion(string questionStableId) =>
        Kind == ExamRecordContainerKind.ResponsePosition &&
        string.Equals(OwnerQuestion?.StableId, questionStableId, StringComparison.Ordinal);
}

internal sealed class BaseDocumentIndex
{
    public List<BaseContainer> Questions { get; } = [];
    public List<BaseContainer> Subparts { get; } = [];
    public List<BaseContainer> Positions { get; } = [];
    public List<BaseContainer> SharedMarks { get; } = [];
    public List<BaseContainer> ScoreGroups { get; } = [];
    public List<BaseContainer> All { get; } = [];
    public Dictionary<string, BaseContainer> ByStableId { get; } = new(StringComparer.Ordinal);
    public Dictionary<(ExamRecordContainerKind Kind, string Ref), BaseContainer> ByRef { get; } = new();
    public Dictionary<string, BaseContainer> ByRefAny { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, EvidenceDescriptorInfo> EvidenceById { get; } = new(StringComparer.Ordinal);
    public List<PageBaseline> BasePages { get; } = [];
    public HashSet<string> Retired { get; } = new(StringComparer.Ordinal);
}

internal static class ExamRecordBaseReader
{
    public static BaseDocumentIndex Read(ExamRecordScope scope)
    {
        var index = new BaseDocumentIndex();
        index.BasePages.AddRange(ExamRecordEvidenceReader.ReadPages(scope.BaseBody));

        if (scope.BaseBody["source"]?["evidence"] is JsonArray evidence)
        {
            foreach (var descriptor in evidence.OfType<JsonObject>())
            {
                if (ExamRecordEvidenceReader.TryParse(descriptor, out var parsed, out _) != EvidenceError.None || parsed is null)
                    continue;
                parsed = ExamRecordEvidenceReader.WithBaseline(parsed, index.BasePages, fromBase: true, fresh: false, out _, out _);
                index.EvidenceById[parsed.Id] = parsed;
            }
        }

        var questions = scope.BaseBody["questions"] as JsonArray;
        if (questions is not null)
        {
            for (var questionIndex = 0; questionIndex < questions.Count; questionIndex++)
            {
                if (questions[questionIndex] is not JsonObject question) continue;
                var questionPath = $"/questions/{questionIndex}";
                var questionContainer = ReadContainer(index, ExamRecordContainerKind.Question, question, questionPath, null, null);
                if (questionContainer is null) continue;
                index.Questions.Add(questionContainer);
                index.All.Add(questionContainer);

                if (question["subparts"] is JsonArray subparts)
                {
                    for (var subpartIndex = 0; subpartIndex < subparts.Count; subpartIndex++)
                    {
                        if (subparts[subpartIndex] is not JsonObject subpart) continue;
                        var subpartPath = $"{questionPath}/subparts/{subpartIndex}";
                        var subpartContainer = ReadContainer(index, ExamRecordContainerKind.Subpart, subpart, subpartPath,
                            questionContainer, null);
                        if (subpartContainer is null) continue;
                        index.Subparts.Add(subpartContainer);
                        index.All.Add(subpartContainer);
                        ReadPositions(index, subpart["responsePositions"], $"{subpartPath}/responsePositions",
                            questionContainer, subpartContainer);
                    }
                }
                ReadPositions(index, question["responsePositions"], $"{questionPath}/responsePositions",
                    questionContainer, null);

                if (question["sharedMarks"] is JsonArray sharedMarks)
                {
                    for (var markIndex = 0; markIndex < sharedMarks.Count; markIndex++)
                    {
                        if (sharedMarks[markIndex] is not JsonObject mark) continue;
                        var container = ReadContainer(index, ExamRecordContainerKind.SharedMark, mark,
                            $"{questionPath}/sharedMarks/{markIndex}", questionContainer, null);
                        if (container is null) continue;
                        index.SharedMarks.Add(container);
                        index.All.Add(container);
                    }
                }
                if (question["scoreGroups"] is JsonArray scoreGroups)
                {
                    for (var groupIndex = 0; groupIndex < scoreGroups.Count; groupIndex++)
                    {
                        if (scoreGroups[groupIndex] is not JsonObject group) continue;
                        var container = ReadContainer(index, ExamRecordContainerKind.ScoreGroup, group,
                            $"{questionPath}/scoreGroups/{groupIndex}", questionContainer, null);
                        if (container is null) continue;
                        index.ScoreGroups.Add(container);
                        index.All.Add(container);
                    }
                }
            }
        }

        // Retired identifiers are never reissued: explicit history, lineage predecessors and
        // containers from prior revisions that are no longer present in the base snapshot.
        foreach (var stableId in scope.RetiredStableIds) index.Retired.Add(stableId);
        foreach (var container in index.All)
        {
            if (container.Node["lineage"] is JsonObject lineage && lineage["predecessors"] is JsonArray predecessors)
                foreach (var link in predecessors.OfType<JsonObject>())
                    if (ExamRecordJson.StringMember(link, "stableId") is { Length: > 0 } predecessor)
                        index.Retired.Add(predecessor);
        }
        foreach (var prior in scope.PriorRevisions) CollectPriorStableIds(prior, index);

        return index;
    }

    private static void CollectPriorStableIds(JsonObject body, BaseDocumentIndex index)
    {
        if (body["questions"] is not JsonArray questions) return;
        foreach (var question in questions.OfType<JsonObject>())
        {
            CollectStableId(question, index);
            if (question["subparts"] is JsonArray subparts)
                foreach (var subpart in subparts.OfType<JsonObject>())
                {
                    CollectStableId(subpart, index);
                    if (subpart["responsePositions"] is JsonArray subPositions)
                        foreach (var position in subPositions.OfType<JsonObject>()) CollectStableId(position, index);
                }
            if (question["responsePositions"] is JsonArray positions)
                foreach (var position in positions.OfType<JsonObject>()) CollectStableId(position, index);
            if (question["sharedMarks"] is JsonArray marks)
                foreach (var mark in marks.OfType<JsonObject>()) CollectStableId(mark, index);
            if (question["scoreGroups"] is JsonArray groups)
                foreach (var group in groups.OfType<JsonObject>()) CollectStableId(group, index);
        }
    }

    private static void CollectStableId(JsonObject node, BaseDocumentIndex index)
    {
        var stableId = ExamRecordJson.StringMember(node, "stableId");
        if (stableId is null) return;
        if (!index.ByStableId.ContainsKey(stableId)) index.Retired.Add(stableId);
    }

    private static void ReadPositions(BaseDocumentIndex index, JsonNode? positions, string path,
        BaseContainer question, BaseContainer? subpart)
    {
        if (positions is not JsonArray array) return;
        for (var positionIndex = 0; positionIndex < array.Count; positionIndex++)
        {
            if (array[positionIndex] is not JsonObject position) continue;
            var container = ReadContainer(index, ExamRecordContainerKind.ResponsePosition, position,
                $"{path}/{positionIndex}", question, subpart);
            if (container is null) continue;
            index.Positions.Add(container);
            index.All.Add(container);
        }
    }

    private static BaseContainer? ReadContainer(BaseDocumentIndex index, ExamRecordContainerKind kind,
        JsonObject node, string jsonPath, BaseContainer? question, BaseContainer? subpart)
    {
        var localId = kind is ExamRecordContainerKind.SharedMark or ExamRecordContainerKind.ScoreGroup
            ? ExamRecordJson.StringMember(node, "id")
            : ExamRecordJson.StringMember(node, "ref");
        if (localId is null) return null;
        var stableId = ExamRecordJson.StringMember(node, "stableId");
        var evidenceIds = new List<string>();
        ExamRecordJson.CollectEvidenceIds(node, evidenceIds);
        evidenceIds = evidenceIds.Distinct(StringComparer.Ordinal).ToList();

        ExamRecordAlignmentReason? alignmentReason = null;
        var alignmentSources = new List<string>();
        if (node["unresolvedAlignment"] is JsonObject alignment)
        {
            alignmentReason = ParseAlignmentReason(ExamRecordJson.StringMember(alignment, "reason"));
            if (alignment["sources"] is JsonArray sources)
                foreach (var source in sources)
                    if (source is JsonValue value && value.TryGetValue<string>(out var sourceId))
                        alignmentSources.Add(sourceId);
            foreach (var sourceId in alignmentSources)
                if (!evidenceIds.Contains(sourceId)) evidenceIds.Add(sourceId);
        }

        var declaredUncaptured = kind switch
        {
            ExamRecordContainerKind.ResponsePosition =>
                node["response"] is not JsonObject response || response.Count == 0,
            ExamRecordContainerKind.Question =>
                ExamRecordJson.FactString(node, "paperSection") is null &&
                ExamRecordJson.FactString(node, "printedNumber") is null &&
                ExamRecordJson.FactString(node, "statement") is null &&
                ExamRecordJson.FactString(node, "referenceAnswer") is null &&
                node["maximumScore"] is null &&
                (node["responsePositions"] is not JsonArray p || p.Count == 0) &&
                (node["subparts"] is not JsonArray s || s.Count == 0),
            ExamRecordContainerKind.Subpart =>
                ExamRecordJson.FactString(node, "statement") is null &&
                ExamRecordJson.FactString(node, "referenceAnswer") is null &&
                node["maximumScore"] is null &&
                (node["responsePositions"] is not JsonArray sp || sp.Count == 0),
            _ => false,
        };

        var printedLabel = ExamRecordJson.FactString(node, "printedLabel");
        var container = new BaseContainer
        {
            Kind = kind,
            StableId = stableId,
            Ref = localId,
            Node = node,
            JsonPath = jsonPath,
            PaperSection = ExamRecordJson.FactString(node, "paperSection"),
            PrintedNumber = ExamRecordJson.FactString(node, "printedNumber"),
            PrintedPath = ExamRecordJson.FactString(node, "printedPath"),
            PrintedLabel = printedLabel,
            PrimaryLabel = printedLabel is null ? null : ExamRecordJson.PrimaryLabel(printedLabel),
            OwnerQuestion = question,
            OwnerSubpart = subpart,
            EvidenceIds = evidenceIds,
            AlignmentReason = alignmentReason,
            AlignmentSources = alignmentSources,
            DeclaredButUncaptured = declaredUncaptured,
        };
        if (stableId is not null) index.ByStableId.TryAdd(stableId, container);
        index.ByRef.TryAdd((kind, localId), container);
        index.ByRefAny.TryAdd(localId, container);
        return container;
    }

    public static ExamRecordAlignmentReason ParseAlignmentReason(string? reason) => reason switch
    {
        "repeated_number" => ExamRecordAlignmentReason.RepeatedNumber,
        "continuation" => ExamRecordAlignmentReason.Continuation,
        "distant_answer_card" => ExamRecordAlignmentReason.DistantAnswerCard,
        "competing_boundaries" => ExamRecordAlignmentReason.CompetingBoundaries,
        "missing_source" => ExamRecordAlignmentReason.MissingSource,
        _ => ExamRecordAlignmentReason.Other,
    };
}
