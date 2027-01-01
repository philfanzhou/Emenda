using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Services.Records;
using static Emenda.Service.Tests.ExamRecordFixtures;

namespace Emenda.Service.Tests;

/// <summary>Trusted synthetic archive input. No agent is allowed to submit these verified links or confirmations.</summary>
internal static class ExamRecordPair
{
    internal static JsonObject Create(bool physics)
    {
        var size = physics ? PaperRecordDocuments.TypicalLarge : PaperRecordDocuments.TypicalSmall;
        var body = PaperRecordDocuments.Document(size);
        body["rules"] = Clean()["rules"]!.DeepClone();
        body["guidance"] = Emenda.Host.Learning.ExamRecordWire.Guidance;
        var source = body["source"]!;
        source["times"] = new JsonObject { ["examDate"] = "2026-05-01" };
        var context = source["recordContext"]!.AsObject();
        context["confirmationScope"] = TextFact(physics ? "selected_facts" : "none",
            "human_confirmation", evidence: ["ev-p1"], role: "teacher");
        foreach (var name in new[] { "help", "independence", "attemptCount", "performanceTime", "reviewOrigin", "markOrigin" })
            context.Remove(name);
        var evidence = source["evidence"]!.AsArray();
        while (evidence.Count > size.Pages) evidence.RemoveAt(evidence.Count - 1);
        var questions = new JsonArray();
        var offset = 0;
        var group = 0;
        for (var number = 1; number <= size.Questions; number++)
        {
            var count = physics ? number <= 23 ? 2 : 1 : number switch { <= 5 => 6, 6 => 7, 7 => 11, _ => 1 };
            var shared = physics ? number == 23 : number == 7;
            var linked = number <= (physics ? 16 : 7);
            var section = physics ? number <= 26 ? "A" : "B" : "C";
            var id = $"q{number}";
            var positions = new JsonArray();
            var groups = new JsonArray();
            var keys = new List<string>();
            string Page(int index) => $"ev-p{1 + index * size.Pages / 60}";
            string[] first = [Page(offset)];
            var question = new JsonObject
            {
                ["ref"] = id,
                ["printedNumber"] = TextFact($"{number}", "original_evidence", evidence: first),
                ["paperSection"] = TextFact(section, "original_evidence", evidence: first),
                ["statement"] = TextFact($"Write {count} values in order.", "original_evidence", evidence: first),
                ["responsePositions"] = positions,
                ["scoreGroups"] = groups,
            };
            if (linked)
                question["externalLinks"] = new JsonArray(Link("mistake", $"{section}-{id}", first));
            for (var slot = 1; slot <= count; slot++, offset++)
            {
                var correct = physics ? offset is < 12 or >= 33 and <= 51 : offset is < 23 or 48 or 49;
                var key = (100 + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);
                // The joint chemistry mark has no per-position rubric.
                if (physics || number != 7 || slot <= 5) keys.Add($"r{slot}={key}");
                positions.Add(new JsonObject
                {
                    ["ref"] = $"{id}.r{slot}",
                    ["response"] = Response(physics, offset, Page(offset), correct ? key : $"-{key}")
                });
                var remaining = count - slot;
                if (shared && remaining < (physics ? 2 : 6) && remaining != 0) continue;
                var joint = shared && remaining == 0;
                var width = joint ? physics ? 2 : 6 : 1;
                var members = Enumerable.Range(slot - width + 1, width).Select(i => $"{id}.r{i}").ToArray();
                var pages = Enumerable.Range(offset - width + 1, width).Select(Page).Distinct().ToArray();
                var (earned, maximum, basis) = Score(physics, group);
                var score = Group($"g{group + 1}", members, earned, maximum, basis, pages);
                if (basis == "reconstructed")
                    foreach (var field in new[] { "earned", "maximum" }) score[field]!["origin"] = "derivation";
                groups.Add(score);
                group++;
            }
            question["referenceAnswer"] = TextFact(string.Join(", ", keys), "original_evidence", evidence: first);
            if (!physics && shared)
                question["referenceAnswer"]!["note"] = "No separate reference for r6 through r11. One joint award.";
            questions.Add(question);
        }
        body["questions"] = questions;
        body["coverage"] = JsonSerializer.SerializeToNode(ExamRecordValidator.ComputeCoverage(body));
        return body;
    }

    internal static JsonObject Link(string kind, string id, string[] evidence) =>
        Fact(new JsonObject { ["kind"] = kind, ["targetId"] = id, ["targetVersion"] = "1" },
            "original_evidence", evidence: evidence);

    internal enum Activity { AssistedCorrection, IndependentPractice, Unknown }

