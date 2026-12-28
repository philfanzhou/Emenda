using Emenda.Host.Mcp;
using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Services.Records;

/// <summary>Read-time quality checks independent of the historical coverage totals.</summary>
internal static class ExamLocationReview
{
    private sealed record Entry(string Reference, string Level, SortedSet<string> Checks,
        string[] Evidence, string[] Rivals, string[] Unique, string Purpose, string Role, string RoleBasis);

    internal static IEnumerable<JsonObject> Containers(JsonArray questions)
    {
        foreach (var question in questions.OfType<JsonObject>())
        {
            yield return question;
            foreach (var container in (Arr(question["subparts"]) ?? []).OfType<JsonObject>().Prepend(question))
            {
                if (container != question) yield return container;
                foreach (var key in new[] { "responsePositions", "scoreGroups", "sharedMarks" })
                    foreach (var child in (Arr(container[key]) ?? []).OfType<JsonObject>()) yield return child;
            }
        }
    }

    internal static object Inspect(JsonObject body, IEnumerable<string>? only = null)
    {
        var scope = only?.ToHashSet(StringComparer.Ordinal);
        var pages = (Arr(body["pages"]) ?? []).OfType<JsonObject>()
            .Where(p => Guid.TryParse(Str(p["pageId"]), out _))
            .Select(p => new ExamRecordBaseline.Page(Guid.Parse(Str(p["pageId"])!), 0,
                Str(p["sourceVersion"])!, Str(p["digest"])!)).ToArray();
        var index = new ExamCandidateAssociation.EvidenceIndex(body, pages);
        var descriptors = (Arr(body["source"]?["evidence"]) ?? []).OfType<JsonObject>()
            .ToDictionary(d => Str(d["id"])!);
        var positions = Containers(Arr(body["questions"]) ?? []).Where(p => p["response"] != null)
            .ToDictionary(p => p, index.Response);
        var entries = new List<Entry>();
        foreach (var (position, sources) in positions)
        {
            if (Obj(position["response"]) is not { } response || Str(position["ref"]) is not { } reference) continue;
            var checks = new SortedSet<string>(StringComparer.Ordinal);
            var answer = FactString(response["finalAnswer"]);
            var state = FactString(response["state"]);
            var (unique, rivals) = index.Distinguish(position, positions);
            var purpose = state switch
            {
                "no_final_answer" => "working", "blank_answer_line" => "answerArea",
                "missing_answer_region" or "pending" => "unavailable",
                _ => ExamRecordLocations.Citations(body, position, "drawing").Any() ? "drawing" : "response"
            };
            var level = sources.Length == 0 ? "unavailable" :
                sources.Any(id => Str(descriptors[id]["locator"]?["kind"]) == "page") ? "page" :
                sources.All(id => Str(descriptors[id]["locator"]?["kind"]) == "verified_crop") ? "verified_crop" : "position";
            if (rivals.Count > 0 && unique.Length == 0) checks.Add("disambiguate_response_area");
            if (index.Retired(response["finalAnswer"] ?? response["state"])) checks.Add("refresh_evidence");
            var hasShared = false;
            for (JsonNode? cursor = position; cursor != null && !hasShared; cursor = cursor.Parent)
                if (cursor is JsonObject parent)
                    hasShared = ExamRecordLocations.Citations(body, parent, "sharedArea").Any();
            if (hasShared && state == "blank_answer_line") checks.Add("shared_area_not_blank_line");
            if (state is "pending" or "missing_answer_region" or "unreadable" ||
                FactString(response["uncertainty"]) is not (null or "none")) checks.Add("reading_pending");
            if (state == "blank_answer_line" && response["marginNote"] != null) checks.Add("inspect_margin_note");
            for (JsonNode? node = position; node != null; node = node.Parent)
                if (node is JsonObject obj && obj["unresolvedAlignment"] != null) checks.Add("alignment_pending");
            if (level == "unavailable") checks.Add("missing_location");
            if (level == "page" && !string.IsNullOrWhiteSpace(answer)) checks.Add("locate_response");
            if (state == "answer_outside_box" && !ExamRecordLocations.Citations(body, position, "answerArea").Any())
                checks.Add("locate_expected_area");
            if (state == "no_final_answer" && !ExamRecordLocations.Citations(body, position, "working").Any())
                checks.Add("locate_working");
            var (role, basis) = ExamFocus.Suggest(position);
            entries.Add(new(reference, level, checks, sources, rivals.ToArray(), unique, purpose, role, basis));
        }
        var selected = entries.Where(e => scope == null || scope.Contains(e.Reference))
            .OrderBy(e => e.Reference, StringComparer.Ordinal).ToArray();
        var flagged = selected.Where(e => e.Checks.Count > 0).ToArray();
        return new
        {
            total = selected.Length, levels = selected.GroupBy(e => e.Level).ToDictionary(g => g.Key, g => g.Count()),
            flagged = flagged.Length, truncated = flagged.Length > 64,
            tasks = flagged.Take(64).Select(e => new { target = e.Reference, level = e.Level, checks = e.Checks,
                conflicts = e.Rivals.Take(16), evidence = e.Evidence.Take(16),
                action = e.Rivals.Length > 0 ? "replace_conflicting_area" : "inspect_source" }),
            positions = selected.Take(200).Select(e => new { target = e.Reference, level = e.Level,
                purpose = e.Purpose, unique = e.Unique.Length > 0, eligible = e.Unique.Length > 0 &&
                    !e.Checks.Contains("alignment_pending") && !e.Checks.Contains("shared_area_not_blank_line"),
                suggestedRole = e.Role, roleBasis = e.RoleBasis, judgment = "unassessed" }),
            positionsTruncated = selected.Length > 200
        };
    }
}
