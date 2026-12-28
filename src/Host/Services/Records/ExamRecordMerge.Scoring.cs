using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    private const string ScoringExtension = "emenda.scoring-rules";
    private JsonArray? _ruleCitations;
    private JsonArray? _scoringHistory;
    private JsonArray? _normalizedRules;

    // Resolve the combined inventory first, including existing scores and local aliases. The final
    // pass matches generated groups against the original baseline with all normal checks.
    private ExamRecordMergeResult? PrepareScores(JsonObject delta, JsonNode? rules,
        ExamRecordValidationContext context, JsonObject? guidance)
    {
        const string root = "/delta/scoringRules";
        if (rules is not JsonArray array)
        {
            Fail(Codes.InvalidRange, root);
            return Reject();
        }
        if (array.Count == 0) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < array.Count; i++)
        {
            var path = Pointer(root, i);
            if (array[i] is not JsonObject rule || !ValidId(rule["id"]) ||
                rule.Any(p => p.Key is not ("id" or "evidence" or "each" or "targets")) ||
                rule.ContainsKey("each") && Num(rule["each"]) is not > 0 ||
                rule["targets"] is not JsonArray { Count: > 0 } targets)
            {
                Fail(Codes.InvalidRange, path);
                return Reject();
            }
            if (!ids.Add(Str(rule["id"])!)) Fail(Codes.DuplicateLocalId, path + "/id");
            if (rule["evidence"] is not JsonArray { Count: > 0 } ev || !ValidReferences(ev))
                Fail(Codes.FactEvidenceRequired, path + "/evidence");
            for (var j = 0; j < targets.Count; j++)
            {
                if (targets[j] is not JsonObject t || !ValidId(t["question"]) ||
                    t.Any(p => p.Key is not ("question" or "subpart" or "positions" or "evidence" or "basis" or "checks" or "earned" or "maximum")) ||
                    t.ContainsKey("subpart") && !ValidId(t["subpart"]) ||
                    t.ContainsKey("basis") && Str(t["basis"]) is not ("direct" or "estimated") ||
                    t.ContainsKey("earned") && Num(t["earned"]) is not >= 0 ||
                    t.ContainsKey("maximum") && Num(t["maximum"]) is not >= 0 ||
                    t.ContainsKey("positions") && !PositionList(t["positions"], false) ||
                    t.ContainsKey("checks") && !PositionList(t["checks"], true) ||
                    t.ContainsKey("evidence") && (t["evidence"] is not JsonArray { Count: > 0 } refs || !ValidReferences(refs)))
                    Fail(Codes.InvalidRange, Pointer(path, "targets", j));
            }
        }
        if (_issues.Count != 0) return Reject();
        var inventory = new ExamRecordMerge(scope, actor, now) { _ruleCitations = array };
        var probe = inventory.Plan(delta.DeepClone().AsObject(), context, guidance);
        if (!probe.Accepted) return probe;
        var snapshot = probe.Snapshot!;
        var evidence = Items(snapshot["source"]!, "evidence").Select(x => Str(x["id"])!).ToHashSet(StringComparer.Ordinal);
        if (snapshot["extensions"]?[ScoringExtension] is { } saved && saved is not JsonArray)
        {
            Fail(Codes.InvalidCorrection, root);
            return Reject();
        }
        _scoringHistory = Arr(snapshot["extensions"]?[ScoringExtension])?.DeepClone().AsArray() ?? [];
        _normalizedRules = array;
        var assigned = new HashSet<(string Question, string Position, bool Estimated)>();
        var prices = new Dictionary<(string, string, bool), decimal>();
        foreach (var oldRule in _scoringHistory.OfType<JsonObject>())
        {
            if (Num(oldRule["each"]) is not { } unit) continue;
            foreach (var target in Items(oldRule, "targets"))
                foreach (var id in Refs(target["positions"]))
                    prices[(Str(target["question"])!, id, Str(target["basis"]) == "estimated")] = unit;
        }
        for (var i = 0; i < array.Count; i++)
        {
            var rule = array[i]!.AsObject();
            var path = Pointer(root, i);
            var prior = _scoringHistory.OfType<JsonObject>().FirstOrDefault(x => Str(x["id"]) == Str(rule["id"]));
            rule["evidence"] = Strings(Refs(rule["evidence"]).Distinct(StringComparer.Ordinal));
            if (prior == null)
            {
                prior = rule.DeepClone().AsObject();
                prior["targets"] = new JsonArray();
                _scoringHistory.Add(prior);
            }
            if (Num(prior["each"]) != Num(rule["each"]) || !JsonNode.DeepEquals(rule["evidence"], prior["evidence"]) ||
                prior["targets"] is not JsonArray history)
            {
                Fail(Codes.InvalidCorrection, path);
                return Reject();
            }
            var targets = rule["targets"]!.AsArray();
            for (var j = 0; j < targets.Count; j++)
            {
                var target = targets[j]!.AsObject();
                NormalizeTarget(delta, snapshot, inventory._aliases, evidence, assigned, prices, rule, target, history,
                    Pointer(path, "targets", j));
                if (_issues.Count > 0) return Reject();
            }
        }
        return null;
    }

    private static IEnumerable<JsonObject> Items(JsonNode owner, string key) => (Arr(owner[key]) ?? []).OfType<JsonObject>();
    private static IEnumerable<string> Refs(JsonNode? node) => (Arr(node) ?? []).Select(n => Str(n)!);
    private static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Order(StringComparer.Ordinal).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
    private static bool PositionList(JsonNode? node, bool allowEmpty) => node is JsonArray list &&
        (allowEmpty || list.Count > 0) && list.All(ValidId) && list.Count == Refs(list).Distinct(StringComparer.Ordinal).Count();
    private static IEnumerable<JsonObject> Positions(JsonObject owner) =>
        Items(owner, "responsePositions").Concat(Items(owner, "subparts").SelectMany(s => Items(s, "responsePositions")));

    private void NormalizeTarget(JsonObject delta, JsonObject snapshot, Dictionary<string, string> aliases,
        HashSet<string> evidence, HashSet<(string, string, bool)> assigned,
        Dictionary<(string, string, bool), decimal> prices, JsonObject rule, JsonObject target,
        JsonArray history, string path)
    {
        string CanonicalRef(string id) => aliases.GetValueOrDefault(id, id);
        var question = CanonicalRef(Str(target["question"])!);
        var candidates = Items(snapshot, "questions").Where(x => Str(x["ref"]) == question).Take(2).ToArray();
        var q = candidates.Length == 1 ? candidates[0] : null;
        var subpart = Str(target["subpart"]) is { } part ? CanonicalRef(part) : null;
        var owner = q == null || subpart == null ? q : Items(q, "subparts").FirstOrDefault(x => Str(x["ref"]) == subpart);
        if (q == null || owner == null)
        {
            Fail(Codes.DanglingGroupMember, path);
            return;
        }
        var positions = Positions(owner).ToDictionary(x => Str(x["ref"])!, StringComparer.Ordinal);
        var members = (target.ContainsKey("positions") ? Refs(target["positions"]).Select(CanonicalRef) : positions.Keys)
            .Order(StringComparer.Ordinal).ToArray();
        var checks = Refs(target["checks"]).Select(CanonicalRef).ToHashSet(StringComparer.Ordinal);
        var estimated = Str(target["basis"]) == "estimated";
        if (members.Length == 0 || members.Any(id => !positions.ContainsKey(id)) || !checks.IsSubsetOf(members))
        {
            Fail(Codes.DanglingGroupMember, path);
            return;
        }
        if (!ValidId(q["stableId"]) || !ValidId(owner["stableId"]) || members.Any(id => !ValidId(positions[id]["stableId"])))
        {
            Fail(Codes.UnknownStableId, path);
            return;
        }
        if (q["unresolvedAlignment"] != null || owner["unresolvedAlignment"] != null ||
            members.Any(id => positions[id]["unresolvedAlignment"] != null) ||
            Items(q, "subparts").Any(s => s["unresolvedAlignment"] != null && Positions(s).Any(p => members.Contains(Str(p["ref"])))))
        {
            Fail(Codes.UnresolvedAlignmentBlocksScope, path);
            return;
        }
        if (members.Any(id => !assigned.Add((question, id, estimated))))
        {
            Fail(Codes.DuplicateGroup, path);
            return;
        }
        var unit = Num(rule["each"]);
        var maximum = Num(target["maximum"]);
        if (unit.HasValue && members.Any(id => prices.TryGetValue((question, id, estimated), out var price) && unit != price))
        {
            Fail(Codes.InvalidCorrection, path);
            return;
        }
        // A printed cap can disprove an allocation even if more positions are still unknown.
        if (!estimated && new[] { q, owner }.Any(container =>
            FactNumber(container["maximumScore"]) is { } cap &&
            (unit * members.Length > cap || maximum > cap || Num(target["earned"]) > cap)))
        {
            Fail(Codes.InvalidRange, path + "/maximum");
            return;
        }
        var citations = Refs(rule["evidence"]).Concat(Refs(target["evidence"])).Distinct(StringComparer.Ordinal).ToArray();
        if (citations.Length > 64 || citations.Any(id => !evidence.Contains(id)))
        {
            Fail(Codes.DanglingEvidenceReference, path + "/evidence");
            return;
        }
        target["question"] = question;
        if (subpart != null) target["subpart"] = subpart;
        target["positions"] = Strings(members);
        target["checks"] = Strings(checks);
        target["basis"] = estimated ? "estimated" : "direct";
        if (target["evidence"] != null) target["evidence"] = Strings(Refs(target["evidence"]).Distinct(StringComparer.Ordinal));
        var existing = ExistingCredits(q, members.ToHashSet(StringComparer.Ordinal), estimated, path);
        if (_issues.Count > 0) return;
        var credits = ScoreAllocation.Allocate(members, checks, unit, Num(target["earned"]), maximum, existing);
        if (credits == null)
        {
            Fail(Codes.InvalidRange, path, new Dictionary<string, object?> { ["reason"] = "inconsistent_score_scope" });
            return;
        }
        if (!history.Any(t => JsonNode.DeepEquals(t, target))) history.Add(target.DeepClone());
        if (credits.Count == 0) return;
        var questions = (delta["questions"] ??= new JsonArray()).AsArray();
        var proposed = questions.OfType<JsonObject>().FirstOrDefault(x => CanonicalRef(Str(x["ref"])!) == question);
        if (proposed == null)
        {
            proposed = new JsonObject { ["ref"] = question, ["stableId"] = q["stableId"]!.DeepClone() };
            questions.Add(proposed);
        }
        var groups = (proposed["scoreGroups"] ??= new JsonArray()).AsArray();
        foreach (var credit in credits)
        {
            var id = Str(rule["id"])!;
            var keys = Strings(credit.Members);
            var groupId = "sr-" + ExamRecordValidation.Hash($"{id}/{question}/{estimated}/{keys.ToJsonString()}")[..32];
            if (Items(q, "scoreGroups").Any(g => Str(g["id"]) == groupId))
            {
                Fail(Codes.DuplicateGroup, path);
                return;
            }
            JsonObject Fact(JsonNode value, bool derived) => new()
            {
                ["value"] = value, ["evidence"] = Strings(citations),
                ["origin"] = estimated ? "review" : derived ? "derivation" : "transcription",
                ["note"] = $"Scoring rule {id}"
            };
            var group = new JsonObject
            {
                ["id"] = groupId, ["members"] = keys,
                ["basis"] = Fact(estimated ? "estimated" : credit.Derived ? "reconstructed" : "direct", true),
                ["earned"] = Fact(credit.Earned, credit.Derived)
            };
            if (credit.Maximum.HasValue) group["maximum"] = Fact(credit.Maximum.Value, credit.Derived || target["maximum"] == null);
            groups.Add(group);
        }
    }

    // Count a declared group once. Only ungrouped marks supply additional numerical evidence.
    private List<ScoreAllocation.Credit> ExistingCredits(JsonObject q, HashSet<string> selected, bool estimated, string path)
    {
        var credits = new List<ScoreAllocation.Credit>();
        var owned = new HashSet<string>(StringComparer.Ordinal);
        var shared = Items(q, "sharedMarks").ToDictionary(x => Str(x["id"])!, StringComparer.Ordinal);
        void Include(JsonObject source, string key, string[] members)
        {
            if (!selected.Overlaps(members)) return;
            var basis = FactBasis(source["basis"]);
            if ((basis == "estimated") != estimated) return;
            if (basis == null || !selected.IsSupersetOf(members) || FactNumber(source[key]) is not { } earned ||
                FactStatus(source[key]) == "pending" || FactStatus(source["maximum"]) == "pending" ||
                FactStatus(source["basis"]) == "pending")
            {
                Fail(Codes.InvalidCorrection, path);
                return;
            }
            credits.Add(new(members, earned, FactNumber(source["maximum"])));
        }
        foreach (var group in Items(q, "scoreGroups"))
        {
            if ((FactBasis(group["basis"]) == "estimated") != estimated) continue;
            var refs = Refs(group["members"]).ToArray();
            var members = refs.SelectMany(id => shared.TryGetValue(id, out var mark)
                ? Refs(mark["appliesTo"]) : new[] { id }).ToArray();
            Include(group, "earned", members);
            owned.UnionWith(refs);
        }
        foreach (var (id, mark) in shared)
            if (!owned.Contains(id)) Include(mark, "value", Refs(mark["appliesTo"]).ToArray());
        foreach (var position in Positions(q))
        {
            var id = Str(position["ref"])!;
            if (owned.Contains(id)) continue;
            foreach (var mark in Items(position, "originalMarking")) Include(mark, "value", [id]);
        }
        return credits;
    }
}
