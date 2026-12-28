using System.Text.Json.Nodes;

namespace Emenda.Host.Services.Records;

/// <summary>
/// Computes the four independent coverage slices over the declared inventory of a record body.
/// Without an independent inventory the basis is always declared_inventory: totals equal the current
/// declared containers (pages, questions, response positions) and never count a retired predecessor.
/// Unchecked, checked blank, unreadable and inaccessible pages are distinguished; full page inspection
/// may coexist with partial answer-area coverage and the slices are never collapsed into one percentage.
/// </summary>
internal static class ExamRecordCoverageAnalyzer
{
    internal const string DeclaredInventory = "declared_inventory";

    internal static ExamRecordCoverage Compute(JsonObject document, ExamRecordValidationContext? context = null)
    {
        context ??= ExamRecordValidationContext.Empty;
        var pagesSlice = ComputePages(document, context);
        var questionsSlice = ComputeQuestions(document);
        var positions = CollectPositions(document);
        var answerAreasSlice = ComputeAnswerAreas(positions);
        var evaluationSlice = ComputeEvaluation(document, positions);
        return new ExamRecordCoverage(DeclaredInventory, pagesSlice, questionsSlice, answerAreasSlice, evaluationSlice);
    }

    private sealed record PositionEntry(
        JsonObject Question,
        JsonObject Position,
        string Ref,
        bool HasUnresolvedAlignment,
        IReadOnlyList<string> MissingEvidence,
        string? State,
        string? Uncertainty,
        bool HasEvaluation);

    private static ExamRecordCoverageSlice ComputePages(JsonObject document, ExamRecordValidationContext context)
    {
        var pageIds = new List<string>();
        var descriptors = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (ExamRecordJson.Arr(document["pages"]) is { } pages)
        {
            foreach (var page in pages)
            {
                if (ExamRecordJson.Obj(page) is { } pageObject && ExamRecordJson.Str(pageObject["pageId"]) is { } pageId)
                {
                    pageIds.Add(pageId);
                    descriptors[pageId] = pageObject;
                }
            }
        }
        var cited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ExamRecordJson.Arr(document["source"]?["evidence"]) is { } evidence)
        {
            foreach (var descriptor in evidence)
            {
                if (ExamRecordJson.Obj(descriptor) is { } descriptorObject
                    && ExamRecordJson.Str(descriptorObject["pageId"]) is { } pageId
                    && descriptors.TryGetValue(pageId, out var page)
                    && (page["sourceVersion"] is null || JsonNode.DeepEquals(page["sourceVersion"], descriptorObject["sourceVersion"]))
                    && (page["digest"] is null || JsonNode.DeepEquals(page["digest"], descriptorObject["sourceDigest"])))
                    cited.Add(pageId);
            }
        }

