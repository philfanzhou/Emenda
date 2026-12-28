using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    // Replay affected rules against observations only. Never remove a saved mark, a human decision,
    // a group supplied by the caller, or a group owned by another rule.
    private ExamRecordMergeResult? RebuildScores(JsonObject delta, ExamRecordValidationContext context, JsonObject? guidance)
    {
        var explicitRefresh = delta.Remove("refreshRules", out var refresh);
        if (explicitRefresh && !PositionList(refresh, false))
        {
            Fail(Codes.InvalidCorrection, "/delta/refreshRules");
            return Reject();
        }
        var requested = Refs(refresh).ToHashSet(StringComparer.Ordinal);
        var affected = Items(delta, "questions").Where(q => q["scoreGroups"] != null || q["sharedMarks"] != null ||
            Positions(q).Any(p => p["originalMarking"] != null)).Select(q => Str(q["ref"])).ToHashSet();
        if (!explicitRefresh && affected.Count == 0 && delta["scoreSources"] == null) return null;
        var original = scope.BaseBody;
        var body = original.DeepClone().AsObject();
        var ledger = Arr(body["extensions"]?[ScoringExtension]);
        var members = Items(delta, "scoreSources").SelectMany(o => Refs(o["positions"])).ToHashSet();
        foreach (var q in Items(body, "questions").Where(q => affected.Contains(Str(q["ref"]))))
            members.UnionWith(Positions(q).Select(p => Str(p["ref"])!));
        foreach (var control in Controls(ledger ?? []))
            if (members.Overlaps(Refs(control["positions"]))) members.UnionWith(Refs(control["positions"]));
        var rules = (ledger ?? []).OfType<JsonObject>().Where(r => Str(r["id"]) is { } id &&
            (requested.Contains(id) || Items(r, "targets").Any(t => t["generated"] != null &&
                (affected.Contains(Str(t["question"])) || members.Overlaps(Refs(t["positions"])))))).ToArray();
        if (requested.Except(rules.Select(r => Str(r["id"])!)).Any())
        {
            Fail(Codes.InvalidCorrection, "/delta/refreshRules");
            return Reject();
        }
        if (rules.Length == 0) return null;
        if (delta.ContainsKey("scoringRules") && delta["scoringRules"] is not JsonArray)
        {
            Fail(Codes.InvalidRange, "/delta/scoringRules");
            return Reject();
        }
        var proposals = (delta["scoringRules"] ??= new JsonArray()).AsArray();
        foreach (var rule in rules)
        {
            var id = Str(rule["id"])!;
            var replacement = proposals.OfType<JsonObject>().FirstOrDefault(p => Str(p["id"]) == id);
            if (replacement != null && !requested.Contains(id))
            {
                ScoreError("/delta/refreshRules", "explicit_replacement_required");
                return Reject();
            }
            foreach (var target in Items(rule, "targets"))
            {
                if (target.Remove("generated", out var generated))
                {
                    var q = Items(body, "questions").FirstOrDefault(q => Str(q["ref"]) == Str(target["question"]));
                    foreach (var groupId in Refs(generated))
                    {
                        var group = q == null ? null : Items(q, "scoreGroups").FirstOrDefault(g => Str(g["id"]) == groupId);
                        if (group == null || FactBasis(group["basis"]) != "reconstructed" ||
                            group["externalLinks"] != null || group["unresolvedAlignment"] != null ||
                            group.Any(p => p.Value is JsonObject fact && (FactStatus(fact) != "unverified" ||
                                Str(fact["origin"]) != "derivation" || Str(fact["note"]) != $"Scoring rule {id}")))
                        {
                            Fail(Codes.InvalidCorrection, "/delta/refreshRules");
                            return Reject();
                        }
                        q!["scoreGroups"]!.AsArray().Remove(group);
                    }
                }
                if (target.Remove("controlDerived"))
                {
                    target.Remove("earned");
                    target.Remove("maximum");
                }
            }
            ledger!.Remove(rule);
            if (replacement == null) proposals.Add(rule);
        }
        var replay = new ExamRecordMerge(scope with { BaseBody = body }, actor, now) { _inventoryOnly = true };
        var result = replay.Plan(delta, context, guidance);
        if (result.Snapshot is not { } updated) return result;
        if (updated["extensions"]?[ScoringExtension] is JsonArray revised)
            replay.VerifyScores(updated, revised, context);
        if (replay._issues.Count > 0) return replay.Reject();
        return result with { Changed = !JsonNode.DeepEquals(original, updated) };
    }
}
