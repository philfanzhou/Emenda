using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private void ProcessSharedMark(SubmittedNode node, bool allowUnresolvedOwner) =>
        ProcessMembershipContainer(node, allowUnresolvedOwner);

    private void ProcessScoreGroup(SubmittedNode node, bool allowUnresolvedOwner) =>
        ProcessMembershipContainer(node, allowUnresolvedOwner);

    private void ProcessMembershipContainer(SubmittedNode node, bool allowUnresolvedOwner)
    {
        if (!Precheck(node, out var rejected))
        {
            AddOutcome(node, rejected);
            return;
        }
        if (node.Node.ContainsKey("lineage"))
        {
            ProcessLineageNode(node);
            return;
        }
        var res = NewResolution(node);
        var ownerQuestion = node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question);
        BaseContainer? existing = null;
        var handled = false;
        if (node.StableId is not null ||
            _base.ByRef.ContainsKey((node.Kind, node.Ref)) ||
            _scope.EarlierReceipts.Any(receipt => receipt.ReferencesToStableIds.ContainsKey(node.Ref)) ||
            _scope.ForeignLocalRefs.Contains(node.Ref) || _scope.ExpiredLocalRefs.Contains(node.Ref))
        {
            ResolveExistingReference(node, res, out handled);
            if (handled)
            {
                if (res.Kind != ResolutionKind.Matched || res.Existing is null)
                {
                    AddOutcome(node, res);
                    return;
                }
                existing = res.Existing;
                ownerQuestion ??= existing.OwnerQuestion?.StableId;
                res.OwnerQuestionStableId = existing.OwnerQuestion?.StableId;
            }
        }
        if (existing is null)
        {
            if (ownerQuestion is null)
            {
                Fail(node, res, ExamRecordRejectionCode.InvalidReference,
                    "a new shared mark or score group requires a resolved owning question");
                return;
            }
            res.Kind = ResolutionKind.Created;
            res.OwnerQuestionStableId = ownerQuestion;
        }

        var citations = CheckCitations(node.Node);
        if (citations.Rejection is not null || citations.UnresolvedReason is not null)
        {
            var failed = ApplyCitationFailure(node, res, citations);
            if (failed.Kind == ResolutionKind.Unresolved) MountAlignments(failed);
            AddOutcome(node, failed);
            return;
        }
        if (!ValidateFactAuthority(node.Node, out var authorityCode, out var authorityDetail))
        {
            Fail(node, res, authorityCode, authorityDetail);
            return;
        }
        if (!ValidateCorrections(node.Node, existing, out var correctionCode, out var correctionDetail))
        {
            Fail(node, res, correctionCode, correctionDetail);
            return;
        }
        if (!ValidateBlocking(node, res, out var blockCode, out var blockDetail))
        {
            Fail(node, res, blockCode, blockDetail);
            return;
        }

        var memberKey = node.Kind == ExamRecordContainerKind.SharedMark ? "appliesTo" : "members";
        if (node.Node.ContainsKey(memberKey))
        {
            var rawRefs = ExamRecordJson.MemberRefs(node.Node, memberKey).ToList();
            if (rawRefs.Count == 0)
            {
                Fail(node, res, ExamRecordRejectionCode.InvalidReference,
                    "membership requires at least one member reference");
                return;
            }
            if (rawRefs.Count != rawRefs.Distinct(StringComparer.Ordinal).Count())
            {
                Fail(node, res, ExamRecordRejectionCode.DuplicateMember,
                    "the same member reference appears more than once");
                return;
            }
            if (ownerQuestion is null)
            {
                Fail(node, res, ExamRecordRejectionCode.InvalidReference,
                    "membership requires a resolved owning question");
                return;
            }
            var memberIds = new List<string>();
            foreach (var raw in rawRefs)
            {
                if (!ResolveMemberReference(raw, ownerQuestion, node.Kind, out var memberStableId,
                        out var memberError, out var memberDetail))
                {
                    Fail(node, res, memberError ?? ExamRecordRejectionCode.InvalidReference,
                        memberDetail ?? "a member reference did not resolve");
                    return;
                }
                if (memberIds.Contains(memberStableId!, StringComparer.Ordinal))
                {
                    Fail(node, res, ExamRecordRejectionCode.DuplicateMember,
                        "the same container appears more than once in membership");
                    return;
                }
                if (IsBlockedStableId(memberStableId!))
                {
                    Fail(node, res, ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope,
                        "membership on a scope carrying unresolvedAlignment is blocked");
                    return;
                }
                memberIds.Add(memberStableId!);
            }
            if (node.Kind == ExamRecordContainerKind.SharedMark && memberIds.Count < 2)
            {
                Fail(node, res, ExamRecordRejectionCode.SharedMarkNeverMergesPositions,
                    "a shared mark applies to two or more response positions and never merges positions into one");
                return;
            }
            if (memberIds.Any(id => _freshBoundaryContainerIds.Contains(id)) && !HasFreshBoundaryCitation(node.Node))
            {
                Fail(node, res, ExamRecordRejectionCode.StaleLineage,
                    "membership on a new boundary requires fresh verified evidence");
                return;
            }
            foreach (var memberId in memberIds)
                if (_freshBoundaryContainerIds.Contains(memberId)) _allocatedBoundaryIds.Add(memberId);
            res.Membership = memberIds;
        }
        else if (existing is null)
        {
            Fail(node, res, ExamRecordRejectionCode.InvalidReference,
                "a new shared mark or score group requires membership");
            return;
        }

        FinalizeNode(node, res);
    }

    private bool IsBlockedStableId(string stableId)
    {
        if (_base.ByStableId.TryGetValue(stableId, out var container) && IsBlocked(container)) return true;
        return _mountedAlignments.ContainsKey(stableId);
    }

    private static bool MemberAllowed(ExamRecordContainerKind ownerKind, ExamRecordContainerKind memberKind) =>
        ownerKind == ExamRecordContainerKind.SharedMark
            ? memberKind == ExamRecordContainerKind.ResponsePosition
            : memberKind is ExamRecordContainerKind.ResponsePosition or ExamRecordContainerKind.SharedMark;

    private bool TryDescribeMember(string stableId, out ExamRecordContainerKind kind, out string? ownerQuestion)
    {
        if (_base.ByStableId.TryGetValue(stableId, out var baseContainer))
        {
            kind = baseContainer.Kind;
            ownerQuestion = baseContainer.OwnerQuestion?.StableId;
            return true;
        }
        var created = _createdContainers.FirstOrDefault(container =>
            string.Equals(container.StableId, stableId, StringComparison.Ordinal));
        if (created is not null)
        {
            kind = created.Kind;
            ownerQuestion = created.OwnerQuestionStableId;
            return true;
        }
        kind = default;
        ownerQuestion = null;
        return false;
    }

    private bool ResolveMemberReference(string reference, string ownerQuestionStableId, ExamRecordContainerKind ownerKind,
        out string? memberStableId, out ExamRecordRejectionCode? rejection, out string? detail)
    {
        memberStableId = null;
        rejection = null;
        detail = null;
        if (!ExamRecordJson.IsLocalId(reference))
        {
            rejection = ExamRecordRejectionCode.InvalidReference;
            detail = "member reference is not a document-local reference";
            return false;
        }
        foreach (var receipt in _scope.EarlierReceipts)
        {
            if (!receipt.ReferencesToStableIds.TryGetValue(reference, out var mapped)) continue;
            if (!string.Equals(receipt.ActivityId, _scope.ActivityId, StringComparison.Ordinal))
            {
                rejection = ExamRecordRejectionCode.ForeignReference;
                detail = "the member reference was issued for another learner activity";
                return false;
            }
            if (receipt.BaseRevision != _scope.BaseRevision)
            {
                rejection = ExamRecordRejectionCode.ExpiredReference;
                detail = "the member reference was issued against another base revision";
                return false;
            }
            reference = mapped;
            break;
        }
        if (_base.Retired.Contains(reference) || _retiredPredecessors.Contains(reference) ||
            _retiredDependents.Contains(reference) || _retiredAll.Contains(reference) ||
            _scope.RetiredStableIds.Contains(reference))
        {
            rejection = ExamRecordRejectionCode.RetiredStableId;
            detail = "a retired identifier cannot be a member";
            return false;
        }
        if (_scope.ForeignLocalRefs.Contains(reference) || _scope.ForeignStableIds.Contains(reference))
        {
            rejection = ExamRecordRejectionCode.ForeignReference;
            detail = "the member reference belongs to another learner activity";
            return false;
        }
        if (_scope.ExpiredLocalRefs.Contains(reference))
        {
            rejection = ExamRecordRejectionCode.ExpiredReference;
            detail = "the member reference was issued against another base revision";
            return false;
        }
        string? resolved = null;
        if (_submittedStableIdsByRef.TryGetValue(reference, out var submittedId)) resolved = submittedId;
        else if (TryDescribeMember(reference, out _, out _)) resolved = reference;
        else
        {
            var allowedKinds = ownerKind == ExamRecordContainerKind.SharedMark
                ? new[] { ExamRecordContainerKind.ResponsePosition }
                : new[] { ExamRecordContainerKind.ResponsePosition, ExamRecordContainerKind.SharedMark };
            foreach (var kind in allowedKinds)
            {
                if (!_base.ByRef.TryGetValue((kind, reference), out var byRef)) continue;
                if (string.Equals(byRef.OwnerQuestion?.StableId, ownerQuestionStableId, StringComparison.Ordinal))
                {
                    memberStableId = byRef.StableId;
                    return memberStableId is not null;
                }
                rejection = ExamRecordRejectionCode.CrossScopeTarget;
                detail = "the member belongs to another question";
                return false;
            }
            if (_base.ByRefAny.TryGetValue(reference, out var wrong))
            {
                rejection = MemberAllowed(ownerKind, wrong.Kind)
                    ? ExamRecordRejectionCode.CrossScopeTarget
                    : ExamRecordRejectionCode.KindMismatch;
                detail = "the member reference names another container that cannot be a member of this container";
                return false;
            }
            rejection = ExamRecordRejectionCode.InvalidReference;
            detail = "the member reference does not resolve in the base revision or this submission";
            return false;
        }
        if (!TryDescribeMember(resolved, out var memberKind, out var owner)) 
        {
            rejection = ExamRecordRejectionCode.ExpiredReference;
            detail = "the member reference no longer resolves in the base revision";
            return false;
        }
        if (!MemberAllowed(ownerKind, memberKind))
        {
            rejection = ExamRecordRejectionCode.KindMismatch;
            detail = "the member reference names a container kind that cannot be a member of this container";
            return false;
        }
        if (!string.Equals(owner, ownerQuestionStableId, StringComparison.Ordinal))
        {
            rejection = ExamRecordRejectionCode.CrossScopeTarget;
            detail = "the member belongs to another question";
            return false;
        }
        memberStableId = resolved;
        return true;
    }
}
