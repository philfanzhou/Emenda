using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Emenda.Host.Services.Records;

/// <summary>
/// Shared deterministic checks over an authorized evidence snapshot and a proposed change.
/// Validation returns field-level findings in the versioned wire diagnostic shape, computes the four
/// independent declared-inventory coverage slices and reconciles scores. Findings never remove or
/// rewrite recorded facts; coverage and reconciliation are read-only and deterministic.
/// </summary>
public static partial class ExamRecordValidator
{
    private static readonly Regex LocalIdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex Sha256Pattern = new(@"^[a-f0-9]{64}$", RegexOptions.Compiled);
    private static readonly Regex ExtensionKeyPattern = new(@"^[a-z0-9]+(\.[a-z0-9-]+)+$", RegexOptions.Compiled);
    private static readonly Regex ImageRefPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$", RegexOptions.Compiled);

    private static readonly HashSet<string> BannedIdentityKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "actor", "actorId", "teacherId", "reviewerId", "accountId", "student", "studentId",
        "learner", "learnerId", "grantId", "caller", "examId", "subject", "subjectId", "operation",
    };

    private static readonly HashSet<string> FactMembers = new(StringComparer.Ordinal)
    {
        "value", "origin", "status", "evidence", "recordedBy", "recordedAt", "note", "supersedes",
    };

    private static readonly string[] DeltaMembers = ["recordContext", "evidence", "questions"];

    private static readonly string[] TrackedAlignmentFields =
    [
        "originalMarking", "reviewMarking", "sharedMarks", "scoreGroups", "maximumScore",
        "value", "maximum", "earned", "basis", "members", "appliesTo", "lineage",
    ];

    private static readonly Dictionary<string, ShapeDef> Shapes = BuildShapes();

    private sealed record ShapeDef(HashSet<string> Allowed, Dictionary<string, string> Children);

    /// <summary>Computes the four independent declared-inventory coverage slices for a snapshot.</summary>
    public static ExamRecordCoverage ComputeCoverage(JsonObject snapshot, ExamRecordValidationContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ExamRecordCoverageAnalyzer.Compute(snapshot, context);
    }

    /// <summary>Computes the deterministic score reconciliation for a snapshot.</summary>
    public static ExamRecordReconciliation Reconcile(JsonObject snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ExamRecordScoreAnalyzer.Analyze(snapshot, new List<ExamRecordRuleHit>());
    }

    /// <summary>
    /// Validates a complete proposed snapshot against an optional authorized baseline. Every finding
    /// carries the catalogue version and digest; coverage and reconciliation are always returned.
    /// </summary>
    public static ExamRecordValidationResult Validate(JsonObject? baseline, JsonObject proposed, ExamRecordValidationContext? context = null) =>
        ValidateSnapshot(baseline, proposed, context, retainHistoricalSources: false);

    // Only the merge path has already checked all incoming citations (including read-base IDs).
    internal static ExamRecordValidationResult ValidateSnapshot(JsonObject? baseline, JsonObject proposed,
        ExamRecordValidationContext? context, bool retainHistoricalSources)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        context ??= ExamRecordValidationContext.Empty;
        var hits = new List<ExamRecordRuleHit>();
        if (ExamRecordJson.Int(proposed["formatVersion"]) != 1)
        {
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnsupportedFormatVersion, "/formatVersion"));
            return RejectedFormatResult(hits);
        }

        Walk(proposed, "", "root", hits);
        var baselineInfo = BuildBaselineInfo(baseline);
        var declaredPages = IndexPages(proposed);
        var evidence = ValidateEvidence(
            ExamRecordJson.Obj(proposed["source"])?["evidence"],
            "/source/evidence",
            declaredPages,
            context,
            hits,
            retainHistoricalSources ? baseline?["source"]?["evidence"] as JsonArray : null);
        foreach (var (factPointer, fact) in AllFacts(proposed, ""))
            InspectFact(fact, factPointer, evidence.Ids, baselineInfo, context, hits);
        ValidateRecordContext(proposed, hits);

        var containers = new List<Container>();
        var scopes = CollectQuestions(proposed, "", containers);
        ValidateSnapshotContainers(baselineInfo, proposed, scopes, containers, evidence, context, hits);

        var coverage = ExamRecordCoverageAnalyzer.Compute(proposed, context);
        AddCoverageHits(proposed, coverage, hits);
        var pendingItems = BuildPendingItems(coverage, containers);
        var reconciliation = ExamRecordScoreAnalyzer.Analyze(proposed, hits, "");
        var findings = ToFindings(hits, proposed, "");
        var outcome = OutcomeOf(findings);
        return new ExamRecordValidationResult(
            ExamRecordRuleCatalogue.Version,
            ExamRecordRuleCatalogue.Digest,
            outcome != ExamRecordOutcome.Rejected,
            outcome,
            findings,
            coverage,
            reconciliation,
            pendingItems);
    }

    private static ExamRecordValidationResult RejectedFormatResult(List<ExamRecordRuleHit> hits)
    {
        var emptySlice = new ExamRecordCoverageSlice(0, 0, Array.Empty<ExamRecordCoverageGap>());
        var coverage = new ExamRecordCoverage(ExamRecordCoverageAnalyzer.DeclaredInventory, emptySlice, emptySlice, emptySlice, emptySlice);
        var reconciliation = new ExamRecordReconciliation(
            "unknown",
            Array.Empty<ExamRecordQuestionReconciliation>(),
            Array.Empty<ExamRecordSectionReconciliation>(),
            new ExamRecordScoreSummary(null, null, false, false, 0, 0));
        return new ExamRecordValidationResult(
            ExamRecordRuleCatalogue.Version,
            ExamRecordRuleCatalogue.Digest,
            false,
            ExamRecordOutcome.Rejected,
            ToFindings(hits, new JsonObject(), ""),
            coverage,
            reconciliation,
            Array.Empty<ExamRecordPendingItem>());
    }

    private static string OutcomeOf(IReadOnlyList<ExamRecordFinding> findings)
    {
        if (findings.Any(finding => finding.Severity == ExamRecordSeverity.Error))
            return ExamRecordOutcome.Rejected;
        if (findings.Any(finding => finding.Severity == ExamRecordSeverity.Warning))
            return ExamRecordOutcome.AcceptedWithGaps;
        return ExamRecordOutcome.Accepted;
    }

    private static List<ExamRecordFinding> ToFindings(List<ExamRecordRuleHit> hits, JsonNode root, string prefix)
    {
        var seen = new HashSet<(string Code, string Pointer)>();
        var findings = new List<ExamRecordFinding>();
        foreach (var hit in hits)
        {
            if (!seen.Add((hit.Code, hit.Pointer)))
                continue;
            var location = hit.Location ?? LocationFor(root, hit.Pointer, prefix);
            findings.Add(ExamRecordFinding.FromRule(hit.Code, hit.Pointer, location, hit.Details));
        }
        findings.Sort((left, right) =>
        {
            var pointerOrder = string.CompareOrdinal(left.Pointer, right.Pointer);
            return pointerOrder != 0 ? pointerOrder : string.CompareOrdinal(left.Code, right.Code);
        });
        return findings;
    }

    private static ExamRecordFindingLocation? LocationFor(JsonNode root, string pointer, string prefix)
    {
        var relative = pointer;
        if (!string.IsNullOrEmpty(prefix))
        {
            if (relative == prefix)
                relative = "";
            else if (relative.StartsWith(prefix + "/", StringComparison.Ordinal))
                relative = relative[prefix.Length..];
        }
        if (relative is "" or "/")
            return null;
        var tokens = relative.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))
            .ToArray();
        JsonNode? current = root;
        string? container = null;
        JsonObject? descriptor = null;
        foreach (var token in tokens)
        {
            current = current switch
            {
                JsonObject obj => obj.TryGetPropertyValue(token, out var property) ? property : null,
                JsonArray array when int.TryParse(token, out var index) && index >= 0 && index < array.Count => array[index],
                _ => null,
            };
            if (current is not JsonObject objectNode)
                continue;
            if (objectNode.ContainsKey("sourceDigest") && objectNode.ContainsKey("locator"))
                descriptor = objectNode;
            if (ExamRecordJson.Str(objectNode["stableId"]) is { } stableId)
                container = stableId;
            else if (!objectNode.ContainsKey("role") && ExamRecordJson.Str(objectNode["ref"]) is { } localRef)
                container = localRef;
            else if (objectNode.ContainsKey("appliesTo") || objectNode.ContainsKey("members"))
            {
                if (ExamRecordJson.Str(objectNode["id"]) is { } localId)
                    container = localId;
            }
        }
        if (descriptor is not null)
        {
            var pageId = ExamRecordJson.Str(descriptor["pageId"]);
            var evidenceId = ExamRecordJson.Str(descriptor["id"]);
            return pageId is null && evidenceId is null
                ? null
                : new ExamRecordFindingLocation(PageId: pageId, EvidenceId: evidenceId);
        }
        return container is null ? null : new ExamRecordFindingLocation(Container: container);
    }

    private static Dictionary<string, object?> Details(params (string Key, object? Value)[] pairs)
    {
        var details = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
            details[key] = value;
        return details;
    }

    private static List<string> StringArray(JsonNode? node)
    {
        var values = new List<string>();
        if (ExamRecordJson.Arr(node) is { } array)
        {
            foreach (var item in array)
            {
                if (ExamRecordJson.Str(item) is { } text)
                    values.Add(text);
            }
        }
        return values;
    }


    private static Dictionary<string, ShapeDef> BuildShapes()
    {
        static ShapeDef Def(string[] allowed, params (string Key, string Shape)[] children)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, shape) in children)
                map[key] = shape;
            return new ShapeDef(new HashSet<string>(allowed, StringComparer.Ordinal), map);
        }

        var responseFacts = new[] { "state", "verbatimText", "normalizedText", "process", "finalAnswer", "marginNote", "uncertainty", "uncertaintyNote" };
        var responseChildren = responseFacts.Select(field => (field, "fact"))
            .Append(("images", "imageRef"))
            .Append(("missingEvidence", "fact"))
            .ToArray();
        var recordContextFacts = new[] { "stage", "independence", "help", "attemptCount", "performanceTime", "reviewOrigin", "markOrigin", "scoreStatus", "confirmationScope" };
        return new Dictionary<string, ShapeDef>(StringComparer.Ordinal)
        {
            ["root"] = Def(
                ["formatVersion", "rules", "guidance", "source", "coverage", "pages", "questions", "extensions"],
                ("rules", "rules"), ("guidance", "guidance"), ("source", "source"), ("coverage", "coverage"), ("pages", "page"), ("questions", "question")),
            ["delta"] = Def(
                ["recordContext", "evidence", "questions"],
                ("recordContext", "recordContext"), ("evidence", "evidenceDescriptor"), ("questions", "question")),
            ["rules"] = Def(["version", "digest"]),
            ["guidance"] = Def(["name", "version", "digest"]),
            ["source"] = Def(
                ["recordContext", "times", "evidence"],
                ("recordContext", "recordContext"), ("times", "times"), ("evidence", "evidenceDescriptor")),
            ["recordContext"] = Def(recordContextFacts, recordContextFacts.Select(field => (field, "fact")).ToArray()),
            ["times"] = Def(["examDate", "markingTime", "analysisTime", "persistenceTime"]),
            ["evidenceDescriptor"] = Def(["id", "pageId", "sourceVersion", "sourceDigest", "locator", "note"], ("locator", "locator")),
            ["region"] = Def(["x", "y", "width", "height"]),
            ["page"] = Def(["pageId", "order", "digest", "sourceVersion", "role", "width", "height"]),
            ["question"] = Def(
                ["ref", "stableId", "lineage", "unresolvedAlignment", "externalLinks", "paperSection", "printedNumber", "statement", "referenceAnswer", "maximumScore", "responsePositions", "subparts", "originalMarking", "reviewMarking", "sharedMarks", "scoreGroups", "observations"],
                ("lineage", "lineage"), ("unresolvedAlignment", "unresolvedAlignment"), ("externalLinks", "fact"),
                ("paperSection", "fact"), ("printedNumber", "fact"), ("statement", "fact"), ("referenceAnswer", "fact"), ("maximumScore", "fact"),
                ("responsePositions", "responsePosition"), ("subparts", "subpart"),
                ("originalMarking", "mark"), ("reviewMarking", "mark"), ("sharedMarks", "sharedMark"), ("scoreGroups", "scoreGroup"), ("observations", "observation")),
            ["subpart"] = Def(
                ["ref", "stableId", "lineage", "unresolvedAlignment", "externalLinks", "printedPath", "statement", "referenceAnswer", "maximumScore", "responsePositions", "originalMarking", "reviewMarking", "observations"],
                ("lineage", "lineage"), ("unresolvedAlignment", "unresolvedAlignment"), ("externalLinks", "fact"),
                ("printedPath", "fact"), ("statement", "fact"), ("referenceAnswer", "fact"), ("maximumScore", "fact"),
                ("responsePositions", "responsePosition"), ("originalMarking", "mark"), ("reviewMarking", "mark"), ("observations", "observation")),
            ["responsePosition"] = Def(
                ["ref", "stableId", "lineage", "unresolvedAlignment", "externalLinks", "printedLabel", "response", "originalMarking", "reviewMarking", "observations"],
                ("lineage", "lineage"), ("unresolvedAlignment", "unresolvedAlignment"), ("externalLinks", "fact"),
                ("printedLabel", "fact"), ("response", "responseContent"), ("originalMarking", "mark"), ("reviewMarking", "mark"), ("observations", "observation")),
            ["responseContent"] = Def(
                ["state", "verbatimText", "normalizedText", "process", "finalAnswer", "marginNote", "images", "uncertainty", "uncertaintyNote", "missingEvidence"],
                responseChildren),
            ["imageRef"] = Def(["ref", "digest", "mediaType", "evidence", "description"]),
            ["mark"] = Def(["id", "value", "maximum", "basis", "notation"], ("value", "fact"), ("maximum", "fact"), ("basis", "fact"), ("notation", "fact")),
            ["sharedMark"] = Def(
                ["id", "stableId", "lineage", "unresolvedAlignment", "externalLinks", "value", "maximum", "basis", "notation", "appliesTo"],
                ("lineage", "lineage"), ("unresolvedAlignment", "unresolvedAlignment"), ("externalLinks", "fact"),
                ("value", "fact"), ("maximum", "fact"), ("basis", "fact"), ("notation", "fact")),
            ["scoreGroup"] = Def(
                ["id", "stableId", "lineage", "unresolvedAlignment", "externalLinks", "members", "earned", "maximum", "basis"],
                ("lineage", "lineage"), ("unresolvedAlignment", "unresolvedAlignment"), ("externalLinks", "fact"),
                ("earned", "fact"), ("maximum", "fact"), ("basis", "fact")),
            ["observation"] = Def(["id", "kind", "text"], ("kind", "fact"), ("text", "fact")),
            ["lineage"] = Def(["predecessors", "note"], ("predecessors", "predecessorLink")),
            ["predecessorLink"] = Def(["kind", "stableId", "evidence"]),
            ["unresolvedAlignment"] = Def(["reason", "sources", "candidates", "note"]),
            ["fact"] = Def(["value", "origin", "status", "evidence", "recordedBy", "recordedAt", "note", "supersedes"], ("recordedBy", "actorRef"), ("supersedes", "supersedes")),
            ["actorRef"] = Def(["role", "ref"]),
            ["supersedes"] = Def(["path", "evidence", "previousValue", "note"]),
            ["externalTarget"] = Def(["kind", "targetId", "targetVersion"]),
            ["performanceTimeValue"] = Def(["seconds", "precision"]),
            ["empty"] = Def([]),
            ["coverage"] = Def(
                ["basis", "pages", "questions", "answerAreas", "evaluation"],
                ("pages", "coverageSlice"), ("questions", "coverageSlice"), ("answerAreas", "coverageSlice"), ("evaluation", "coverageSlice")),
            ["coverageSlice"] = Def(["total", "covered", "gaps"], ("gaps", "coverageGap")),
            ["coverageGap"] = Def(["kind", "count", "note"]),
            ["locator"] = Def(["kind"]),
        };
    }

    private static void Walk(JsonNode? node, string pointer, string shape, List<ExamRecordRuleHit> hits)
    {
        if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                var element = array[index];
                var elementPointer = ExamRecordJson.Pointer(pointer, index);
                if (element is null)
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.NullNotAllowedForField, elementPointer));
                else
                    Walk(element, elementPointer, shape, hits);
            }
            return;
        }
        if (node is JsonObject obj)
            WalkObject(obj, pointer, shape, hits);
    }

    private static void WalkOpen(JsonNode? node, string pointer, List<ExamRecordRuleHit> hits)
    {
        switch (node)
        {
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    var element = array[index];
                    var elementPointer = ExamRecordJson.Pointer(pointer, index);
                    if (element is null)
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.NullNotAllowedForField, elementPointer));
                    else
                        WalkOpen(element, elementPointer, hits);
                }
                break;
            case JsonObject obj:
                foreach (var property in obj)
                {
                    var childPointer = ExamRecordJson.Pointer(pointer, property.Key);
                    if (BannedIdentityKeys.Contains(property.Key))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForbiddenIdentityMember, childPointer));
                        continue;
                    }
                    if (property.Value is null)
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.NullNotAllowedForField, childPointer));
                        continue;
                    }
                    WalkOpen(property.Value, childPointer, hits);
                }
                break;
        }
    }

    private static void WalkObject(JsonObject obj, string pointer, string shape, List<ExamRecordRuleHit> hits)
    {
        if (shape == "any")
        {
            WalkOpen(obj, pointer, hits);
            return;
        }
        if (shape == "locator")
        {
            var kind = ExamRecordJson.Str(obj["kind"]);
            var allowed = kind switch
            {
                "coarse_region" => new HashSet<string>(["kind", "region"], StringComparer.Ordinal),
                "verified_crop" => new HashSet<string>(["kind", "region", "regionId", "cropDigest"], StringComparer.Ordinal),
                _ => new HashSet<string>(["kind"], StringComparer.Ordinal),
            };
            foreach (var property in obj)
            {
                var childPointer = ExamRecordJson.Pointer(pointer, property.Key);
                if (BannedIdentityKeys.Contains(property.Key))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForbiddenIdentityMember, childPointer));
                    continue;
                }
                if (property.Value is null)
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.NullNotAllowedForField, childPointer));
                    continue;
                }
                if (!allowed.Contains(property.Key))
                {
                    if (kind == "coarse_region")
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CoarseLocatorNotACrop, childPointer, Details: Details(("member", property.Key))));
                    else
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownMemberNotNamespaced, childPointer, Details: Details(("member", property.Key))));
                    continue;
                }
                if (property.Key == "region")
                    Walk(property.Value, childPointer, "region", hits);
            }
            return;
        }
        if (shape == "fact")
        {
            foreach (var property in obj)
            {
                var childPointer = ExamRecordJson.Pointer(pointer, property.Key);
                if (BannedIdentityKeys.Contains(property.Key))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForbiddenIdentityMember, childPointer));
                    continue;
                }
                if (property.Value is null)
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.NullNotAllowedForField, childPointer));
                    continue;
                }
                if (property.Key == "recordedBy")
                {
                    Walk(property.Value, childPointer, "actorRef", hits);
                    continue;
                }
                if (property.Key == "supersedes")
                {
                    Walk(property.Value, childPointer, "supersedes", hits);
                    continue;
                }
                if (property.Key == "value")
                {
                    if (property.Value is JsonObject valueObject)
                    {
                        if (valueObject.ContainsKey("targetId") || valueObject.ContainsKey("kind"))
                            Walk(valueObject, childPointer, "externalTarget", hits);
                        else if (valueObject.ContainsKey("seconds") || valueObject.ContainsKey("precision"))
                            Walk(valueObject, childPointer, "performanceTimeValue", hits);
                        else
                            Walk(valueObject, childPointer, "empty", hits);
                    }
                    else if (property.Value is JsonArray)
                        WalkOpen(property.Value, childPointer, hits);
                    continue;
                }
                if (!FactMembers.Contains(property.Key))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownMemberNotNamespaced, childPointer, Details: Details(("member", property.Key))));
                    continue;
                }
            }
            return;
        }
        if (!Shapes.TryGetValue(shape, out var definition))
        {
            WalkOpen(obj, pointer, hits);
            return;
        }
        foreach (var property in obj)
        {
            var childPointer = ExamRecordJson.Pointer(pointer, property.Key);
            if (shape == "root" && property.Key == "extensions" && property.Value is not null)
            {
                if (property.Value is JsonObject extensions)
                {
                    foreach (var extension in extensions)
                    {
                        if (!ExtensionKeyPattern.IsMatch(extension.Key))
                            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownMemberNotNamespaced, ExamRecordJson.Pointer(childPointer, extension.Key), Details: Details(("member", extension.Key))));
                    }
                }
                continue;
            }
            if (BannedIdentityKeys.Contains(property.Key))
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForbiddenIdentityMember, childPointer));
                continue;
            }
            if (property.Value is null)
            {
                if (shape == "root" && property.Key == "guidance")
                    continue;
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.NullNotAllowedForField, childPointer));
                continue;
            }
            if (!definition.Allowed.Contains(property.Key))
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownMemberNotNamespaced, childPointer, Details: Details(("member", property.Key))));
                continue;
            }
            var childShape = definition.Children.GetValueOrDefault(property.Key);
            if (childShape is null)
                WalkOpen(property.Value, childPointer, hits);
            else
                Walk(property.Value, childPointer, childShape, hits);
        }
    }

    private static IEnumerable<(string Pointer, JsonObject Fact)> AllFacts(JsonNode? root, string prefix)
    {
        var stack = new Stack<(JsonNode? Node, string Pointer)>();
        stack.Push((root, prefix));
        while (stack.Count > 0)
        {
            var (node, pointer) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    if (obj.ContainsKey("origin"))
                    {
                        yield return (pointer.Length == 0 ? "/" : pointer, obj);
                        continue;
                    }
                    foreach (var property in obj.Reverse())
                    {
                        if (property.Key is "extensions" or "previousValue")
                            continue;
                        stack.Push((property.Value, ExamRecordJson.Pointer(pointer, property.Key)));
                    }
                    break;
                case JsonArray array:
                    for (var index = array.Count - 1; index >= 0; index--)
                        stack.Push((array[index], ExamRecordJson.Pointer(pointer, index)));
                    break;
            }
        }
    }

    private sealed class BaselineInfo
    {
        internal JsonObject? Document { get; init; }
        internal Dictionary<Guid, JsonObject> Pages { get; init; } = new();
        internal HashSet<string> EvidenceIds { get; init; } = new(StringComparer.Ordinal);
        internal HashSet<string> StableIds { get; init; } = new(StringComparer.Ordinal);
        internal HashSet<string> RetiredStableIds { get; init; } = new(StringComparer.Ordinal);
        internal List<Container> Containers { get; init; } = new();
        internal List<QuestionScope> Scopes { get; init; } = new();
        internal Dictionary<string, Container> ByStableId { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed class EvidenceInfo
    {
        internal HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, EvidenceRecord> ById { get; } = new(StringComparer.Ordinal);
    }

    private sealed record EvidenceRecord(
        string Id,
        string Pointer,
        string? PageId,
        string? LocatorKind,
        Guid? RegionId,
        string? CropDigest);

    private static BaselineInfo BuildBaselineInfo(JsonObject? baseline)
    {
        if (baseline is null)
            return new BaselineInfo();
        var pages = IndexPages(baseline);
        var evidenceIds = new HashSet<string>(StringComparer.Ordinal);
        if (ExamRecordJson.Arr(baseline["source"]?["evidence"]) is { } evidence)
        {
            foreach (var node in evidence)
            {
                if (ExamRecordJson.Obj(node) is { } descriptor && ExamRecordJson.Str(descriptor["id"]) is { } id)
                    evidenceIds.Add(id);
            }
        }
        var containers = new List<Container>();
        var scopes = CollectQuestions(baseline, "", containers);
        var stableIds = new HashSet<string>(StringComparer.Ordinal);
        var byStableId = new Dictionary<string, Container>(StringComparer.Ordinal);
        var retired = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in containers)
        {
            if (container.StableId is { } stableId)
            {
                stableIds.Add(stableId);
                byStableId.TryAdd(stableId, container);
            }
            foreach (var predecessor in PredecessorStableIds(container.Node))
                retired.Add(predecessor);
        }
        return new BaselineInfo
        {
            Document = baseline,
            Pages = pages,
            EvidenceIds = evidenceIds,
            StableIds = stableIds,
            RetiredStableIds = retired,
            Containers = containers,
            Scopes = scopes,
            ByStableId = byStableId,
        };
    }

    private static Dictionary<Guid, JsonObject> IndexPages(JsonObject document)
    {
        var pages = new Dictionary<Guid, JsonObject>();
        if (ExamRecordJson.Arr(document["pages"]) is { } array)
        {
            foreach (var node in array)
            {
                if (ExamRecordJson.Obj(node) is { } page
                    && ExamRecordJson.Str(page["pageId"]) is { } pageId
                    && Guid.TryParse(pageId, out var guid))
                    pages.TryAdd(guid, page);
            }
        }
        return pages;
    }

    private static IEnumerable<string> PredecessorStableIds(JsonObject container)
    {
        if (ExamRecordJson.Obj(container["lineage"]) is not { } lineage)
            yield break;
        if (ExamRecordJson.Arr(lineage["predecessors"]) is not { } predecessors)
            yield break;
        foreach (var link in predecessors)
        {
            if (ExamRecordJson.Obj(link) is { } linkObject && ExamRecordJson.Str(linkObject["stableId"]) is { } stableId)
                yield return stableId;
        }
    }

    private static EvidenceInfo ValidateEvidence(
        JsonNode? evidenceNode,
        string arrayPointer,
        Dictionary<Guid, JsonObject> declaredPages,
        ExamRecordValidationContext context,
        List<ExamRecordRuleHit> hits,
        JsonArray? archived = null)
    {
        var info = new EvidenceInfo();
        if (ExamRecordJson.Arr(evidenceNode) is not { } array)
            return info;
        for (var index = 0; index < array.Count; index++)
        {
            var descriptorPointer = ExamRecordJson.Pointer(arrayPointer, index);
            if (ExamRecordJson.Obj(array[index]) is not { } descriptor)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer, Details: Details(("reason", "not_an_object"))));
                continue;
            }
            var id = ExamRecordJson.Str(descriptor["id"]);
            string? validId = null;
            if (id is null || !LocalIdPattern.IsMatch(id))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer + "/id", Details: Details(("reason", id is null ? "missing_id" : "invalid_id"))));
            else if (!info.Ids.Add(id))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer + "/id", Details: Details(("reason", "duplicate_id"), ("evidenceId", id))));
            else
                validId = id;

            // Historical descriptors remain byte-for-byte attributable even after page retirement.
            // The merge appends to the evidence array and never reorders or mutates prior entries.
            var retained = archived != null && index < archived.Count && JsonNode.DeepEquals(archived[index], descriptor);
            Guid? pageGuid = null;
            var pageIdText = ExamRecordJson.Str(descriptor["pageId"]);
            if (pageIdText is null || !Guid.TryParse(pageIdText, out var parsedPage))
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer + "/pageId", Details: Details(("reason", "invalid_page_id"))));
            }
            else
            {
                pageGuid = parsedPage;
                if (!retained && context.AuthorizedPages is not null && !context.AuthorizedPages.ContainsKey(parsedPage))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForeignReference, descriptorPointer + "/pageId", Details: Details(("reason", "page_outside_authorized_scope"), ("pageId", pageIdText))));
                if (!retained && !declaredPages.ContainsKey(parsedPage))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForeignReference, descriptorPointer + "/pageId", Details: Details(("reason", "page_not_declared_or_foreign"), ("pageId", pageIdText))));
            }

            var sourceVersion = ExamRecordJson.Str(descriptor["sourceVersion"]);
            if (sourceVersion is null || sourceVersion.Length is < 1 or > 128)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer + "/sourceVersion", Details: Details(("reason", "invalid_source_version"))));
            var sourceDigest = ExamRecordJson.Str(descriptor["sourceDigest"]);
            var digestValid = sourceDigest is not null && Sha256Pattern.IsMatch(sourceDigest);
            if (!digestValid)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer + "/sourceDigest", Details: Details(("reason", "invalid_source_digest"))));

            var locator = ExamRecordJson.Obj(descriptor["locator"]);
            string? locatorKind = null;
            Guid? regionGuid = null;
            string? cropDigest = null;
            if (locator is null)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, descriptorPointer + "/locator", Details: Details(("reason", "missing_locator"))));
            }
            else
            {
                locatorKind = ExamRecordJson.Str(locator["kind"]);
                var locatorPointer = descriptorPointer + "/locator";
                if (locatorKind is "page")
                {
                    // Nothing else is required for a page locator.
                }
                else if (locatorKind is "coarse_region" or "verified_crop")
                {
                    if (ExamRecordJson.Obj(locator["region"]) is { } region)
                        ValidateRegion(region, locatorPointer + "/region", hits);
                    else
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, locatorPointer + "/region", Details: Details(("reason", "missing_region"))));
                    if (locatorKind == "verified_crop")
                    {
                        var regionIdText = ExamRecordJson.Str(locator["regionId"]);
                        if (regionIdText is null)
                            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CoarseLocatorNotACrop, locatorPointer, Details: Details(("missing", "regionId"))));
                        else if (!Guid.TryParse(regionIdText, out var parsedRegionId))
                            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, locatorPointer + "/regionId", Details: Details(("reason", "invalid_region_id"))));
                        else
                            regionGuid = parsedRegionId;
                        cropDigest = ExamRecordJson.Str(locator["cropDigest"]);
                        if (cropDigest is null)
                            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CoarseLocatorNotACrop, locatorPointer, Details: Details(("missing", "cropDigest"))));
                        else if (!Sha256Pattern.IsMatch(cropDigest))
                            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, locatorPointer + "/cropDigest", Details: Details(("reason", "invalid_crop_digest"))));
                    }
                }
                else
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, locatorPointer + "/kind", Details: Details(("reason", "invalid_locator_kind"), ("kind", locatorKind))));
                }
            }

            if (!retained && locatorKind == "verified_crop" && regionGuid is { } regionId && context.AuthorizedRegions is not null)
            {
                if (!context.AuthorizedRegions.TryGetValue(regionId, out var authorizedRegion))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleAnnotation, descriptorPointer + "/locator/regionId", Details: Details(("reason", "unknown_annotation_region"), ("regionId", regionId.ToString()))));
                }
                else if ((pageGuid is { } descriptorPage && authorizedRegion.PageId != descriptorPage)
                    || (cropDigest is not null && !string.Equals(authorizedRegion.CropDigest, cropDigest, StringComparison.Ordinal)))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleAnnotation, descriptorPointer + "/locator/cropDigest", Details: Details(("reason", "annotation_region_changed"))));
                }
            }

            if (!retained && pageGuid is { } pageGuidValue && digestValid && sourceDigest is not null)
            {
                if (declaredPages.TryGetValue(pageGuidValue, out var page))
                {
                    var pageDigest = ExamRecordJson.Str(page["digest"]);
                    if (pageDigest is not null && !string.Equals(pageDigest, sourceDigest, StringComparison.Ordinal))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleEvidence, descriptorPointer + "/sourceDigest", Details: Details(("reason", "declared_page_digest_mismatch"), ("expected", pageDigest), ("actual", sourceDigest))));
                    var pageVersion = ExamRecordJson.Str(page["sourceVersion"]);
                    if (pageVersion is not null && sourceVersion is not null && !string.Equals(pageVersion, sourceVersion, StringComparison.Ordinal))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleEvidence, descriptorPointer + "/sourceVersion", Details: Details(("reason", "declared_page_version_mismatch"), ("expected", pageVersion), ("actual", sourceVersion))));
                }
                if (context.AuthorizedPages is not null && context.AuthorizedPages.TryGetValue(pageGuidValue, out var authorized))
                {
                    if (!string.Equals(authorized.Digest, sourceDigest, StringComparison.Ordinal))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleEvidence, descriptorPointer + "/sourceDigest", Details: Details(("reason", "authorized_page_digest_mismatch"), ("expected", authorized.Digest), ("actual", sourceDigest))));
                    if (authorized.SourceVersion is not null && sourceVersion is not null && !string.Equals(authorized.SourceVersion, sourceVersion, StringComparison.Ordinal))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleEvidence, descriptorPointer + "/sourceVersion", Details: Details(("reason", "authorized_page_version_mismatch"), ("expected", authorized.SourceVersion), ("actual", sourceVersion))));
                }
            }

            if (validId is not null && !info.ById.ContainsKey(validId))
                info.ById[validId] = new EvidenceRecord(validId, descriptorPointer, pageIdText, locatorKind, regionGuid, cropDigest);
        }
        return info;
    }

    private static void ValidateRegion(JsonObject region, string pointer, List<ExamRecordRuleHit> hits)
    {
        decimal? x = null;
        decimal? y = null;
        decimal? width = null;
        decimal? height = null;
        var complete = true;
        foreach (var member in new[] { "x", "y", "width", "height" })
        {
            var value = ExamRecordJson.Num(region[member]);
            if (value is null)
            {
                complete = false;
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidEvidence, ExamRecordJson.Pointer(pointer, member), Details: Details(("reason", "invalid_region_member"))));
                continue;
            }
            switch (member)
            {
                case "x": x = value; break;
                case "y": y = value; break;
                case "width": width = value; break;
                case "height": height = value; break;
            }
        }
        if (!complete)
            return;
        if (x is < 0 or > 1)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/x", Details: Details(("reason", "outside_normalized_bounds"), ("value", x))));
        if (y is < 0 or > 1)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/y", Details: Details(("reason", "outside_normalized_bounds"), ("value", y))));
        if (width is <= 0 or > 1)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/width", Details: Details(("reason", "outside_normalized_bounds"), ("value", width))));
        if (height is <= 0 or > 1)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/height", Details: Details(("reason", "outside_normalized_bounds"), ("value", height))));
        if (x is { } xValue && width is { } widthValue && xValue + widthValue > 1)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/width", Details: Details(("reason", "region_exceeds_page_width"), ("x", xValue), ("width", widthValue))));
        if (y is { } yValue && height is { } heightValue && yValue + heightValue > 1)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/height", Details: Details(("reason", "region_exceeds_page_height"), ("y", yValue), ("height", heightValue))));
    }

    private static void InspectFact(
        JsonObject fact,
        string factPointer,
        IReadOnlySet<string> availableEvidenceIds,
        BaselineInfo baseline,
        ExamRecordValidationContext context,
        List<ExamRecordRuleHit> hits)
    {
        var origin = ExamRecordJson.FactOrigin(fact);
        var status = ExamRecordJson.FactStatus(fact);
        var role = ExamRecordJson.FactRole(fact);
        var isExternalLink = factPointer.Contains("/externalLinks/", StringComparison.Ordinal);

        if (origin == "human_confirmation" && role is not null && role != "teacher")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.FalseConfirmation, factPointer + "/recordedBy", Details: Details(("reason", "human_confirmation_requires_teacher"), ("role", role))));
        if (origin == "correction" && (role == "learner" || role == "agent" && status != "unverified"))
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.FalseConfirmation, factPointer + "/recordedBy", Details: Details(("reason", "correction_not_authorized"), ("role", role))));
        if (isExternalLink && role is not null && role != "service")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.FalseConfirmation, factPointer + "/recordedBy", Details: Details(("reason", "external_link_requires_service"), ("role", role))));

        var evidenceCount = 0;
        if (ExamRecordJson.Arr(fact["evidence"]) is { } evidenceArray)
        {
            for (var index = 0; index < evidenceArray.Count; index++)
            {
                var evidenceId = ExamRecordJson.Str(evidenceArray[index]);
                if (evidenceId is null)
                    continue;
                evidenceCount++;
                if (!availableEvidenceIds.Contains(evidenceId))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingEvidenceReference, factPointer + "/evidence/" + index, Details: Details(("evidenceId", evidenceId))));
            }
        }
        if (origin != "derivation" && evidenceCount == 0)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.FactEvidenceRequired, factPointer + "/evidence", Details: Details(("origin", origin))));

        if (origin == "correction")
        {
            if (ExamRecordJson.Obj(fact["supersedes"]) is not { } supersedes)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CorrectionRequiresSupersedes, factPointer, Details: Details(("reason", "missing_supersedes"))));
            }
            else
            {
                var supersedesPointer = factPointer + "/supersedes";
                var path = ExamRecordJson.Str(supersedes["path"]);
                var supersedesEvidence = StringArray(supersedes["evidence"]);
                if (path is null || !path.StartsWith('/') || path.Length > 512 || supersedesEvidence.Count == 0)
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CorrectionRequiresSupersedes, supersedesPointer, Details: Details(("reason", "incomplete_supersedes"), ("path", path), ("evidenceCount", supersedesEvidence.Count))));
                // A retained correction still points at the revision where it first took effect.
                // Only a newly authored correction refers to the immediately preceding body.
                if (path is not null && path.StartsWith('/') && baseline.Document is not null &&
                    !JsonNode.DeepEquals(fact, ExamRecordJson.ResolvePointer(baseline.Document, factPointer)))
                {
                    var resolved = ExamRecordJson.ResolvePointer(baseline.Document, path);
                    if (resolved is null)
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidCorrection, supersedesPointer + "/path", Details: Details(("reason", "path_missing_in_base"), ("path", path))));
                    }
                    else if (supersedes.TryGetPropertyValue("previousValue", out var previousValue) && previousValue is not null &&
                             !JsonNode.DeepEquals(previousValue, resolved) &&
                             !JsonNode.DeepEquals(previousValue, (resolved as JsonObject)?["value"]))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidCorrection, supersedesPointer + "/previousValue", Details: Details(("reason", "previous_value_mismatch"), ("path", path))));
                    }
                }
                if (ExamRecordJson.Arr(supersedes["evidence"]) is { } supersedesEvidenceArray)
                {
                    for (var index = 0; index < supersedesEvidenceArray.Count; index++)
                    {
                        var evidenceId = ExamRecordJson.Str(supersedesEvidenceArray[index]);
                        if (evidenceId is not null && !availableEvidenceIds.Contains(evidenceId))
                            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingEvidenceReference, supersedesPointer + "/evidence/" + index, Details: Details(("evidenceId", evidenceId))));
                    }
                }
            }
        }

        if (status == "verified" && origin != "derivation" && evidenceCount == 0)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.FalseCertainty, factPointer + "/status", Details: Details(("reason", "verified_without_evidence"))));
        if (status == "pending")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.PendingReview, factPointer + "/status", Details: Details(("status", "pending"))));

        if (isExternalLink)
        {
            var retired = status == "superseded" && role == "service" && origin == "correction" &&
                ExamRecordJson.Str(ExamRecordJson.Obj(fact["value"])?["kind"]) is "candidate" or "mistake";
            if (status != "verified" && !retired)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnverifiedExternalLink, factPointer, Details: Details(("status", status))));
            if (ExamRecordJson.Obj(fact["value"]) is { } target)
            {
                var kind = ExamRecordJson.Str(target["kind"]);
                var targetId = ExamRecordJson.Str(target["targetId"]);
                if (kind == "paper" && targetId is not null && context.AuthorizedPaperId is { } paperId
                    && !string.Equals(targetId, paperId.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForeignReference, factPointer + "/value/targetId", Details: Details(("reason", "cross_paper_target"), ("targetId", targetId))));
                }
                if (kind is not null && targetId is not null && context.AuthorizedExternalTargets is not null
                    && !context.AuthorizedExternalTargets.Contains(kind + ":" + targetId))
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ForeignReference, factPointer + "/value/targetId", Details: Details(("reason", "target_outside_authorized_scope"), ("target", kind + ":" + targetId))));
                }
            }
        }
    }

    private static void ValidateRecordContext(JsonObject document, List<ExamRecordRuleHit> hits)
    {
        if (ExamRecordJson.Obj(document["source"]) is not { } source)
            return;
        var recordContext = ExamRecordJson.Obj(source["recordContext"]);
        void RequireRecordContextMember(string member, string code)
        {
            if (recordContext is null || !recordContext.TryGetPropertyValue(member, out var value) || value is null)
                hits.Add(new ExamRecordRuleHit(code, "/source/recordContext/" + member, Details: Details(("member", member))));
        }
        RequireRecordContextMember("help", ExamRecordRuleCodes.UnknownHelp);
        RequireRecordContextMember("attemptCount", ExamRecordRuleCodes.UnknownHelp);
        RequireRecordContextMember("independence", ExamRecordRuleCodes.UnknownActivityContext);
        RequireRecordContextMember("performanceTime", ExamRecordRuleCodes.UnknownActivityContext);
        if (ExamRecordJson.Obj(source["times"]) is not { } times || !times.ContainsKey("examDate") || times["examDate"] is null)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownActivityContext, "/source/times/examDate", Details: Details(("member", "examDate"))));
    }

    private static void AddCoverageHits(JsonObject proposed, ExamRecordCoverage computed, List<ExamRecordRuleHit> hits)
    {
        var slices = new (string Name, ExamRecordCoverageSlice Computed)[]
        {
            ("pages", computed.Pages),
            ("questions", computed.Questions),
            ("answerAreas", computed.AnswerAreas),
            ("evaluation", computed.Evaluation),
        };
        var declared = ExamRecordJson.Obj(proposed["coverage"]);
        if (declared is null)
        {
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CoverageTotalMismatch, "/coverage", Details: Details(("reason", "missing_coverage"))));
        }
        else
        {
            foreach (var (name, computedSlice) in slices)
            {
                var slicePointer = "/coverage/" + name;
                if (ExamRecordJson.Obj(declared[name]) is not { } declaredSlice)
                {
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CoverageTotalMismatch, slicePointer, Details: Details(("slice", name), ("reason", "missing_slice"))));
                }
                else
                {
                    var declaredTotal = ExamRecordJson.Int(declaredSlice["total"]);
                    if (declaredTotal != computedSlice.Total)
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.CoverageTotalMismatch, slicePointer + "/total", Details: Details(("slice", name), ("declared", declaredTotal), ("computed", computedSlice.Total))));
                    var declaredCovered = ExamRecordJson.Int(declaredSlice["covered"]) ?? -1;
                    var declaredGaps = ReadGapCounts(declaredSlice["gaps"]);
                    var computedGaps = computedSlice.Gaps.ToDictionary(gap => gap.Kind, gap => gap.Count, StringComparer.Ordinal);
                    if (declaredCovered != computedSlice.Covered || !GapCountsEqual(declaredGaps, computedGaps))
                    {
                        hits.Add(new ExamRecordRuleHit(
                            ExamRecordRuleCodes.CoverageGapMismatch,
                            slicePointer,
                            Details: Details(
                                ("slice", name),
                                ("declaredCovered", declaredCovered),
                                ("computedCovered", computedSlice.Covered),
                                ("declaredGaps", GapCountsSummary(declaredGaps)),
                                ("computedGaps", GapCountsSummary(computedGaps)))));
                    }
                }
                if (computedSlice.Gaps.Count > 0)
                {
                    hits.Add(new ExamRecordRuleHit(
                        ExamRecordRuleCodes.IncompleteCoverage,
                        slicePointer,
                        Details: Details(("slice", name), ("gaps", GapCountsSummary(computedSlice.Gaps.ToDictionary(gap => gap.Kind, gap => gap.Count, StringComparer.Ordinal))))));
                }
            }
            return;
        }
        foreach (var (name, computedSlice) in slices)
        {
            if (computedSlice.Gaps.Count > 0)
            {
                hits.Add(new ExamRecordRuleHit(
                    ExamRecordRuleCodes.IncompleteCoverage,
                    "/coverage/" + name,
                    Details: Details(("slice", name), ("gaps", GapCountsSummary(computedSlice.Gaps.ToDictionary(gap => gap.Kind, gap => gap.Count, StringComparer.Ordinal))))));
            }
        }
    }

    private static Dictionary<string, int> ReadGapCounts(JsonNode? node)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ExamRecordJson.Arr(node) is { } array)
        {
            foreach (var item in array)
            {
                if (ExamRecordJson.Obj(item) is { } gap
                    && ExamRecordJson.Str(gap["kind"]) is { } kind
                    && ExamRecordJson.Int(gap["count"]) is { } count)
                    counts[kind] = counts.GetValueOrDefault(kind) + count;
            }
        }
        return counts;
    }

    private static bool GapCountsEqual(Dictionary<string, int> left, Dictionary<string, int> right)
    {
        if (left.Count != right.Count)
            return false;
        foreach (var (kind, count) in left)
        {
            if (right.GetValueOrDefault(kind) != count)
                return false;
        }
        return true;
    }

    private static string GapCountsSummary(Dictionary<string, int> counts) =>
        string.Join(",", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + ":" + pair.Value));

    private static List<ExamRecordPendingItem> BuildPendingItems(ExamRecordCoverage coverage, IReadOnlyList<Container> containers)
    {
        var items = new List<ExamRecordPendingItem>();
        void AddSlice(string name, ExamRecordCoverageSlice slice)
        {
            foreach (var gap in slice.Gaps)
                items.Add(new ExamRecordPendingItem(gap.Kind, "/coverage/" + name, Count: gap.Count));
        }
        AddSlice("pages", coverage.Pages);
        AddSlice("questions", coverage.Questions);
        AddSlice("answerAreas", coverage.AnswerAreas);
        AddSlice("evaluation", coverage.Evaluation);
        foreach (var container in containers)
        {
            if (ExamRecordJson.Obj(container.Node["unresolvedAlignment"]) is { } alignment)
            {
                var candidateCount = ExamRecordJson.Arr(alignment["candidates"])?.Count;
                items.Add(new ExamRecordPendingItem(
                    "unresolved_alignment",
                    container.Pointer + "/unresolvedAlignment",
                    ContainerRef: container.ScopeRef,
                    Count: candidateCount));
            }
        }
        items.Sort((left, right) =>
        {
            var pointerOrder = string.CompareOrdinal(left.Pointer, right.Pointer);
            return pointerOrder != 0 ? pointerOrder : string.CompareOrdinal(left.Kind, right.Kind);
        });
        return items;
    }
}
