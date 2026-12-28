using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private Resolution ResolvePosition(SubmittedNode node, string? ownerQuestionStableId, string? ownerSubpartStableId)
    {
        var res = NewResolution(node);
        res.OwnerQuestionStableId = ownerQuestionStableId;
        res.OwnerSubpartStableId = ownerSubpartStableId;

        if (node.StableId is not null || _base.ByRef.ContainsKey((ExamRecordContainerKind.ResponsePosition, node.Ref)) ||
            _scope.EarlierReceipts.Any(receipt => receipt.ReferencesToStableIds.ContainsKey(node.Ref)) ||
            _scope.ForeignLocalRefs.Contains(node.Ref) || _scope.ExpiredLocalRefs.Contains(node.Ref))
        {
            var referenced = ResolveExistingReference(node, res, out var handled);
            if (handled)
            {
                if (res.Kind != ResolutionKind.Matched || res.Existing is null) return referenced;
                return FinishExistingPosition(node, res, ownerQuestionStableId, ownerSubpartStableId);
            }
        }

        var citations = CheckCitations(node.Node);
        if (citations.Rejection is not null || citations.UnresolvedReason is not null)
            return ApplyCitationFailure(node, res, citations);
        var descriptors = citations.Descriptors;
        var label = ExamRecordJson.FactString(node.Node, "printedLabel");
        var primary = label is null ? null : ExamRecordJson.PrimaryLabel(label);

        List<BaseContainer> ownerPositions;
        if (ownerSubpartStableId is not null)
            ownerPositions = _base.Positions.Where(p => string.Equals(p.OwnerSubpart?.StableId, ownerSubpartStableId, StringComparison.Ordinal)).ToList();
        else if (ownerQuestionStableId is not null)
            ownerPositions = _base.Positions.Where(p =>
                string.Equals(p.OwnerQuestion?.StableId, ownerQuestionStableId, StringComparison.Ordinal)).ToList();
        else
            ownerPositions = _base.Positions.ToList();

        if (label is not null)
        {
            var exact = ownerPositions.Where(p =>
                p.PrintedLabel is not null && string.Equals(p.PrintedLabel.Trim(), label.Trim(), StringComparison.Ordinal)).ToList();
            if (exact.Count == 1)
            {
                if (SignatureConsistent(node, exact[0]) && EvidenceMatchesCandidate(descriptors, exact[0]))
                    return AcceptPositionCandidate(res, exact[0]);
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, exact,
                    SourcesFor(node, exact), "the claim's section, printed path or label, page and evidence region must all agree with the candidate position");
            }
            if (exact.Count > 1)
            {
                var filtered = exact.Where(candidate =>
                    SignatureConsistent(node, candidate) && EvidenceMatchesCandidateByCrop(descriptors, candidate)).ToList();
                if (filtered.Count == 1) return AcceptPositionCandidate(res, filtered[0]);
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, exact,
                    SourcesFor(node, exact), "the printed label matches several positions without a distinguishing evidence region");
            }

            var primaryCandidates = ownerPositions.Where(p =>
                p.PrimaryLabel is not null && string.Equals(p.PrimaryLabel, primary, StringComparison.Ordinal)).ToList();
            if (primaryCandidates.Count == 1)
            {
                if (SignatureConsistent(node, primaryCandidates[0]) && EvidenceMatchesCandidate(descriptors, primaryCandidates[0]))
                    return AcceptPositionCandidate(res, primaryCandidates[0]);
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, primaryCandidates,
                    SourcesFor(node, primaryCandidates), "the claim's section, printed path or label, page and evidence region must all agree with the candidate position");
            }
            if (primaryCandidates.Count > 1)
            {
                var filtered = primaryCandidates.Where(candidate =>
                    SignatureConsistent(node, candidate) && EvidenceMatchesCandidateByCrop(descriptors, candidate)).ToList();
                if (filtered.Count == 1) return AcceptPositionCandidate(res, filtered[0]);
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, primaryCandidates,
                    SourcesFor(node, primaryCandidates), "identical printed labels require a printed path and evidence region to distinguish");
            }
            if (ownerQuestionStableId is null)
                return UnresolvedPending(res, node, ExamRecordAlignmentReason.CompetingBoundaries, citations.Ids,
                    "an unowned position reading cannot establish a new container");
            var cropConflict = CropConflictResolution(res, node, descriptors);
            if (cropConflict is not null) return cropConflict;
            res.Kind = ResolutionKind.Created;
            return res;
        }

        // No printed label: first try the declared-but-uncaptured signature, then verified crop identity.
        var declared = ownerPositions.Where(p => p.DeclaredButUncaptured).ToList();
        var declaredMatches = declared
            .Where(candidate => SignatureConsistent(node, candidate) && DeclaredSignatureMatches(candidate, citations))
            .ToList();
        if (declaredMatches.Count == 1) return AcceptPositionCandidate(res, declaredMatches[0]);
        if (declaredMatches.Count > 1)
            return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, declaredMatches,
                SourcesFor(node, declaredMatches), "the declared signature matches several containers");

        var cropMatches = ownerPositions
            .Where(candidate => SignatureConsistent(node, candidate) && EvidenceMatchesCandidateByCrop(descriptors, candidate))
            .ToList();
        if (cropMatches.Count == 1) return AcceptPositionCandidate(res, cropMatches[0]);
        if (cropMatches.Count > 1)
            return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, cropMatches,
                SourcesFor(node, cropMatches), "several positions share this evidence region");

        if (HasVerifiedCrop(descriptors))
        {
            if (ownerQuestionStableId is not null && ownerSubpartStableId is null)
            {
                var overlapping = ownerPositions.Where(candidate => OverlapsAny(candidate, descriptors)).ToList();
                if (overlapping.Count == 0)
                {
                    var cropConflict = CropConflictResolution(res, node, descriptors);
                    if (cropConflict is not null) return cropConflict;
                    res.Kind = ResolutionKind.Created;
                    return res;
                }
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, overlapping,
                    SourcesFor(node, overlapping), "a second answer area requires an authorized verified split");
            }
            if (ownerQuestionStableId is not null && ownerPositions.Count == 0)
            {
                var cropConflict = CropConflictResolution(res, node, descriptors);
                if (cropConflict is not null) return cropConflict;
                res.Kind = ResolutionKind.Created;
                return res;
            }
            if (ownerQuestionStableId is not null && ownerPositions.Count > 0)
            {
                var overlapping = ownerPositions.Where(candidate => OverlapsAny(candidate, descriptors)).ToList();
                var targets = overlapping.Count > 0 ? overlapping : ownerPositions;
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, targets,
                    SourcesFor(node, targets), "a second answer area requires an authorized verified split");
            }
            return UnresolvedPending(res, node, ExamRecordAlignmentReason.CompetingBoundaries, citations.Ids,
                "a verified crop without a resolved owner cannot establish a new position");
        }

        var pool = ownerQuestionStableId is null ? _base.Positions : ownerPositions;
        var approximateMatches = pool
            .Where(candidate => !candidate.DeclaredButUncaptured && OverlapsAny(candidate, descriptors))
            .ToList();
        if (approximateMatches.Count == 0 && ownerSubpartStableId is not null && ownerPositions.Count > 0)
            approximateMatches = ownerPositions;
        var reason = ownerQuestionStableId is null && AnyAnswerCard(descriptors)
            ? ExamRecordAlignmentReason.DistantAnswerCard
            : ExamRecordAlignmentReason.CompetingBoundaries;
        if (approximateMatches.Count > 0)
            return UnresolvedOnCandidates(res, node, reason, approximateMatches, SourcesFor(node, approximateMatches),
                "an unlabelled approximate area cannot be matched or created without a unique container");
        return UnresolvedPending(res, node, reason, citations.Ids,
            "an unlabelled approximate area cannot establish an answer area");
    }

    private Resolution FinishExistingPosition(SubmittedNode node, Resolution res, string? ownerQuestionStableId, string? ownerSubpartStableId)
    {
        var existing = res.Existing!;
        var differentQuestion = ownerQuestionStableId is not null && existing.OwnerQuestion?.StableId is not null &&
                                !string.Equals(ownerQuestionStableId, existing.OwnerQuestion.StableId, StringComparison.Ordinal);
        var differentSubpart = ownerSubpartStableId is not null &&
                               !string.Equals(ownerSubpartStableId, existing.OwnerSubpart?.StableId, StringComparison.Ordinal);
        if (differentQuestion || differentSubpart)
        {
            if (!_actor.IsAuthorizedCorrectionActor)
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.Unauthorized;
                res.Detail = "a change of owner requires a verified teacher correction";
                return res;
            }
            var citations = CheckCitations(node.Node);
            if (citations.Rejection is not null || citations.UnresolvedReason is not null)
                return ApplyCitationFailure(node, res, citations);
            if (!HasFreshBoundaryCitation(node.Node))
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.StaleLineage;
                res.Detail = "a change of owner requires fresh verified evidence";
                return res;
            }
            if (ownerQuestionStableId is null)
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, [existing],
                    SourcesFor(node, [existing]), "the destination owner is ambiguous so no move occurs");
            res.Kind = ResolutionKind.Matched;
            res.OwnerChanged = true;
            res.FormerOwnerQuestion = existing.OwnerQuestion;
            res.FormerOwnerSubpart = existing.OwnerSubpart;
            res.OwnerQuestionStableId = ownerQuestionStableId;
            res.OwnerSubpartStableId = ownerSubpartStableId;
            res.NewOwnerSubpartStableId = ownerSubpartStableId;
            return res;
        }

        if (node.StableId is not null && ownerQuestionStableId is null && ownerSubpartStableId is null &&
            HasFreshBoundaryCitation(node.Node))
        {
            return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, [existing],
                SourcesFor(node, [existing]), "the owner of the moved position is ambiguous so no move occurs");
        }

        var submittedLabel = FactForSignature(node, "printedLabel");
        if (submittedLabel is not null && existing.PrintedLabel is not null &&
            !string.Equals(submittedLabel.Trim(), existing.PrintedLabel.Trim(), StringComparison.Ordinal))
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.ConflictingSignature;
            res.Detail = "the submitted printed label contradicts the referenced position";
            return res;
        }
        res.Kind = ResolutionKind.Matched;
        res.OwnerQuestionStableId = existing.OwnerQuestion?.StableId;
        res.OwnerSubpartStableId = existing.OwnerSubpart?.StableId;
        return res;
    }

    private Resolution AcceptPositionCandidate(Resolution res, BaseContainer candidate)
    {
        res.Kind = ResolutionKind.Matched;
        res.Existing = candidate;
        res.StableId = candidate.StableId;
        res.OwnerQuestionStableId = candidate.OwnerQuestion?.StableId;
        res.OwnerSubpartStableId = candidate.OwnerSubpart?.StableId;
        return res;
    }

    private bool DeclaredSignatureMatches(BaseContainer candidate, CitationCheck citations)
    {
        if (!candidate.DeclaredButUncaptured) return false;
        if (candidate.EvidenceIds.Any(id => citations.Ids.Contains(id))) return true;
        var candidateDescriptors = EvidenceDescriptorsOf(candidate);
        return citations.Descriptors.Any(claim =>
            candidateDescriptors.Any(existing => SameRegion(claim, existing)));
    }

    private List<EvidenceDescriptorInfo> EvidenceDescriptorsOf(BaseContainer candidate) =>
        candidate.EvidenceIds
            .Select(id => _evidence.TryGetValue(id, out var descriptor) ? descriptor : null)
            .Where(descriptor => descriptor is not null)
            .Select(descriptor => descriptor!)
            .ToList();

    private static bool HasVerifiedCrop(IReadOnlyList<EvidenceDescriptorInfo> descriptors) =>
        descriptors.Any(descriptor => descriptor.LocatorKind == "verified_crop");

    private static bool SignatureConsistent(SubmittedNode node, BaseContainer candidate)
    {
        var section = candidate.PaperSection ?? candidate.OwnerQuestion?.PaperSection;
        var number = candidate.PrintedNumber ?? candidate.OwnerQuestion?.PrintedNumber;
        var path = candidate.PrintedPath ?? candidate.OwnerSubpart?.PrintedPath;
        foreach (var source in new[] { node, node.Subpart, node.Question })
        {
            if (source is null) continue;
            if (!FactAgrees(FactForSignature(source, "paperSection"), section)) return false;
            if (!FactAgrees(FactForSignature(source, "printedNumber"), number)) return false;
            if (!FactAgrees(FactForSignature(source, "printedPath"), path)) return false;
        }
        return true;
    }

    private static bool FactAgrees(string? claim, string? candidate) =>
        claim is null || (candidate is not null && string.Equals(claim.Trim(), candidate.Trim(), StringComparison.Ordinal));

    private bool EvidenceMatchesCandidate(IReadOnlyList<EvidenceDescriptorInfo> claim, BaseContainer candidate)
    {
        if (claim.Count == 0) return false;
        var candidateDescriptors = EvidenceDescriptorsOf(candidate);
        if (candidateDescriptors.Count == 0) return false;
        return claim.All(claimDescriptor =>
            candidateDescriptors.Any(candidateDescriptor => EvidenceConsistent(claimDescriptor, candidateDescriptor)));
    }

    private static bool EvidenceConsistent(EvidenceDescriptorInfo claim, EvidenceDescriptorInfo candidate)
    {
        if (!string.Equals(claim.PageId, candidate.PageId, StringComparison.OrdinalIgnoreCase)) return false;
        if (claim.LocatorKind == "verified_crop" && candidate.LocatorKind == "verified_crop")
            return SameCrop(claim, candidate);
        if (claim.HasRegion && candidate.HasRegion) return RegionsOverlap(claim, candidate);
        return true;
    }

    private static bool RegionsOverlap(EvidenceDescriptorInfo left, EvidenceDescriptorInfo right)
    {
        var overlapX = Math.Min(left.X + left.Width, right.X + right.Width) - Math.Max(left.X, right.X);
        var overlapY = Math.Min(left.Y + left.Height, right.Y + right.Height) - Math.Max(left.Y, right.Y);
        return overlapX > 0 && overlapY > 0;
    }

    private bool EvidenceMatchesCandidateByCrop(IReadOnlyList<EvidenceDescriptorInfo> claim, BaseContainer candidate)
    {
        var claimCrops = claim.Where(descriptor => descriptor.LocatorKind == "verified_crop").ToList();
        if (claimCrops.Count == 0) return false;
        var candidateCrops = EvidenceDescriptorsOf(candidate).Where(descriptor => descriptor.LocatorKind == "verified_crop").ToList();
        return claimCrops.Any(claimCrop => candidateCrops.Any(candidateCrop => SameCrop(claimCrop, candidateCrop)));
    }

    private Resolution? CropConflictResolution(Resolution res, SubmittedNode node, IReadOnlyList<EvidenceDescriptorInfo> descriptors)
    {
        if (!HasVerifiedCrop(descriptors)) return null;
        var conflicts = _base.Positions
            .Where(candidate => EvidenceMatchesCandidateByCrop(descriptors, candidate))
            .OrderBy(candidate => candidate.StableId ?? "", StringComparer.Ordinal)
            .ToList();
        if (conflicts.Count == 0) return null;
        return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, conflicts,
            SourcesFor(node, conflicts),
            "a new position cannot cite a verified crop that already belongs to an existing position of the same region");
    }

    private bool ScopeEvidenceConsistent(IReadOnlyList<EvidenceDescriptorInfo> claim, IEnumerable<BaseContainer> scope)
    {
        if (claim.Count == 0) return true;
        var scopeDescriptors = new List<EvidenceDescriptorInfo>();
        foreach (var container in scope)
            scopeDescriptors.AddRange(EvidenceDescriptorsOf(container));
        if (scopeDescriptors.Count == 0) return false;
        return claim.All(claimDescriptor =>
            scopeDescriptors.Any(candidateDescriptor => EvidenceConsistent(claimDescriptor, candidateDescriptor)));
    }

    private IEnumerable<BaseContainer> QuestionScopeContainers(BaseContainer question)
    {
        yield return question;
        foreach (var subpart in _base.Subparts)
            if (ReferenceEquals(subpart.OwnerQuestion, question)) yield return subpart;
        foreach (var position in _base.Positions)
            if (ReferenceEquals(position.OwnerQuestion, question)) yield return position;
        foreach (var membership in _base.SharedMarks.Concat(_base.ScoreGroups))
            if (ReferenceEquals(membership.OwnerQuestion, question)) yield return membership;
    }

    private IEnumerable<BaseContainer> SubpartScopeContainers(BaseContainer subpart)
    {
        yield return subpart;
        foreach (var position in _base.Positions)
            if (ReferenceEquals(position.OwnerSubpart, subpart)) yield return position;
    }

    private static bool SameCrop(EvidenceDescriptorInfo left, EvidenceDescriptorInfo right)
    {
        if (!string.Equals(left.PageId, right.PageId, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(left.RegionId) && !string.IsNullOrEmpty(right.RegionId) &&
            string.Equals(left.RegionId, right.RegionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.CropDigest, right.CropDigest, StringComparison.Ordinal))
            return true;
        return SameRegion(left, right);
    }

    private static bool SameRegion(EvidenceDescriptorInfo left, EvidenceDescriptorInfo right) =>
        left.HasRegion && right.HasRegion &&
        string.Equals(left.PageId, right.PageId, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(left.X - right.X) < 1e-9 && Math.Abs(left.Y - right.Y) < 1e-9 &&
        Math.Abs(left.Width - right.Width) < 1e-9 && Math.Abs(left.Height - right.Height) < 1e-9;

    private bool OverlapsAny(BaseContainer candidate, IReadOnlyList<EvidenceDescriptorInfo> descriptors)
    {
        var candidateDescriptors = EvidenceDescriptorsOf(candidate);
        foreach (var claim in descriptors)
        {
            foreach (var existing in candidateDescriptors)
            {
                if (!string.Equals(claim.PageId, existing.PageId, StringComparison.OrdinalIgnoreCase)) continue;
                if (claim.LocatorKind == "page" || existing.LocatorKind == "page") return true;
                if (!claim.HasRegion || !existing.HasRegion) continue;
                var overlapX = Math.Min(claim.X + claim.Width, existing.X + existing.Width) - Math.Max(claim.X, existing.X);
                var overlapY = Math.Min(claim.Y + claim.Height, existing.Y + existing.Height) - Math.Max(claim.Y, existing.Y);
                if (overlapX > 0 && overlapY > 0) return true;
            }
        }
        return false;
    }

    private static bool AnyAnswerCard(IReadOnlyList<EvidenceDescriptorInfo> descriptors) =>
        descriptors.Any(descriptor => string.Equals(descriptor.PageRole, "answer_card", StringComparison.Ordinal));
}
