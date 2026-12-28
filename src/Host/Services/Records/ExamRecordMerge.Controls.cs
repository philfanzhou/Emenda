using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    private JsonArray? _scoreInputs;
    private bool _inventoryOnly;
    private JsonArray? _normalizedSources;

    private void ScoreError(string path, string reason, string? source = null) =>
        Fail(Codes.InvalidRange, path, new Dictionary<string, object?> { ["reason"] = reason, ["source"] = source });

    private static bool HasInstruction(JsonObject body, JsonObject rule) =>
        UnitInstruction.Matches(Str(rule["instruction"]), Num(rule["each"])) &&
        Items(body["source"]!, "evidence").Any(d => Refs(rule["evidence"]).Contains(Str(d["id"])) &&
            d["locator"]?["region"] is JsonObject r && (Num(r["width"]) < 1 || Num(r["height"]) < 1));

    // A marked page can span questions, a question can span pages. Resolve explicit membership once.
    private void BindScores(JsonObject body, JsonArray observations, Dictionary<string, string> aliases,
        ExamRecordValidationContext context)
    {
        const string path = "/delta/scoreSources";
        var descriptors = Items(body["source"]!, "evidence").ToDictionary(x => Str(x["id"])!);
        var positions = Items(body, "questions").SelectMany(Positions).ToLookup(p => Str(p["ref"])!);
        _normalizedSources = [];
        foreach (var entry in observations)
        {
            if (entry is not JsonObject item || item.Count != 3 ||
                Str(item["markId"]) is not { Length: > 0 and <= 128 } markId ||
                Str(item["evidence"]) is not { } id || !descriptors.TryGetValue(id, out var d) ||
                Str(d["pageId"]) is not { } page || !context.Marks.TryGetValue((page, markId), out var source) ||
                source.Kind == "estimate" || !PositionList(item["positions"], false) ||
                !scope.CurrentPages!.Any(p => p.PageId == page && p.SourceVersion == Str(d["sourceVersion"]) &&
                    p.Digest == Str(d["sourceDigest"])) ||
                d["locator"]?["region"] is not JsonObject r ||
                !(source.X >= Num(r["x"]) && source.X <= Num(r["x"]) + Num(r["width"]) &&
                  source.Y >= Num(r["y"]) && source.Y <= Num(r["y"]) + Num(r["height"])))
            {
                ScoreError(path, "invalid_mark_source");
                return;
            }
            var members = Refs(item["positions"]).Select(p => aliases.GetValueOrDefault(p, p)).ToArray();
            if (members.Distinct().Count() != members.Length || members.Any(p => positions[p].Count() != 1 ||
                positions[p].First()["unresolvedAlignment"] != null) ||
                source.Kind is "award" or "check" && Items(body, "questions").Count(q =>
                    Positions(q).Any(p => members.Contains(Str(p["ref"])))) != 1)
            {
                ScoreError(path, "invalid_mark_scope", id);
                return;
            }
            var record = new JsonObject
            {
                ["version"] = 2, ["kind"] = source.Kind, ["markId"] = markId, ["page"] = page,
                ["evidence"] = id, ["positions"] = Strings(members), ["text"] = source.Text
            };
            if (source.Earned != null)
            {
                record["earned"] = source.Earned;
                record["maximum"] = source.Maximum;
            }
            var prior = _scoringHistory!.OfType<JsonObject>()
                .FirstOrDefault(p => Str(p["markId"]) == markId && Str(p["page"]) == page);
            if (prior == null) _scoringHistory!.Add(record);
            else if (!JsonNode.DeepEquals(prior, record))
            {
                ScoreError(path, "mark_already_assigned", id);
                return;
            }
            _normalizedSources.Add(record.DeepClone());
        }
    }

    private static IEnumerable<JsonObject> Controls(JsonArray ledger) =>
        ledger.OfType<JsonObject>().Where(o => Str(o["kind"]) is "page" or "control");

    private List<ScoreAllocation.Credit> Credits(JsonObject body, HashSet<string> members, string path) =>
        Items(body, "questions").Where(q => Positions(q).Any(p => members.Contains(Str(p["ref"])!)))
            .SelectMany(q => ExistingCredits(q, members, false, path)).ToList();

    private void ApplyControls(JsonObject body, JsonObject target, string[] members, string path)
    {
        foreach (var control in Controls(_scoringHistory!))
        {
            var remaining = Refs(control["positions"]).ToHashSet(StringComparer.Ordinal);
            if (!remaining.IsSupersetOf(members)) continue;
            remaining.ExceptWith(members);
            var others = Credits(body, remaining, path);
            if (others.Any(c => c.Maximum == null) || !remaining.SetEquals(others.SelectMany(c => c.Members))) continue;
            var earned = Num(control["earned"]) - others.Sum(c => c.Earned);
            var maximum = Num(control["maximum"]) - others.Sum(c => c.Maximum);
            var id = Str(control["evidence"])!;
            if (Num(target["earned"]) is decimal proposed && earned != proposed ||
                Num(target["maximum"]) is decimal cap && maximum != cap)
            {
                ScoreError(path, "control_total_conflict", id);
                return;
            }
            target["earned"] = earned;
            target["maximum"] = maximum;
            target["evidence"] = Strings(Refs(target["evidence"]).Append(id).Distinct(StringComparer.Ordinal));
            target["controlDerived"] = true;
        }
    }

    private void VerifyScores(JsonObject body, JsonArray ledger, ExamRecordValidationContext context)
    {
        const string path = "/delta/scoreSources";
        var descriptors = Items(body["source"]!, "evidence").ToDictionary(d => Str(d["id"])!);
        foreach (var item in ledger.OfType<JsonObject>().Where(i => i["markId"] != null))
        {
            var id = Str(item["evidence"])!;
            var page = Str(item["page"])!;
            if (!descriptors.TryGetValue(id, out var d) ||
                !scope.CurrentPages!.Any(p => p.PageId == page && p.SourceVersion == Str(d["sourceVersion"])) ||
                !context.Marks.TryGetValue((page, Str(item["markId"])!), out var mark) || mark.Text != Str(item["text"]))
            {
                ScoreError(path, "refresh_mark_source", id);
                return;
            }
            if (mark.Kind == "check") continue;
            var members = Refs(item["positions"]).ToHashSet(StringComparer.Ordinal);
            var credits = Credits(body, members, path);
            var earned = credits.Sum(c => c.Earned);
            var maximum = credits.Sum(c => c.Maximum);
            var complete = members.SetEquals(credits.SelectMany(c => c.Members));
            if (credits.Any(c => c.Maximum == null) || earned > mark.Earned || maximum > mark.Maximum ||
                maximum - earned > mark.Maximum - mark.Earned ||
                complete && (earned != mark.Earned || maximum != mark.Maximum) ||
                mark.Kind == "award" && (!complete || credits.Count != 1))
            {
                ScoreError(path, mark.Kind == "award" ? "direct_mark_conflict" : "control_total_conflict", id);
                return;
            }
        }
    }
}
