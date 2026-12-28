using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;

namespace Emenda.Host.Services.Records;

/// <summary>Read-time quality checks independent of the historical coverage totals.</summary>
internal static class ExamLocationReview
{
    private sealed record Area(string Page, string Level, decimal X, decimal Y, decimal Right, decimal Bottom)
    {
        public bool Intersects(Area other) => Page == other.Page && X < other.Right && Right > other.X &&
            Y < other.Bottom && Bottom > other.Y;
    }

    private sealed record Entry(string Reference, string? Answer, Area[] Areas, string Level, SortedSet<string> Checks);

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
            .Where(p => Str(p["pageId"]) != null).ToLookup(p => Str(p["pageId"])!);
        var areas = new Dictionary<string, Area>(StringComparer.Ordinal);
        foreach (var descriptor in (Arr(body["source"]?["evidence"]) ?? []).OfType<JsonObject>())
        {
            if (Str(descriptor["pageId"]) is not { } page || Str(descriptor["id"]) is not { } id ||
                !pages[page].Any(p => Str(p["digest"]) == Str(descriptor["sourceDigest"]) &&
                    Str(p["sourceVersion"]) == Str(descriptor["sourceVersion"]))) continue;
            var region = Obj(descriptor["locator"]?["region"]);
            var left = Num(region?["x"]) ?? 0;
            var top = Num(region?["y"]) ?? 0;
            var level = region == null || Num(region["width"]) == 1 && Num(region["height"]) == 1 ? "page" :
                Str(descriptor["locator"]?["kind"]) == "verified_crop" ? "verified_crop" : "position";
            areas[id] = new(page, level, left, top, left + (Num(region?["width"]) ?? 1),
                top + (Num(region?["height"]) ?? 1));
        }

        var entries = new List<Entry>();
        foreach (var position in Containers(Arr(body["questions"]) ?? []))
        {
            if (Obj(position["response"]) is not { } response || Str(position["ref"]) is not { } reference) continue;
            var checks = new SortedSet<string>(StringComparer.Ordinal);
            var answer = FactString(response["finalAnswer"]);
            var state = FactString(response["state"]);
            var cited = (Arr(response["finalAnswer"]?["evidence"]) ?? []).Select(Str).OfType<string>().ToArray();
            var actual = ExamRecordLocations.Citations(body, position, "response")
                .Concat(ExamRecordLocations.Citations(body, position, "drawing")).ToArray();
            var hasShared = false;
            for (JsonNode? cursor = position; cursor != null && !hasShared; cursor = cursor.Parent)
                if (cursor is JsonObject parent)
                    hasShared = ExamRecordLocations.Citations(body, parent, "sharedArea").Any();
            if (hasShared && state == "blank_answer_line") checks.Add("shared_area_not_blank_line");
            if (state is "pending" or "missing_answer_region" or "unreadable" ||
                FactString(response["uncertainty"]) is not (null or "none")) checks.Add("reading_pending");
            if (state == "blank_answer_line" && response["marginNote"] != null) checks.Add("inspect_margin_note");
            if (position["unresolvedAlignment"] != null) checks.Add("alignment_pending");
            if (actual.Concat(cited).Any(id => !areas.ContainsKey(id))) checks.Add("refresh_evidence");
            var sources = actual.Length > 0 ? actual : cited;
            if (sources.Length == 0 && state == "blank_answer_line")
                sources = ExamRecordLocations.Citations(body, position, "answerArea").ToArray();
            if (sources.Length == 0)
                sources = (Arr(response["state"]?["evidence"]) ?? []).Select(Str).OfType<string>().ToArray();
            var support = sources.Where(areas.ContainsKey).Select(id => areas[id]).Distinct()
                .GroupBy(a => a.Page).SelectMany(g => g.Any(a => a.Level != "page")
                    ? g.Where(a => a.Level != "page") : g).ToArray();
            var level = support.Length == 0 ? "unavailable" : support.Any(a => a.Level == "page") ? "page" :
                support.All(a => a.Level == "verified_crop") ? "verified_crop" : "position";
            if (level == "unavailable") checks.Add("missing_location");
            if (level == "page" && !string.IsNullOrWhiteSpace(answer)) checks.Add("locate_response");
            if (state == "answer_outside_box" && !ExamRecordLocations.Citations(body, position, "answerArea").Any())
                checks.Add("locate_expected_area");
            if (state == "no_final_answer" && !ExamRecordLocations.Citations(body, position, "working").Any())
                checks.Add("locate_working");
            entries.Add(new(reference, answer, support, level, checks));
        }
        // A repeated choice on a page needs distinguishable support for every occurrence.
        var groups = entries.Where(e => !string.IsNullOrWhiteSpace(e.Answer))
            .SelectMany(e => e.Areas.Select(a => (Entry: e, Area: a))).GroupBy(x => (x.Entry.Answer, x.Area.Page));
        foreach (var group in groups)
        {
            var sorted = group.OrderBy(x => x.Area.Y).ToArray();
            for (var i = 0; i < sorted.Length; i++)
            {
                var a = sorted[i];
                for (var j = i + 1; j < sorted.Length && sorted[j].Area.Y < a.Area.Bottom; j++)
                {
                    var b = sorted[j];
                    if (a.Entry == b.Entry || !a.Area.Intersects(b.Area)) continue;
                    a.Entry.Checks.Add("disambiguate_response_area");
                    b.Entry.Checks.Add("disambiguate_response_area");
                }
            }
        }
        var selected = entries.Where(e => scope == null || scope.Contains(e.Reference))
            .OrderBy(e => e.Reference, StringComparer.Ordinal).ToArray();
        var flagged = selected.Where(e => e.Checks.Count > 0).ToArray();
        return new
        {
            total = selected.Length, levels = selected.GroupBy(e => e.Level).ToDictionary(g => g.Key, g => g.Count()),
            flagged = flagged.Length, truncated = flagged.Length > 64,
            tasks = flagged.Take(64).Select(e => new { target = e.Reference, level = e.Level, checks = e.Checks })
        };
    }
}
