using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Emenda.Host.Services.Records.ExamRecordJson;
using Codes = Emenda.Host.Services.Records.ExamRecordRuleCodes;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordMerge
{
    private static readonly Regex LocalRef = new(@"\A[A-Za-z0-9][A-Za-z0-9._:-]{0,63}\z", RegexOptions.CultureInvariant);
    private static bool ValidId(JsonNode? node) => Str(node) is { } id && LocalRef.IsMatch(id);

    // Validate the authored shape before binding any trusted metadata. E05 checks member names,
    // aggregate rules and evidence. This pass checks the types of the sparse input fields.
    private void InspectInput(JsonObject input, string path)
    {
        foreach (var (key, node) in input)
        {
            var pointer = Pointer(path, key);
            switch (key)
            {
                case "externalLinks" or "unresolvedAlignment" or "recordedAt" or "recordedBy" or "status":
                    Fail(Codes.FalseConfirmation, pointer);
                    break;
                case "id" or "ref" or "stableId":
                    if (!ValidId(node)) Fail(Codes.InvalidAlignment, pointer);
                    break;
                case "questions" or "responsePositions" or "subparts" or "observations" or "originalMarking" or
                    "reviewMarking" or "scoreGroups" or "sharedMarks" or "images" or "missingEvidence":
                    if (node is not JsonArray array)
                    {
                        Fail(Codes.InvalidRange, pointer);
                        break;
                    }
                    for (var i = 0; i < array.Count; ++i)
                    {
                        var itemPath = Pointer(pointer, i);
                        if (array[i] is not JsonObject item) Fail(Codes.InvalidRange, itemPath);
                        else if (key == "missingEvidence") InspectFact(item, key, itemPath);
                        else if (key == "images")
                        {
                            if (Str(item["ref"]) is null || Str(item["digest"]) is null ||
                                Str(item["mediaType"]) is not ("image/png" or "image/jpeg"))
                                Fail(Codes.InvalidImageReference, itemPath);
                        }
                        else
                        {
                            var member = key is "questions" or "subparts" or "responsePositions" ? "ref" : "id";
                            if (!ValidId(item[member])) Fail(Codes.InvalidAlignment, itemPath);
                            if (key is "originalMarking" or "reviewMarking" && item["value"] is null ||
                                key == "observations" && item["text"] is null)
                                Fail(Codes.InvalidRange, itemPath);
                            InspectInput(item, itemPath);
                        }
                    }
                    break;
                case "members" or "appliesTo":
                    if (node is not JsonArray { Count: > 0 } members || members.Any(n => !ValidId(n)))
                        Fail(Codes.InvalidAlignment, pointer);
                    break;
                case "lineage":
                    if (node is not JsonObject || !actor.IsAuthorizedCorrectionActor)
                        Fail(Codes.StaleLineage, pointer);
                    break;
                case "evidence":
                    if (node is not JsonArray descriptors || descriptors.Any(n => n is not JsonObject e || !ValidId(e["id"]) ||
                        Str(e["sourceVersion"]) is not { Length: > 0 and <= 128 } ||
                        e.ContainsKey("note") && Str(e["note"]) is not { Length: <= 2000 }))
                        Fail(Codes.InvalidEvidence, pointer);
                    break;
                case "response" or "recordContext":
                    if (node is not JsonObject child)
                        Fail(Codes.InvalidRange, pointer);
                    else if (key == "recordContext" && child.Count > 0 && !actor.IsAuthorizedCorrectionActor)
                        Fail(Codes.FalseConfirmation, pointer);
                    else InspectInput(child, pointer);
                    break;
                default:
                    if (node is JsonObject fact) InspectFact(fact, key, pointer);
                    else Fail(Codes.InvalidRange, pointer);
                    break;
            }
        }
    }

    private void InspectFact(JsonObject input, string field, string pointer)
    {
        if (input.ContainsKey("recordedAt") || input.ContainsKey("recordedBy") || input.ContainsKey("status"))
            Fail(Codes.FalseConfirmation, pointer);
        var origin = Str(input["origin"]);
        if (origin switch
        {
            "human_confirmation" => actor.Role != "teacher",
            "original_evidence" => !actor.IsService,
            "correction" => !actor.IsAuthorizedCorrectionActor && actor.Role != "agent",
            "transcription" or "review" or "derivation" => false,
            _ => true
        }) Fail(Codes.FalseConfirmation, pointer + "/origin");
        if ((origin == "correction") != input.ContainsKey("supersedes"))
            Fail(Codes.InvalidCorrection, pointer);
        if (input["evidence"] is not JsonArray evidence || !ValidReferences(evidence) ||
            origin != "derivation" && evidence.Count == 0)
            Fail(Codes.FactEvidenceRequired, pointer + "/evidence");
        if (input.ContainsKey("supersedes") &&
            (input["supersedes"] is not JsonObject previous || previous["evidence"] is not JsonArray { Count: > 0 } support ||
             !ValidReferences(support) || Str(previous["path"]) is not { Length: <= 512 }))
            Fail(Codes.InvalidCorrection, pointer);
        if (!ValidValue(field, input["value"]) ||
            input.ContainsKey("note") && Str(input["note"]) is not { Length: <= 2000 })
            Fail(Codes.InvalidRange, pointer + "/value");
    }

    private static bool ValidReferences(JsonArray refs) => refs.Count <= 64 && refs.All(ValidId) &&
        refs.Select(Str).Distinct(StringComparer.Ordinal).Count() == refs.Count;

    private static bool ValidValue(string key, JsonNode? value)
    {
        var s = Str(value);
        return key switch
        {
            "value" or "maximum" or "maximumScore" or "earned" => Num(value) != null,
            "stage" => s is "formal_exam" or "mock_exam" or "practice" or "retake" or "other",
            "independence" => s is "independent" or "assisted" or "supervised" or "other",
            "help" => s is "none" or "hint" or "partial_solution" or "full_solution" or "other",
            "attemptCount" => Int(value) > 0,
            "performanceTime" => value is JsonObject time && Int(time["seconds"]) >= 0 &&
                Str(time["precision"]) is "exact" or "rounded" or "approximate",
            "reviewOrigin" => s is "teacher" or "school" or "learner" or "agent" or "service" or "other",
            "markOrigin" => s is "teacher" or "school" or "learner" or "agent" or "none" or "other",
            "scoreStatus" => s is "recorded" or "provisional" or "unscored" or "pending" or "other",
            "confirmationScope" => s is "none" or "selected_facts" or "full_record" or "other",
            "state" => s is "answered" or "blank_answer_line" or "no_final_answer" or "missing_answer_region"
                or "unreadable" or "answer_outside_box" or "pending" or "other",
            "uncertainty" => s is "none" or "illegible" or "ambiguous" or "competing_readings" or "incomplete",
            "missingEvidence" => s is "missing_page" or "missing_region" or "unreadable" or "unchecked" or "pending_review" or "other",
            "basis" => s is "recorded" or "direct" or "reconstructed" or "estimated",
            "kind" => s is "strength" or "gap" or "error" or "note" or "other",
            _ => s != null
        };
    }

    private void NormalizeEvidence(JsonObject input, JsonArray stored, ExamRecordValidationContext context)
    {
        var byId = stored.OfType<JsonObject>().ToDictionary(n => Str(n["id"])!, StringComparer.Ordinal);
        var pages = scope.CurrentPages!.ToDictionary(page => page.PageId, StringComparer.OrdinalIgnoreCase);
        void CheckPriorCitation(string id)
        {
            if (!byId.TryGetValue(id, out var e)) return;
            if (!pages.TryGetValue(Str(e["pageId"])!, out var page) ||
                page.Digest != Str(e["sourceDigest"]) ||
                page.SourceVersion != null && page.SourceVersion != Str(e["sourceVersion"]))
                Fail(Codes.StaleEvidence, "/delta", new Dictionary<string, object?> { ["evidenceId"] = id });
            if (e["locator"] is JsonObject locator && Str(locator["kind"]) == "verified_crop" &&
                context.AuthorizedRegions is { } regions &&
                (!Guid.TryParse(Str(locator["regionId"]), out var regionId) || !regions.TryGetValue(regionId, out var region) ||
                 region.CropDigest != Str(locator["cropDigest"]) || region.PageId.ToString() != Str(e["pageId"])))
                Fail(Codes.StaleAnnotation, "/delta", new Dictionary<string, object?> { ["evidenceId"] = id });
        }
        var byShape = new Dictionary<string, string>(StringComparer.Ordinal);
        static string Key(JsonObject e)
        {
            var shape = e.DeepClone().AsObject();
            shape.Remove("id");
            // A different description of an existing crop cannot be fresh correction evidence.
            shape.Remove("note");
            return Canonical(shape);
        }
        foreach (var (id, entry) in byId) byShape.TryAdd(Key(entry), id);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var fresh = new JsonArray();
        if (input["evidence"] is JsonArray proposals)
        {
            foreach (var e in proposals.OfType<JsonObject>())
            {
                var id = Str(e["id"])!;
                if (byId.TryGetValue(id, out var original) && !JsonNode.DeepEquals(original, e))
                {
                    Fail(Codes.StaleEvidence, "/delta/evidence");
                    continue;
                }
                if (byShape.TryGetValue(Key(e), out var alias))
                {
                    if (byId.TryGetValue(id, out var same) && JsonNode.DeepEquals(same, e)) continue;
                    names[id] = alias;
                }
                else
                {
                    byShape.Add(Key(e), id);
                    _fresh.Add(id);
                    fresh.Add(e.DeepClone());
                }
            }
            input["evidence"] = fresh;
        }
        void Rewrite(JsonNode? node)
        {
            if (node is JsonArray values)
            {
                foreach (var value in values) Rewrite(value);
            }
            if (node is not JsonObject obj) return;
            if (obj["evidence"] is JsonArray refs)
                for (var i = 0; i < refs.Count; i++)
                    if (Str(refs[i]) is { } id)
                    {
                        var canonical = names.GetValueOrDefault(id, id);
                        refs[i] = canonical;
                        CheckPriorCitation(canonical);
                    }
            foreach (var child in obj) Rewrite(child.Value);
            if (obj.ContainsKey("origin")) Stamp(obj);
        }
        Rewrite(input["recordContext"]);
        Rewrite(input["questions"]);
        Rewrite(_locations);
        Rewrite(_ruleCitations);
        if (_scoreInputs != null)
            foreach (var row in _scoreInputs.OfType<JsonObject>())
                if (Str(row["evidence"]) is { } id) row["evidence"] = names.GetValueOrDefault(id, id);
    }
}
