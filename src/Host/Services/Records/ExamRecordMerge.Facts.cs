using System.Text.Json.Nodes;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    private void Stamp(JsonObject fact)
    {
        fact["recordedBy"] = new JsonObject { ["role"] = actor.Role, ["ref"] = actor.Ref };
        fact["recordedAt"] = _timestamp;
        fact["status"] = actor.IsAuthorizedCorrectionActor &&
            Str(fact["origin"]) is "correction" or "human_confirmation" or "original_evidence"
            ? "verified" : "unverified";
    }

    private static string Canonical(JsonNode node)
    {
        static JsonNode? Ordered(JsonNode? n) => n switch
        {
            JsonObject o => new JsonObject(o.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Select(k => KeyValuePair.Create(k.Key, Ordered(k.Value)))),
            JsonArray a => new JsonArray(a.Select(Ordered).ToArray()),
            _ => n?.DeepClone()
        };
        return Ordered(node)!.ToJsonString();
    }

    private static string Signature(JsonObject fact)
    {
        var clone = fact.DeepClone().AsObject();
        clone.Remove("id");
        foreach (var (_, item) in Facts(clone).ToList())
        {
            item.Remove("recordedBy");
            item.Remove("recordedAt");
            item.Remove("status");
            item["evidence"] = new JsonArray(Arr(item["evidence"])!.Select(Str).Order(StringComparer.Ordinal)
                .Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        }
        return Canonical(clone);
    }

    private void MergeFields(JsonObject stored, JsonObject input, string path, JsonObject? position)
    {
        foreach (var (name, value) in input)
        {
            if (name is "ref" or "id" or "stableId" or "unresolvedAlignment" or "externalLinks" or
                "questions" or "responsePositions" or "subparts" or "sharedMarks" or "scoreGroups" or "members" or "appliesTo")
                continue;

            var pointer = Pointer(path, name);
            switch (name)
            {
                case "lineage":
                    stored[name] = value!.DeepClone();
                    break;
                case "response":
                    var response = (stored[name] ??= new JsonObject()).AsObject();
                    MergeFields(response, value!.AsObject(), pointer, stored);
                    if (FactString(response["uncertainty"]) == "competing_readings" &&
                        FactOrigin(response["uncertainty"]) == "derivation" &&
                        FactRole(response["uncertainty"]) == "service" &&
                        !response.Any(x => x.Key != "uncertainty" && FactStatus(x.Value) == "pending"))
                        response.Remove("uncertainty");
                    break;
                case "images" or "missingEvidence" or "observations" or "originalMarking" or "reviewMarking":
                    MergeList(stored, name, value!.AsArray(), pointer);
                    break;
                default:
                    MergeFact(stored, name, value!.AsObject(), pointer, position);
                    break;
            }
        }
    }

    private void MergeList(JsonObject owner, string key, JsonArray additions, string path)
    {
        if (additions.Count == 0) return;
        var stored = (owner[key] ??= new JsonArray()).AsArray();
        var signatures = stored.OfType<JsonObject>().Select(Signature).ToHashSet(StringComparer.Ordinal);
        var idKey = key == "images" ? "ref" : "id";
        foreach (var entry in additions.OfType<JsonObject>())
        {
            if (!signatures.Add(Signature(entry))) continue;
            var existing = Str(entry[idKey]) is { } id ? stored.OfType<JsonObject>().FirstOrDefault(e => Str(e[idKey]) == id) : null;
            if (existing is null)
            {
                if (Facts(entry).Any(f => FactOrigin(f.Fact) == "correction"))
                    Fail(Codes.InvalidCorrection, path);
                else stored.Add(entry.DeepClone());
                continue;
            }
            if (key == "images")
            {
                Fail(Codes.InvalidImageReference, path);
                continue;
            }
            MergeFields(existing, entry, Pointer(path, stored.IndexOf(existing)), null);
        }
    }

    private void MergeFact(JsonObject stored, string name, JsonObject fact, string pointer, JsonObject? position)
    {
        var prior = Obj(stored[name]);
        var origin = FactOrigin(fact);
        if (prior != null && Signature(prior) == Signature(fact)) return;
        if (origin == "correction")
        {
            var supersedes = fact["supersedes"]!.AsObject();
            if (prior is null || Str(supersedes["path"]) != pointer ||
                !JsonNode.DeepEquals(ResolvePointer(scope.BaseBody, pointer), prior) ||
                !actor.IsAuthorizedCorrectionActor && (position is null || FactStatus(prior) != "unverified" ||
                    FactOrigin(prior) is "original_evidence" or "human_confirmation") ||
                !supersedes["evidence"]!.AsArray().Any(id => _fresh.Contains(Str(id)!)))
            {
                Fail(Codes.InvalidCorrection, pointer);
                return;
            }
            var correction = fact.DeepClone().AsObject();
            correction["supersedes"]!["previousValue"] = prior["value"]!.DeepClone();
            stored[name] = correction;
            return;
        }
        if (prior is null)
        {
            stored[name] = fact.DeepClone();
            return;
        }

        var same = JsonNode.DeepEquals(prior["value"], fact["value"]);
        if (origin == "human_confirmation")
        {
            if (!same) Fail(Codes.InvalidCorrection, pointer);
            else if (FactStatus(prior) != "verified") stored[name] = fact.DeepClone();
            return;
        }
        if (same) return;

        if (FactStatus(prior) == "verified" || pointer.Contains("/originalMarking/", StringComparison.Ordinal) ||
            origin == "derivation" && FactOrigin(prior) != "derivation")
        {
            if (position is not null) RecordDissent(position, name, fact);
            else Fail(Codes.InvalidCorrection, pointer);
            return;
        }

        var competing = fact.DeepClone().AsObject();
        competing["status"] = "pending";
        stored[name] = competing;
        if (position is not null && name is "verbatimText" or "finalAnswer" or "process" or "marginNote" or "state" &&
            FactStatus(stored["uncertainty"]) != "verified")
        {
            var uncertainty = new JsonObject
            {
                ["value"] = "competing_readings", ["origin"] = "derivation",
                ["evidence"] = fact["evidence"]!.DeepClone()
            };
            Stamp(uncertainty);
            uncertainty["recordedBy"] = new JsonObject { ["role"] = "service", ["ref"] = "record-merge" };
            uncertainty["status"] = "pending";
            stored["uncertainty"] = uncertainty;
        }
    }

    private void RecordDissent(JsonObject position, string name, JsonObject fact)
    {
        var text = fact.DeepClone().AsObject();
        text["value"] = name + " alternative: " + fact["value"]!.ToJsonString();
        text["status"] = "pending";
        var id = "alt-" + ExamRecordValidation.Hash(Signature(text))[..32];
        MergeList(position, "observations", new JsonArray(new JsonObject { ["id"] = id, ["text"] = text }), "/observations");
    }
}
