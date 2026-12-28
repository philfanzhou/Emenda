using System.Text.RegularExpressions;

namespace Emenda.Host.Services.Records;

// Pure, paired policy. Observations are supplied by the reader, never inferred from a grade.
internal static class VisualReading
{
    internal const string Version = "visual-1";
    internal static readonly string[] Purposes =
        ["answerArea", "response", "drawing", "working", "sharedArea", "marker", "insertion", "marginNote", "scratch"];

    internal sealed record Result(string State, string[] Anchors, string[] Checks);

    private static readonly Regex Label = new(
        @"^\s*(?:[（(]\s*(?:\d{1,3}|[一二三四五六七八九十]+)\s*[)）]|[①-⑳⑴-⒇])\s*[.。:：、]?\s*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex LabelDescription = new(
        @"^\s*(?:仅|只)(?:能|可)?(?:见|有|写|写了|看到)(?:手写|小题|题号|序号|编号|的|\s)*(?:[（(]\s*\d{1,3}\s*[)）]|[①-⑳⑴-⒇]|题号|序号)(?:[。，,、\s]*(?:未见|没有|无|未写|未作答|无后续).*)?[。.\s]*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static Result Decide(string? state, string? answer, string? work, string? note,
        IEnumerable<string> purposes, bool contestedInsertion, bool detachedResponse)
    {
        var seen = purposes.ToHashSet(StringComparer.Ordinal);
        var checks = new SortedSet<string>(StringComparer.Ordinal);
        var shared = seen.Contains("sharedArea");
        bool Has(string purpose) => seen.Contains(purpose);
        bool written = Has("response") || Has("drawing");
        bool calculation = Has("working") || Has("scratch");
        bool typed = seen.Overlaps(["marker", "insertion", "scratch", "marginNote", "sharedArea"]);
        var effective = state ?? (written || !string.IsNullOrWhiteSpace(answer) ? "answered" : calculation ? "no_final_answer" : "pending");
        if (Has("marginNote") || !string.IsNullOrWhiteSpace(note)) checks.Add("inspect_margin_note");
        if (Has("insertion")) checks.Add("retain_inserted_text");
        if (Has("scratch")) checks.Add("retain_working");
        if (shared) checks.Add("inspect_shared_area");

        Result Pending(string issue)
        {
            checks.Add(issue);
            return new("pending", [], [.. checks]);
        }

        if (contestedInsertion) return Pending("ambiguous_insertion");
        if (Has("insertion") && (!Has("response") || effective is not ("answered" or "answer_outside_box" or "unreadable")))
            return Pending("missing_insertion_base");
        if (answer is { Length: > 0 } && !string.IsNullOrWhiteSpace(note) && answer.Trim() == note.Trim())
            return Pending("margin_note_is_not_answer");
        if (effective == "answered" && detachedResponse)
            return Pending("classify_outside_writing");
        if (shared && effective == "blank_answer_line") return Pending("shared_area_not_blank_line");
        if ((Has("marker") && !written && !calculation && !Has("answerArea")) ||
            ((shared || Has("marker")) && (effective == "no_final_answer" &&
                (Label.IsMatch(work ?? "") || LabelDescription.IsMatch(work ?? "")) ||
                effective is ("answered" or "answer_outside_box") && Label.IsMatch(answer ?? ""))))
            return Pending("marker_only");
        if (effective is "missing_answer_region" or "pending")
        {
            checks.Add("reading_pending");
            return new(effective, [], [.. checks]);
        }
        if (effective is "no_final_answer" or "blank_answer_line" && (written || !string.IsNullOrWhiteSpace(answer)))
            return Pending("response_state_conflict");
        if (typed && effective is ("answered" or "answer_outside_box") && !written)
            return Pending("locate_response");
        if (effective == "unreadable") checks.Add("reading_pending");
        if (effective == "answer_outside_box" && !Has("answerArea")) checks.Add("locate_expected_area");
        if (effective == "no_final_answer" && !calculation) checks.Add("locate_working");
        if (effective == "blank_answer_line" && !Has("answerArea")) checks.Add("locate_expected_area");
        string[] anchors = effective switch
        {
            "no_final_answer" when calculation || !typed && !shared => ["working", "scratch"],
            "no_final_answer" => [],
            "blank_answer_line" when !typed || Has("answerArea") => ["answerArea"],
            "blank_answer_line" => [],
            _ when !typed || written => ["response", "drawing"],
            _ => []
        };
        return new(effective, anchors, [.. checks]);
    }
}