        var covered = 0;
        var gaps = new Dictionary<string, int>(StringComparer.Ordinal);
        void AddGap(string kind) => gaps[kind] = gaps.GetValueOrDefault(kind) + 1;
        foreach (var pageId in pageIds)
        {
            var state = PageInspectionState.Unchecked;
            if (Guid.TryParse(pageId, out var id) && context.PageStates is not null && context.PageStates.TryGetValue(id, out var observed))
                state = observed;
            else if (cited.Contains(pageId))
                state = PageInspectionState.Checked;
            switch (state)
            {
                case PageInspectionState.Checked:
                    covered++;
                    break;
                case PageInspectionState.CheckedBlank:
                    AddGap("checked_blank");
                    break;
                case PageInspectionState.Unreadable:
                    AddGap("unreadable");
                    break;
                case PageInspectionState.Inaccessible:
                    AddGap("inaccessible");
                    break;
                default:
                    AddGap("unchecked");
                    break;
            }
        }
        return Slice(pageIds.Count, covered, gaps);
    }

    private static ExamRecordCoverageSlice ComputeQuestions(JsonObject document)
    {
        var total = 0;
        var covered = 0;
        var gaps = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ExamRecordJson.Arr(document["questions"]) is { } questions)
        {
            foreach (var node in questions)
            {
                if (ExamRecordJson.Obj(node) is not { } question)
                    continue;
                total++;
                if (QuestionHasCapturedContent(question))
                    covered++;
                else if (question.ContainsKey("unresolvedAlignment"))
                    AddGap(gaps, "pending_review");
                else
                    AddGap(gaps, "unchecked");
            }
        }
        return Slice(total, covered, gaps);
    }

    private static bool QuestionHasCapturedContent(JsonObject question)
    {
        foreach (var member in new[] { "paperSection", "printedNumber", "statement", "referenceAnswer", "maximumScore" })
        {
            if (question.ContainsKey(member))
                return true;
        }
        if (HasItems(question["originalMarking"]) || HasItems(question["reviewMarking"])
            || HasItems(question["sharedMarks"]) || HasItems(question["scoreGroups"]) || HasItems(question["observations"]))
            return true;
        if (ExamRecordJson.Arr(question["responsePositions"]) is { } direct)
        {
            foreach (var node in direct)
            {
                if (ExamRecordJson.Obj(node) is { } position && PositionHasCapturedContent(position))
                    return true;
            }
        }
        if (ExamRecordJson.Arr(question["subparts"]) is { } subparts)
        {
            foreach (var node in subparts)
            {
                if (ExamRecordJson.Obj(node) is not { } subpart)
                    continue;
                foreach (var member in new[] { "printedPath", "statement", "referenceAnswer", "maximumScore" })
                {
                    if (subpart.ContainsKey(member))
                        return true;
                }
                if (HasItems(subpart["originalMarking"]) || HasItems(subpart["reviewMarking"]) || HasItems(subpart["observations"]))
                    return true;
                if (ExamRecordJson.Arr(subpart["responsePositions"]) is { } positions)
                {
                    foreach (var positionNode in positions)
                    {
                        if (ExamRecordJson.Obj(positionNode) is { } position && PositionHasCapturedContent(position))
                            return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool PositionHasCapturedContent(JsonObject position)
    {
        if (ExamRecordJson.Obj(position["response"]) is { } response && response.Count > 0)
            return true;
        return HasItems(position["originalMarking"]) || HasItems(position["reviewMarking"]) || HasItems(position["observations"]);
    }

    private static bool HasItems(JsonNode? node) => ExamRecordJson.Arr(node) is { Count: > 0 };

    private static ExamRecordCoverageSlice ComputeAnswerAreas(IReadOnlyList<PositionEntry> positions)
    {
        var covered = 0;
        var gaps = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in positions)
        {
            var response = ExamRecordJson.Obj(entry.Position["response"]);
            if (response is null || response.Count == 0)
            {
                AddGap(gaps, entry.HasUnresolvedAlignment ? "pending_review" : "unchecked");
                continue;
            }
            var gap = AnswerAreaGap(entry, response);
            if (gap is null)
                covered++;
            else
                AddGap(gaps, gap);
        }
        return Slice(positions.Count, covered, gaps);
    }

    private static string? AnswerAreaGap(PositionEntry entry, JsonObject response)
    {
        var missing = entry.MissingEvidence;
        if (entry.State == "missing_answer_region" || missing.Contains("missing_region", StringComparer.Ordinal))
            return "missing_region";
        if (entry.State == "unreadable" || missing.Contains("unreadable", StringComparer.Ordinal))
            return "unreadable";
        if (missing.Contains("missing_page", StringComparer.Ordinal))
            return "inaccessible";
        if (entry.State == "pending" || missing.Contains("pending_review", StringComparer.Ordinal)
            || entry.Uncertainty == "competing_readings")
            return "pending_review";
        if (missing.Contains("unchecked", StringComparer.Ordinal))
            return "unchecked";
        return null;
    }

    private static ExamRecordCoverageSlice ComputeEvaluation(JsonObject document, IReadOnlyList<PositionEntry> positions)
    {
        var scoreStatus = ExamRecordJson.FactString(document["source"]?["recordContext"]?["scoreStatus"]);
        var covered = 0;
        var gaps = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in positions)
        {
            var response = ExamRecordJson.Obj(entry.Position["response"]);
            var captured = response is { Count: > 0 };
            if (!captured)
            {
                AddGap(gaps, entry.HasUnresolvedAlignment ? "pending_review" : "unchecked");
                continue;
            }
            if (entry.HasUnresolvedAlignment)
            {
                AddGap(gaps, "pending_review");
                continue;
            }
            if (entry.State == "pending" || entry.MissingEvidence.Contains("pending_review", StringComparer.Ordinal)
                || entry.Uncertainty == "competing_readings")
            {
                AddGap(gaps, "pending_review");
                continue;
            }
            if (entry.State == "unreadable" || entry.MissingEvidence.Contains("unreadable", StringComparer.Ordinal))
            {
                AddGap(gaps, "unreadable");
                continue;
            }
            var missingRegion = entry.State == "missing_answer_region"
                || entry.MissingEvidence.Contains("missing_region", StringComparer.Ordinal)
                || entry.MissingEvidence.Contains("missing_page", StringComparer.Ordinal);
            var hasEvaluation = entry.HasEvaluation || scoreStatus == "unscored";
            if (hasEvaluation)
            {
                covered++;
                continue;
            }
            AddGap(gaps, missingRegion ? "missing_region" : "pending_review");
        }
        return Slice(positions.Count, covered, gaps);
    }

    private static List<PositionEntry> CollectPositions(JsonObject document)
    {
        var entries = new List<PositionEntry>();
        if (ExamRecordJson.Arr(document["questions"]) is not { } questions)
            return entries;
        foreach (var questionNode in questions)
        {
            if (ExamRecordJson.Obj(questionNode) is not { } question)
                continue;
            var sharedMarks = ReadSharedMarks(question);
            var questionUnresolved = question.ContainsKey("unresolvedAlignment");
            AddPositions(question, question, sharedMarks, questionUnresolved, entries);
            if (ExamRecordJson.Arr(question["subparts"]) is { } subparts)
            {
                foreach (var subpartNode in subparts)
                {
                    if (ExamRecordJson.Obj(subpartNode) is { } subpart)
                    {
                        var subpartUnresolved = questionUnresolved || subpart.ContainsKey("unresolvedAlignment");
                        AddPositions(question, subpart, sharedMarks, subpartUnresolved, entries);
                    }
                }
            }
        }
        return entries;
    }

    private static void AddPositions(
        JsonObject question,
        JsonObject owner,
        IReadOnlyList<(string Id, HashSet<string> AppliesTo)> sharedMarks,
        bool ancestorUnresolvedAlignment,
        List<PositionEntry> entries)
    {
        if (ExamRecordJson.Arr(owner["responsePositions"]) is not { } positions)
            return;
        var groupMembers = new HashSet<string>(StringComparer.Ordinal);
        if (ExamRecordJson.Arr(question["scoreGroups"]) is { } groups)
        {
            foreach (var groupNode in groups)
            {
                if (ExamRecordJson.Obj(groupNode) is not { } group)
                    continue;
                if (ExamRecordJson.Arr(group["members"]) is { } members)
                {
                    foreach (var member in members)
                    {
                        if (ExamRecordJson.Str(member) is { } memberRef)
                            groupMembers.Add(memberRef);
                    }
                }
            }
        }
        foreach (var positionNode in positions)
        {
            if (ExamRecordJson.Obj(positionNode) is not { } position)
                continue;
            var positionRef = ExamRecordJson.Str(position["ref"]) ?? "";
            var response = ExamRecordJson.Obj(position["response"]);
            var state = response is null ? null : ExamRecordJson.FactString(response["state"]);
            var uncertainty = response is null ? null : ExamRecordJson.FactString(response["uncertainty"]);
            var missing = new List<string>();
            if (response is not null && ExamRecordJson.Arr(response["missingEvidence"]) is { } missingArray)
            {
                foreach (var item in missingArray)
                {
                    if (ExamRecordJson.FactString(item) is { } value)
                        missing.Add(value);
                }
            }
            var hasMark = HasItems(position["originalMarking"]) || HasItems(position["reviewMarking"]);
            var inSharedMark = sharedMarks.Any(mark => mark.AppliesTo.Contains(positionRef));
            var inSharedMarkGroup = sharedMarks.Any(mark => mark.AppliesTo.Contains(positionRef) && groupMembers.Contains(mark.Id));
            var inGroup = groupMembers.Contains(positionRef) || inSharedMarkGroup;
            entries.Add(new PositionEntry(
                question,
                position,
                positionRef,
                ancestorUnresolvedAlignment || position.ContainsKey("unresolvedAlignment"),
                missing,
                state,
                uncertainty,
                hasMark || inSharedMark || inGroup));
        }
    }

    private static List<(string Id, HashSet<string> AppliesTo)> ReadSharedMarks(JsonObject question)
    {
        var marks = new List<(string Id, HashSet<string> AppliesTo)>();
        if (ExamRecordJson.Arr(question["sharedMarks"]) is not { } shared)
            return marks;
        foreach (var node in shared)
        {
            if (ExamRecordJson.Obj(node) is not { } mark)
                continue;
            var id = ExamRecordJson.Str(mark["id"]) ?? "";
            var applies = new HashSet<string>(StringComparer.Ordinal);
            if (ExamRecordJson.Arr(mark["appliesTo"]) is { } appliesTo)
            {
                foreach (var item in appliesTo)
                {
                    if (ExamRecordJson.Str(item) is { } reference)
                        applies.Add(reference);
                }
            }
            marks.Add((id, applies));
        }
        return marks;
    }

    private static ExamRecordCoverageSlice Slice(int total, int covered, Dictionary<string, int> gaps)
    {
        var ordered = gaps
            .Where(pair => pair.Value > 0)
            .OrderBy(pair => GapRank(pair.Key))
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ExamRecordCoverageGap(pair.Key, pair.Value))
            .ToList();
        return new ExamRecordCoverageSlice(total, covered, ordered);
    }

    private static int GapRank(string kind) => kind switch
    {
        "unchecked" => 0,
        "unreadable" => 1,
        "inaccessible" => 2,
        "checked_blank" => 3,
        "missing_region" => 4,
        "pending_review" => 5,
        "unavailable" => 6,
        _ => 7,
    };

    private static void AddGap(Dictionary<string, int> gaps, string kind) =>
        gaps[kind] = gaps.GetValueOrDefault(kind) + 1;
}
