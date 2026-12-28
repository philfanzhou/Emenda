using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private bool FinalizeNode(SubmittedNode node, Resolution resolution)
    {
        if (resolution.Kind == ResolutionKind.Rejected)
        {
            AddOutcome(node, resolution);
            return false;
        }
        if (resolution.Kind == ResolutionKind.Unresolved)
        {
            MountAlignments(resolution);
            AddOutcome(node, resolution);
            return false;
        }
        if (resolution.Kind == ResolutionKind.Matched)
        {
            if (resolution.Existing is not null)
            {
                var existing = resolution.Existing;
                if (!ValidateFactAuthority(node.Node, out var authorityCode, out var authorityDetail))
                {
                    return Fail(node, resolution, authorityCode, authorityDetail);
                }
                if (!ValidateCorrections(node.Node, existing, out var correctionCode, out var correctionDetail))
                {
                    return Fail(node, resolution, correctionCode, correctionDetail);
                }
                if (!ValidateBlocking(node, resolution, out var blockCode, out var blockDetail))
                {
                    return Fail(node, resolution, blockCode, blockDetail);
                }
                if (!ValidateFreshBoundaryEvidence(node, resolution, out var freshCode, out var freshDetail))
                {
                    return Fail(node, resolution, freshCode, freshDetail);
                }
                var stableId = resolution.StableId ?? existing.StableId;
                if (stableId is not null)
                {
                    resolution.StableId = stableId;
                    _matchedStableIds.Add(stableId);
                    _submittedStableIdsByRef[node.Ref] = stableId;
                    if (resolution.OwnerChanged)
                        ApplyOwnerChange(existing, stableId, resolution.OwnerQuestionStableId, resolution.OwnerSubpartStableId);
                    if (existing.AlignmentReason is not null && CanResolveAlignment(node, existing))
                        _resolvedAlignmentIds.Add(stableId);
                    if (resolution.Membership is not null)
                        _membershipOverrides[stableId] = resolution.Membership.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
                }
            }
            AddOutcome(node, resolution);
            return true;
        }
        if (resolution.Kind == ResolutionKind.Created)
        {
            if (resolution.CreatedByLineage)
            {
                AddOutcome(node, resolution);
                return resolution.StableId is not null;
            }
            if (!ValidateFactAuthority(node.Node, out var authorityCode, out var authorityDetail))
            {
                return Fail(node, resolution, authorityCode, authorityDetail);
            }
            if (!ValidateCorrections(node.Node, null, out var correctionCode, out var correctionDetail))
            {
                return Fail(node, resolution, correctionCode, correctionDetail);
            }
            if (CitationIds(node.Node).Count == 0)
            {
                return Fail(node, resolution, ExamRecordRejectionCode.InvalidEvidence,
                    "a new container requires at least one archived evidence citation");
            }
            if (!ValidateBlocking(node, resolution, out var blockCode, out var blockDetail))
            {
                return Fail(node, resolution, blockCode, blockDetail);
            }
            if (!ValidateCreatedMarks(node, out var markCode, out var markDetail))
            {
                return Fail(node, resolution, markCode, markDetail);
            }
            var stableId = NewStableId();
            resolution.StableId = stableId;
            _createdLocalIds[stableId] = node.Ref;
            _createdContainers.Add(new ExamRecordResolvedContainer(
                stableId,
                node.Kind,
                ExamRecordJson.FactString(node.Node, "paperSection"),
                ExamRecordJson.FactString(node.Node, "printedNumber"),
                ExamRecordJson.FactString(node.Node, "printedPath"),
                ExamRecordJson.FactString(node.Node, "printedLabel"),
                resolution.OwnerQuestionStableId,
                resolution.OwnerSubpartStableId,
                Created: true,
                Matched: false,
                DeclaredButUncaptured: false,
                ResolvedAlignment: false,
                Lineage: null));
            _submittedStableIdsByRef[node.Ref] = stableId;
            if (resolution.Membership is not null)
                _membershipOverrides[stableId] = resolution.Membership.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            AddOutcome(node, resolution);
            return true;
        }
        AddOutcome(node, resolution);
        return false;
    }

    private bool Fail(SubmittedNode node, Resolution resolution, ExamRecordRejectionCode code, string detail)
    {
        resolution.Kind = ResolutionKind.Rejected;
        resolution.Rejection = code;
        resolution.Detail = detail;
        AddOutcome(node, resolution);
        return false;
    }

    private void MountAlignments(Resolution resolution)
    {
        foreach (var alignment in resolution.Alignments)
        {
            if (alignment.ContainerStableId is not { Length: > 0 } stableId) continue;
            if (_base.Retired.Contains(stableId) || _retiredPredecessors.Contains(stableId) || _retiredDependents.Contains(stableId))
                continue;
            if (_resolvedAlignmentIds.Contains(stableId)) continue;
            if (_mountedAlignments.ContainsKey(stableId)) continue;
            _mountedAlignments[stableId] = alignment;
            _recordedAlignments.Add(alignment);
        }
    }

    private void IncludeBaseAlignments()
    {
        foreach (var container in _base.All)
        {
            if (container.StableId is not { Length: > 0 } stableId) continue;
            if (container.AlignmentReason is null) continue;
            if (_resolvedAlignmentIds.Contains(stableId)) continue;
            if (_retiredAll.Contains(stableId)) continue;
            if (_mountedAlignments.ContainsKey(stableId)) continue;
            var marker = container.Node["unresolvedAlignment"] as JsonObject;
            var candidates = new List<ExamRecordAlignmentCandidate>();
            if (marker?["candidates"] is JsonArray list)
            {
                foreach (var item in list)
                {
                    string? reference = null;
                    string? candidateStableId = null;
                    if (item is JsonValue value && value.TryGetValue<string>(out var text)) reference = text;
                    else if (item is JsonObject candidateObject)
                    {
                        reference = ExamRecordJson.StringMember(candidateObject, "ref");
                        candidateStableId = ExamRecordJson.StringMember(candidateObject, "stableId");
                    }
                    if (reference is null && candidateStableId is null) continue;
                    BaseContainer? target = null;
                    if (candidateStableId is not null && _base.ByStableId.TryGetValue(candidateStableId, out var byStable))
                        target = byStable;
                    else if (reference is not null && _base.ByStableId.TryGetValue(reference, out var byId))
                        target = byId;
                    else if (reference is not null && _base.ByRefAny.TryGetValue(reference, out var byRef))
                        target = byRef;
                    if (target?.StableId is not { Length: > 0 } targetId) continue;
                    candidates.Add(new ExamRecordAlignmentCandidate(targetId, target.Ref, target.Kind));
                }
            }
            _recordedAlignments.Add(new ExamRecordRecordedAlignment(
                stableId,
                container.Ref,
                container.AlignmentReason.Value,
                container.AlignmentSources.ToList(),
                candidates,
                marker is null ? null : ExamRecordJson.StringMember(marker, "note")));
        }
    }

    private void ApplyOwnerChange(BaseContainer existing, string stableId, string? ownerQuestion, string? ownerSubpart)
    {
        _ownerOverrides[stableId] = (ownerQuestion, ownerSubpart);
        foreach (var container in _base.SharedMarks.Concat(_base.ScoreGroups))
        {
            if (container.StableId is not { Length: > 0 } containerId) continue;
            var members = ResolveBaseMembers(container);
            if (!members.Contains(stableId, StringComparer.Ordinal)) continue;
            if (!_droppedMemberships.TryGetValue(containerId, out var dropped))
            {
                dropped = new HashSet<string>(StringComparer.Ordinal);
                _droppedMemberships[containerId] = dropped;
            }
            dropped.Add(stableId);
            AddDetached(container, [stableId], "owner_changed");
        }
    }

    private bool ValidateCreatedMarks(SubmittedNode node, out ExamRecordRejectionCode code, out string detail)
    {
        code = ExamRecordRejectionCode.StaleLineage;
        detail = "";
        if (!ExamRecordJson.HasMarks(node.Node)) return true;
        var marks = new List<JsonObject>();
        CollectMarksFacts(node.Node, marks);
        if (marks.Count == 0 || marks.Any(fact => !FreshBoundaryCitationInFact(fact)))
        {
            detail = "a mark on a new boundary requires fresh verified evidence";
            return false;
        }
        return true;
    }
}
