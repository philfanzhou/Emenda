using System.Text.Json.Nodes;
using Emenda.Host.Services.ExamRecords;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    private static readonly string[] ChildKeys = ["subparts", "responsePositions", "sharedMarks", "scoreGroups"];

    private static string IdentityKey(string collection) => collection is "sharedMarks" or "scoreGroups" ? "id" : "ref";

    private static IEnumerable<(JsonObject Item, string Key, string Path)> Containers(JsonArray list, string key, string prefix)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i]!.AsObject();
            var pointer = Pointer(prefix, key, i);
            yield return (item, key, pointer);
            foreach (var child in ChildKeys)
                if (item[child] is JsonArray children)
                    foreach (var entry in Containers(children, child, pointer)) yield return entry;
        }
    }

    private JsonArray ApplyContainers(JsonArray storedQuestions, JsonArray input, ExamRecordMatchResult match)
    {
        var localById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (item, key, path) in Containers(storedQuestions, "questions", "").ToList())
        {
            if (Str(item["stableId"]) is not { } id) continue;
            localById[id] = Str(item[IdentityKey(key)])!;
            _paths[id] = path;
            _stored[id] = item;
        }
        var outcomes = match.Outcomes.ToDictionary(o => o.Reference, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var created = match.Containers.Where(c => c.Created).Select(c => c.StableId).ToHashSet(StringComparer.Ordinal);
        var incoming = Containers(input, "questions", "").ToList();
        foreach (var (item, key, path) in incoming)
        {
            var reference = Str(item[IdentityKey(key)])!;
            if (!outcomes.TryGetValue(reference, out var outcome) || outcome.StableId is not { } id) continue;
            if (outcome.Outcome != ExamRecordMatchOutcome.Unresolved && !seen.Add(id))
                Fail(Codes.DuplicateStableId, path);
            if (created.Contains(id)) localById[id] = reference;
            if (localById.TryGetValue(id, out var existing)) _aliases[reference] = existing;
            else Fail(Codes.InvalidAlignment, path);
        }

        // Merge at the old pointer before retiring or moving anything so corrections cannot drift
        // to another position when an earlier sibling disappears in the same scoped batch.
        foreach (var (item, key, path) in incoming)
        {
            var reference = Str(item[IdentityKey(key)])!;
            if (!outcomes.TryGetValue(reference, out var result) || result.StableId is not { } id) continue;
            if (created.Contains(id))
            {
                _stored[id] = new JsonObject { [IdentityKey(key)] = reference, ["stableId"] = id };
                if (key == "responsePositions") _stored[id]["response"] = new JsonObject();
            }
            if (!_stored.TryGetValue(id, out var target)) continue;
            if (result.Outcome == ExamRecordMatchOutcome.Unresolved) continue;
            MergeFields(target, item, _paths.GetValueOrDefault(id, path), null);
            if (key == "sharedMarks" && target["value"] is null) Fail(Codes.InvalidRange, path);
        }
        foreach (var id in match.RetiredStableIds)
            if (_stored.Remove(id, out var retired) && retired.Parent is JsonArray array) array.Remove(retired);

        foreach (var container in match.Containers.OrderBy(c => c.Kind))
        {
            var id = container.StableId;
            if (!_stored.TryGetValue(id, out var node)) continue;
            if (container.ResolvedAlignment) node.Remove("unresolvedAlignment");
            if (container.Kind == ExamRecordContainerKind.Question)
            {
                if (node.Parent is null) storedQuestions.Add(node);
                continue;
            }
            var parentId = container.OwnerSubpartStableId ?? container.OwnerQuestionStableId;
            if (parentId is null || !_stored.TryGetValue(parentId, out var owner))
            {
                Fail(Codes.InvalidAlignment, "/delta/questions");
                continue;
            }
            var key = container.Kind switch
            {
                ExamRecordContainerKind.Subpart => "subparts",
                ExamRecordContainerKind.ResponsePosition => "responsePositions",
                ExamRecordContainerKind.SharedMark => "sharedMarks",
                _ => "scoreGroups"
            };
            var list = (owner[key] ??= new JsonArray()).AsArray();
            if (ReferenceEquals(list, node.Parent)) continue;
            if (node.Parent is JsonArray old) old.Remove(node);
            list.Add(node);
        }
        foreach (var membership in match.Memberships)
        {
            if (!_stored.TryGetValue(membership.ContainerStableId, out var group)) continue;
            var key = membership.Kind == ExamRecordContainerKind.ScoreGroup ? "members" : "appliesTo";
            if (membership.MemberStableIds.Any(id => !localById.ContainsKey(id)))
            {
                Fail(Codes.DanglingGroupMember, "/delta/questions");
                continue;
            }
            var refs = membership.MemberStableIds.Select(id => localById[id]).ToHashSet(StringComparer.Ordinal);
            if (group[key] is JsonArray prior)
            {
                if (refs.SetEquals(prior.Select(Str)!)) continue;
                if (!actor.IsAuthorizedCorrectionActor)
                {
                    Fail(Codes.InvalidCorrection, "/delta/questions");
                    continue;
                }
            }
            group[key] = new JsonArray(refs.Order(StringComparer.Ordinal).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        }
        foreach (var alignment in match.Alignments)
        {
            if (alignment.ContainerStableId is not { } id || !_stored.TryGetValue(id, out var target) ||
                target.ContainsKey("unresolvedAlignment")) continue;
            if (alignment.Sources.Count == 0) { Fail(Codes.InvalidAlignment, "/delta/questions"); continue; }
            var marker = new JsonObject
            {
                ["reason"] = ExamRecordWireNames.AlignmentReason(alignment.Reason),
                ["sources"] = System.Text.Json.JsonSerializer.SerializeToNode(alignment.Sources)
            };
            if (alignment.Candidates.Count > 1)
                marker["candidates"] = System.Text.Json.JsonSerializer.SerializeToNode(alignment.Candidates.Select(c => c.Reference));
            target["unresolvedAlignment"] = marker;
        }

        // The preview reports input shape. New IDs and server-generated provenance appear only after commit.
        foreach (var (item, key, _) in incoming)
        {
            var field = IdentityKey(key);
            var reference = Str(item[field])!;
            if (_aliases.TryGetValue(reference, out var canonical)) item[field] = canonical;
            if (outcomes.TryGetValue(reference, out var o) && o.Outcome == ExamRecordMatchOutcome.Matched) item["stableId"] = o.StableId;
            foreach (var memberKey in new[] { "members", "appliesTo" })
                if (item[memberKey] is JsonArray refs)
                    for (var i = 0; i < refs.Count; i++)
                        if (_aliases.TryGetValue(Str(refs[i])!, out var alias)) refs[i] = alias;
        }
        foreach (var (_, fact) in Facts(input).ToList())
        {
            fact.Remove("status");
            fact.Remove("recordedBy");
            fact.Remove("recordedAt");
        }
        return input.DeepClone().AsArray();
    }
}
