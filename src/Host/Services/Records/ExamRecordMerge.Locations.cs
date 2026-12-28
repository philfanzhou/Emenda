using System.Text.Json;
using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    private JsonArray? _locations;

    private bool ReadLocations(JsonNode? input)
    {
        if (input is not JsonArray { Count: > 0 and <= 4096 } list)
        {
            Fail(Codes.InvalidRange, "/delta/locations");
            return false;
        }
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not JsonObject { Count: 3 } item || !ValidId(item["target"]) ||
                !ValidId(item["purpose"]) || item["evidence"] is not JsonArray { Count: > 0 } ids ||
                !ValidReferences(ids))
            {
                Fail(Codes.InvalidEvidence, $"/delta/locations/{i}");
                return false;
            }
        }
        _locations = list;
        return true;
    }

    // Stable identities are resolved only after matching. An evidence alias cannot create fresh authority.
    private void BindLocations(JsonObject body, JsonArray evidence)
    {
        var index = (body["extensions"] ??= new JsonObject()).AsObject();
        if (index.ContainsKey(ExamRecordLocations.Key) && index[ExamRecordLocations.Key] is not JsonObject)
        {
            Fail(Codes.InvalidAlignment, "/extensions/emenda.locations");
            return;
        }
        var bindings = (index[ExamRecordLocations.Key] ??= new JsonObject()).AsObject();
        var targets = Containers(body["questions"]!.AsArray(), "questions", "")
            .ToLookup(x => Str(x.Item[IdentityKey(x.Key)])!, StringComparer.Ordinal);
        var sources = evidence.OfType<JsonObject>().ToDictionary(x => Str(x["id"])!, StringComparer.Ordinal);
        var seen = new HashSet<(string, string)>();
        for (var i = 0; i < _locations!.Count; i++)
        {
            var item = _locations[i]!.AsObject();
            var pointer = $"/delta/locations/{i}";
            var local = Str(item["target"])!;
            var reference = _aliases.GetValueOrDefault(local, local);
            var purpose = Str(item["purpose"])!;
            var matches = targets[reference].Take(2).ToArray();
            if (matches.Length != 1 || Str(matches[0].Item["stableId"]) is not { } target ||
                !ExamRecordLocations.Supports(matches[0].Key, purpose) || !seen.Add((target, purpose)) ||
                Blocked(matches[0].Item))
            {
                Fail(Codes.InvalidAlignment, pointer);
                continue;
            }
            var ids = item["evidence"]!.AsArray().Select(x => Str(x)!).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            if (ids.Any(id => !sources.ContainsKey(id)))
            {
                Fail(Codes.DanglingEvidenceReference, pointer + "/evidence");
                continue;
            }
            var owner = matches[0].Item;
            var fact = purpose switch
            {
                "response" => owner["response"]?["finalAnswer"] ?? owner["response"]?["verbatimText"],
                "question" => owner["statement"] ?? owner["printedNumber"],
                _ => null
            };
            if (fact?["evidence"] is JsonArray { Count: > 0 } references &&
                ids.Any(id => !references.Select(Str).OfType<string>().Any(original =>
                    sources.TryGetValue(original, out var anchor) && Within(anchor, sources[id]))))
            {
                Fail(Codes.InvalidAlignment, pointer + "/evidence");
                continue;
            }
            if (bindings[target] is not (null or JsonObject) || bindings[target]?[purpose] is not (null or JsonArray))
            {
                Fail(Codes.InvalidAlignment, pointer);
                continue;
            }
            var existing = (bindings[target] ??= new JsonObject()).AsObject();
            // Keep prior citations including retired sources. New bindings never replace observed facts.
            var prior = (Arr(existing[purpose]) ?? []).Select(x => Str(x)!);
            var union = prior.Concat(ids).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (union.Length > 64)
            {
                Fail(Codes.InvalidRange, pointer + "/evidence");
                continue;
            }
            existing[purpose] = JsonSerializer.SerializeToNode(union);
            item["target"] = reference;
            item["evidence"] = JsonSerializer.SerializeToNode(ids);
        }

        static bool Within(JsonObject anchor, JsonObject location)
        {
            if (Str(anchor["pageId"]) != Str(location["pageId"]) ||
                Str(anchor["sourceDigest"]) != Str(location["sourceDigest"]) ||
                Str(anchor["sourceVersion"]) != Str(location["sourceVersion"])) return false;
            if (anchor["locator"]?["region"] is not JsonObject outer) return true;
            if (location["locator"]?["region"] is not JsonObject inner) return false;
            return Num(inner["x"]) >= Num(outer["x"]) && Num(inner["y"]) >= Num(outer["y"]) &&
                Num(inner["x"]) + Num(inner["width"]) <= Num(outer["x"]) + Num(outer["width"]) &&
                Num(inner["y"]) + Num(inner["height"]) <= Num(outer["y"]) + Num(outer["height"]);
        }

        static bool Blocked(JsonNode? node)
        {
            for (; node != null; node = node.Parent)
                if (node is JsonObject obj && obj["unresolvedAlignment"] != null) return true;
            return false;
        }
    }
}
