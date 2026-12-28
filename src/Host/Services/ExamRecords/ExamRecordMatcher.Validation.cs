using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private sealed class CitationCheck
    {
        public List<string> Ids { get; } = new();
        public List<EvidenceDescriptorInfo> Descriptors { get; } = new();
        public ExamRecordRejectionCode? Rejection { get; set; }
        public ExamRecordAlignmentReason? UnresolvedReason { get; set; }
        public string? Detail { get; set; }
        public List<string> Sources { get; } = new();
    }

    private CitationCheck CheckCitations(JsonObject node)
    {
        var check = new CitationCheck();
        var ids = new List<string>();
        ExamRecordJson.CollectEvidenceIds(node, ids);
        foreach (var id in ids.Distinct(StringComparer.Ordinal)) check.Ids.Add(id);
        foreach (var id in check.Ids)
        {
            if (_evidenceErrors.TryGetValue(id, out var error))
            {
                if (error.Error == EvidenceError.MissingSource)
                {
                    check.Sources.Add(id);
                    if (check.Rejection is null && check.UnresolvedReason is null)
                    {
                        check.UnresolvedReason = ExamRecordAlignmentReason.MissingSource;
                        check.Detail = error.Detail;
                    }
                }
                else
                {
                    var code = error.Error == EvidenceError.StaleSource
                        ? ExamRecordRejectionCode.StaleSource
                        : ExamRecordRejectionCode.InvalidEvidence;
                    if (check.Rejection is null || check.Rejection == ExamRecordRejectionCode.InvalidEvidence)
                    {
                        check.Rejection = code;
                        check.Detail = error.Detail;
                    }
                }
                continue;
            }
            if (!_evidence.TryGetValue(id, out var descriptor))
            {
                check.Rejection ??= ExamRecordRejectionCode.InvalidEvidence;
                check.Detail ??= "cited evidence id is not defined in the base snapshot or this submission";
                continue;
            }
            check.Descriptors.Add(descriptor);
        }
        if (check.Rejection is not null) check.UnresolvedReason = null;
        return check;
    }

    private bool HasFreshBoundaryCitation(JsonObject node)
    {
        var ids = new List<string>();
        ExamRecordJson.CollectEvidenceIds(node, ids);
        return ids.Any(id => _freshBoundaryEvidenceIds.Contains(id));
    }

    private bool FreshBoundaryCitationInFact(JsonObject fact)
    {
        foreach (var id in ExamRecordJson.FactEvidenceIds(fact))
            if (_freshBoundaryEvidenceIds.Contains(id)) return true;
        return false;
    }

    private IReadOnlyList<ExamRecordEvidenceBinding> BindEvidenceIds(IEnumerable<string> ids, out bool anyMissing)
    {
        anyMissing = false;
        var bindings = new List<ExamRecordEvidenceBinding>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (_evidence.TryGetValue(id, out var descriptor))
                bindings.Add(descriptor.ToBinding());
            else if (_base.EvidenceById.TryGetValue(id, out var baseDescriptor))
                bindings.Add(baseDescriptor.ToBinding());
            else
                anyMissing = true;
        }
        return bindings;
    }

    private bool ValidateFactAuthority(JsonObject node, out ExamRecordRejectionCode code, out string detail)
    {
        code = ExamRecordRejectionCode.Unauthorized;
        detail = "";
        if (_actor.IsAuthorizedCorrectionActor) return true;
        foreach (var fact in ExamRecordJson.Facts(node))
        {
            var origin = ExamRecordJson.StringMember(fact, "origin");
            var status = ExamRecordJson.StringMember(fact, "status");
            if (origin is "human_confirmation" or "original_evidence" ||
                origin is "review" or "correction" && status != "unverified")
            {
                detail = "agent readings, review suggestions and proposed corrections must remain unverified";
                return false;
            }
            if (status is "verified")
            {
                detail = "an agent records unverified readings; verification is recorded by the service or an authorized teacher";
                return false;
            }
        }
        return true;
    }

    private bool ValidateCorrections(JsonObject node, BaseContainer? existing, out ExamRecordRejectionCode code, out string detail)
    {
        code = ExamRecordRejectionCode.InvalidCorrection;
        detail = "";
        foreach (var fact in ExamRecordJson.Facts(node))
        {
            if (ExamRecordJson.StringMember(fact, "origin") != "correction") continue;
            var proposed = _actor.Role == "agent" && ExamRecordJson.StringMember(fact, "status") == "unverified";
            if (!_actor.IsAuthorizedCorrectionActor && !proposed)
            {
                code = ExamRecordRejectionCode.Unauthorized;
                detail = "only an authorized teacher or the service may record a verified correction";
                return false;
            }
            if (existing is null || string.IsNullOrEmpty(existing.StableId))
            {
                detail = "a correction requires a preceding stored container and field";
                return false;
            }
            if (fact["supersedes"] is not JsonObject supersedes ||
                ExamRecordJson.StringMember(supersedes, "path") is not { Length: > 0 } path ||
                !path.StartsWith('/') ||
                supersedes["evidence"] is not JsonArray justification ||
                justification.Count == 0)
            {
                detail = "a correction requires a supersedes path and justifying evidence";
                return false;
            }
            var justificationIds = new List<string>();
            foreach (var item in justification)
                if (item is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0)
                    justificationIds.Add(id);
            if (justificationIds.Count == 0)
            {
                detail = "a correction requires justifying evidence";
                return false;
            }
            foreach (var id in justificationIds)
            {
                if (_evidenceErrors.ContainsKey(id) || !_evidence.ContainsKey(id))
                {
                    detail = "correction evidence is not a valid evidence descriptor in this submission or the base snapshot";
                    return false;
                }
            }
            if (!justificationIds.Any(id => _newEvidence.Any(binding => string.Equals(binding.Id, id, StringComparison.Ordinal))))
            {
                detail = "a correction requires justifying evidence beyond the evidence already stored";
                return false;
            }
            if (!path.StartsWith(existing.JsonPath + "/", StringComparison.Ordinal))
            {
                detail = "supersedes path names a field outside the corrected container";
                return false;
            }
            var target = ResolveJsonPointer(_scope.BaseBody, path);
            if (target is not JsonObject targetFact || !ExamRecordJson.IsFact(targetFact))
            {
                detail = "supersedes path does not name a fact in the preceding snapshot";
                return false;
            }
            if (proposed && (existing.Kind != ExamRecordContainerKind.ResponsePosition ||
                !path.StartsWith(existing.JsonPath + "/response/", StringComparison.Ordinal) ||
                ExamRecordJson.StringMember(targetFact, "status") != "unverified"))
            {
                code = ExamRecordRejectionCode.Unauthorized;
                detail = "an agent can propose a correction only to an unverified response reading";
                return false;
            }
            if (supersedes["previousValue"] is { } previous && targetFact["value"] is { } current &&
                !JsonNode.DeepEquals(previous, current))
            {
                detail = "supersedes.previousValue does not match the stored value";
                return false;
            }
        }
        return true;
    }

    private static JsonNode? ResolveJsonPointer(JsonNode root, string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/') return null;
        JsonNode? current = root;
        foreach (var raw in path[1..].Split('/'))
        {
            var token = raw.Replace("~1", "/").Replace("~0", "~");
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(token, out var next)) return null;
                current = next;
            }
            else if (current is JsonArray array)
            {
                if (!int.TryParse(token, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var index) ||
                    index < 0 || index >= array.Count)
                    return null;
                current = array[index];
            }
            else return null;
        }
        return current;
    }

    private bool HasAlignment(BaseContainer container)
    {
        if (container.StableId is { Length: > 0 } stableId && _resolvedAlignmentIds.Contains(stableId))
            return false;
        if (container.AlignmentReason is not null) return true;
        if (container.StableId is { Length: > 0 } id && _mountedAlignments.ContainsKey(id)) return true;
        return false;
    }

    private bool IsBlocked(BaseContainer? container)
    {
        if (container is null) return false;
        if (HasAlignment(container)) return true;
        if (container.OwnerSubpart is not null && HasAlignment(container.OwnerSubpart)) return true;
        if (container.OwnerQuestion is not null && HasAlignment(container.OwnerQuestion)) return true;
        return false;
    }

    private bool IsScopeBlocked(string? stableId)
    {
        if (stableId is null) return false;
        return _base.ByStableId.TryGetValue(stableId, out var container) && IsBlocked(container);
    }

    private static bool HasBlockedChange(JsonObject node, ExamRecordContainerKind kind)
    {
        if (ExamRecordJson.HasMarks(node)) return true;
        if (node.ContainsKey("lineage")) return true;
        if (kind is ExamRecordContainerKind.SharedMark or ExamRecordContainerKind.ScoreGroup) return true;
        if (node.ContainsKey("appliesTo") || node.ContainsKey("members")) return true;
        return ExamRecordJson.HasVerifiedFact(node);
    }

    private bool CanResolveAlignment(SubmittedNode node, BaseContainer existing)
    {
        if (existing.AlignmentReason is null) return false;
        if (existing.StableId is { Length: > 0 } id && _resolvedAlignmentIds.Contains(id)) return false;
        if (!_actor.IsAuthorizedCorrectionActor) return false;
        if (node.Node.ContainsKey("lineage")) return false;
        if (ExamRecordJson.HasMarks(node.Node)) return false;
        if (node.Kind is ExamRecordContainerKind.SharedMark or ExamRecordContainerKind.ScoreGroup) return false;
        return HasFreshBoundaryCitation(node.Node);
    }

    private bool ValidateBlocking(SubmittedNode node, Resolution resolution, out ExamRecordRejectionCode code, out string detail)
    {
        code = ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope;
        detail = "";
        var blocked = false;
        if (resolution.Existing is not null) blocked = IsBlocked(resolution.Existing);
        else if (resolution.OwnerSubpartStableId is not null && IsScopeBlocked(resolution.OwnerSubpartStableId)) blocked = true;
        else if (resolution.OwnerQuestionStableId is not null && IsScopeBlocked(resolution.OwnerQuestionStableId)) blocked = true;

        if (!blocked) return true;
        if (resolution.Existing is not null && CanResolveAlignment(node, resolution.Existing)) return true;
        if (!HasBlockedChange(node.Node, node.Kind)) return true;
        detail = "marks, scores, scoring membership, verified promotion, split and merge are blocked on a scope carrying unresolvedAlignment";
        return false;
    }

    private bool ValidateFreshBoundaryEvidence(SubmittedNode node, Resolution resolution, out ExamRecordRejectionCode code, out string detail)
    {
        code = ExamRecordRejectionCode.StaleLineage;
        detail = "";
        var requiresFresh = resolution.CreatedByLineage || resolution.OwnerChanged;
        if (!requiresFresh) return true;
        // On new boundaries every mark and every verified fact must cite fresh boundary evidence.
        if (ExamRecordJson.HasMarks(node.Node))
        {
            var markFacts = new List<JsonObject>();
            CollectMarksFacts(node.Node, markFacts);
            if (markFacts.Count == 0 || markFacts.Any(fact => !FreshBoundaryCitationInFact(fact)))
            {
                detail = "a mark on a new boundary requires fresh verified evidence";
                return false;
            }
        }
        foreach (var fact in ExamRecordJson.Facts(node.Node))
        {
            if (ExamRecordJson.StringMember(fact, "status") != "verified") continue;
            if (!FreshBoundaryCitationInFact(fact))
            {
                detail = "a verified judgment on a new boundary requires fresh verified evidence";
                return false;
            }
        }
        return true;
    }

    private static void CollectMarksFacts(JsonObject container, List<JsonObject> facts)
    {
        foreach (var member in new[] { "originalMarking", "reviewMarking" })
        {
            if (container[member] is not JsonArray marks) continue;
            foreach (var mark in marks.OfType<JsonObject>())
                foreach (var (key, value) in mark)
                    if (key != "id" && value is JsonObject fact && ExamRecordJson.IsFact(fact))
                        facts.Add(fact);
        }
    }

    private bool HasAcceptedFreshAllocation(JsonObject node)
    {
        if (ExamRecordJson.HasMarks(node))
        {
            var marks = new List<JsonObject>();
            CollectMarksFacts(node, marks);
            if (marks.Count > 0 && marks.All(FreshBoundaryCitationInFact)) return true;
        }
        foreach (var fact in ExamRecordJson.Facts(node))
            if (ExamRecordJson.StringMember(fact, "status") == "verified" && FreshBoundaryCitationInFact(fact))
                return true;
        return false;
    }
}