    internal static JsonObject Supplement(Activity activity)
    {
        var body = Clean();
        var id = new Guid($"00000000-0000-4000-a000-00000000010{(int)activity}").ToString();
        var sha = PaperRecordDocuments.Digest(activity.ToString());
        body["pages"] = new JsonArray(Page(id, sha));
        var source = body["source"]!;
        var evidence = new JsonArray(PageEvidence(pageId: id, digest: sha));
        source["evidence"] = evidence;
        var context = source["recordContext"]!.AsObject();
        var question = body["questions"]![0]!;
        var position = question["responsePositions"]![0]!;
        position["originalMarking"] = new JsonArray(Mark("score", 1, 1, "direct"));
        if (activity == Activity.Unknown)
        {
            source.AsObject().Remove("times");
            context.Clear();
            context["scoreStatus"] = TextFact("unscored", "original_evidence");
            position["originalMarking"] = new JsonArray(Mark("guess", 1, 1, "estimated", status: "pending"));
            for (var i = 2; i <= 18; i++)
                evidence.Add(i % 2 == 0 ? CoarseEvidence($"ev-{i}", id, sha, y: i * .03m)
                    : PageEvidence($"ev-{i}", id, sha));
            foreach (var citation in evidence.OfType<JsonObject>())
                citation["note"] = $"Extraction V1 citation {citation["id"]}. A V3 replacement cannot establish this reading.";
            position["response"]!["finalAnswer"]!["evidence"] = new JsonArray(evidence
                .Select(e => e!["id"]!.DeepClone()).ToArray());
        }
        else
        {
            var correction = activity == Activity.AssistedCorrection;
            source["times"]!["examDate"] = correction ? "2026-05-08" : "2026-05-10";
            context["stage"] = TextFact(correction ? "other" : "practice", "original_evidence");
            if (correction) context["stage"]!["note"] = "Assisted correction session.";
            context["independence"] = TextFact(correction ? "assisted" : "independent", "original_evidence");
            context["help"] = TextFact(correction ? "hint" : "none", "original_evidence");
            context["performanceTime"] = PerformanceTimeFact(correction ? 90 : 45, "exact");
            question["externalLinks"] = new JsonArray(Link("catalog", "item-42", [EvidenceId]));
        }
        body["coverage"] = JsonSerializer.SerializeToNode(ExamRecordValidator.ComputeCoverage(body));
        return body;
    }

    private static (int Earned, int Maximum, string Basis) Score(bool physics, int index)
    {
        if (physics)
        {
            var maximum = index switch { 44 => 6, >= 57 => 1, _ => 2 };
            var earned = index switch { 12 or 13 => 0, >= 14 and <= 32 or 51 => 1, >= 52 => 0, _ => maximum };
            return (earned, maximum, index < 20 ? "direct" : "reconstructed");
        }
        var max = index switch { < 37 or 43 => 2, 42 => 8, _ => 1 };
        var points = index switch { < 23 or 42 or 43 or 44 => max, < 34 or 39 => 1, _ => 0 };
        return (points, max, index < 21 || index is >= 37 and <= 41 ? "direct" : "reconstructed");
    }

    private static JsonObject Response(bool physics, int index, string page, string answer)
    {
        JsonObject Reading(string text) => TextFact(text, evidence: [page]);
        var result = new JsonObject();
        var state = (physics, index) switch
        {
            (true, 12 or 13 or 16) => "no_final_answer",
            (true, 14 or 15) => "other",
            (true, 17) => "answer_outside_box",
            (false, 35) => "missing_answer_region",
            (false, 37 or 38 or 39) => "blank_answer_line",
            _ => "answered"
        };
        result["state"] = Reading(state);
        switch (state)
        {
            case "other":
                result["images"] = new JsonArray(new JsonObject
                {
                    ["ref"] = $"drawing-{index}", ["digest"] = PaperRecordDocuments.Digest($"drawing-{index}"),
                    ["mediaType"] = "image/png", ["evidence"] = new JsonArray(page)
                });
                break;
            case "no_final_answer" when index == 16:
                result["process"] = Reading("29 x 4 =");
                break;
            case "no_final_answer":
                result["uncertaintyNote"] = Reading("Shared area. No visible answer for this position.");
                result["missingEvidence"] = new JsonArray(Reading("pending_review"));
                break;
            case "missing_answer_region":
                result["missingEvidence"] = new JsonArray(Reading("missing_region"));
                break;
            case "blank_answer_line":
                if (index == 39)
                {
                    result["uncertaintyNote"] = Reading("Full credit on a visible empty line. Verify attribution.");
                    result["missingEvidence"] = new JsonArray(Reading("pending_review"));
                }
                break;
            default:
                result["finalAnswer"] = physics && index == 0
                    ? TextFact(answer, "human_confirmation", evidence: [page], role: "teacher")
                    : Reading(answer);
                if (physics && index == 32)
                {
                    result["finalAnswer"]!["status"] = "pending";
                    result["uncertainty"] = Reading("competing_readings");
                    result["uncertaintyNote"] = TextFact("Either -132 or -137. Last digit is unclear.",
                        status: "pending", evidence: [page]);
                }
                break;
        }
        return result;
    }
}
