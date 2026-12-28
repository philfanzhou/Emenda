using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private Resolution NewResolution(SubmittedNode node) => new()
    {
        Ref = node.Ref,
        ContainerKind = node.Kind,
    };

    private void ProcessQuestion(SubmittedNode node)
    {
        Resolution resolution;
        if (!Precheck(node, out resolution))
        {
            AddOutcome(node, resolution);
            RejectDescendants(node, resolution.Rejection ?? ExamRecordRejectionCode.InvalidReference, resolution.Detail);
            return;
        }
        if (node.Node.ContainsKey("lineage"))
        {
            var created = ProcessLineageNode(node);
            if (created is null)
            {
                RejectDescendants(node, node.Resolution?.Rejection ?? ExamRecordRejectionCode.InvalidReference,
                    node.Resolution?.Detail ?? "the lineage container was not created");
                return;
            }
            _questionResolutions[node] = node.Resolution!.StableId!;
            ProcessQuestionChildren(node);
            return;
        }
        if (IsGroupingShell(node))
        {
            node.Resolution = new Resolution
            {
                Ref = node.Ref,
                ContainerKind = node.Kind,
                Kind = ResolutionKind.Rejected,
                Rejection = ExamRecordRejectionCode.InvalidReference,
                Detail = "a question shell carrying no identity matches its nested containers independently",
            };
            AddOutcome(node, node.Resolution);
            ProcessQuestionChildren(node, allowUnresolvedOwner: true);
            return;
        }
        resolution = ResolveQuestion(node);
        var accepted = FinalizeNode(node, resolution);
        if (accepted)
        {
            _questionResolutions[node] = resolution.StableId!;
            ProcessQuestionChildren(node);
            return;
        }
        if (resolution.Kind == ResolutionKind.Unresolved)
        {
            RejectDescendants(node, ExamRecordRejectionCode.InvalidReference,
                "the parent question could not be aligned to a unique container");
            return;
        }
        RejectDescendants(node, resolution.Rejection ?? ExamRecordRejectionCode.InvalidReference,
            resolution.Detail ?? "the parent question was not resolved");
    }

    private static bool IsGroupingShell(SubmittedNode node)
    {
        var container = node.Node;
        if (ExamRecordJson.StringMember(container, "stableId") is not null) return false;
        if (container.ContainsKey("lineage") || container.ContainsKey("paperSection") ||
            container.ContainsKey("printedNumber") || container.ContainsKey("statement") ||
            container.ContainsKey("referenceAnswer") || container.ContainsKey("maximumScore")) return false;
        return node.Subparts.Count > 0 || node.DirectPositions.Count > 0 || node.SharedMarks.Count > 0 || node.ScoreGroups.Count > 0;
    }

    private void ProcessQuestionChildren(SubmittedNode question, bool allowUnresolvedOwner = false)
    {
        foreach (var subpart in question.Subparts)
            ProcessSubpart(subpart, allowUnresolvedOwner);
        foreach (var position in question.DirectPositions)
            ProcessPosition(position, null, allowUnresolvedOwner);
        foreach (var sharedMark in question.SharedMarks)
            ProcessSharedMark(sharedMark, allowUnresolvedOwner);
        foreach (var scoreGroup in question.ScoreGroups)
            ProcessScoreGroup(scoreGroup, allowUnresolvedOwner);
    }

    private void ProcessSubpart(SubmittedNode node, bool allowUnresolvedOwner)
    {
        Resolution resolution;
        if (!Precheck(node, out resolution))
        {
            AddOutcome(node, resolution);
            RejectDescendants(node, resolution.Rejection ?? ExamRecordRejectionCode.InvalidReference, resolution.Detail);
            return;
        }
        if (node.Node.ContainsKey("lineage"))
        {
            var created = ProcessLineageNode(node);
            if (created is null)
            {
                RejectDescendants(node, node.Resolution?.Rejection ?? ExamRecordRejectionCode.InvalidReference,
                    node.Resolution?.Detail ?? "the lineage subpart was not created");
                return;
            }
            _subpartResolutions[node] = node.Resolution!.StableId!;
            foreach (var position in node.DirectPositions) ProcessPosition(position, node, false);
            return;
        }
        resolution = ResolveSubpart(node);
        var accepted = FinalizeNode(node, resolution);
        if (!accepted)
        {
            RejectDescendants(node, resolution.Rejection ?? ExamRecordRejectionCode.InvalidReference,
                resolution.Detail ?? "the parent subpart was not resolved");
            return;
        }
        _subpartResolutions[node] = resolution.StableId!;
        foreach (var position in node.DirectPositions)
            ProcessPosition(position, node, false);
    }

    private void ProcessPosition(SubmittedNode node, SubmittedNode? subpartNode, bool allowUnresolvedOwner)
    {
        Resolution resolution;
        if (!Precheck(node, out resolution))
        {
            AddOutcome(node, resolution);
            return;
        }
        if (node.Node.ContainsKey("lineage"))
        {
            ProcessLineageNode(node);
            return;
        }
        string? ownerQuestionStableId = null;
        string? ownerSubpartStableId = null;
        var parentResolved = true;
        if (subpartNode is not null)
        {
            ownerSubpartStableId = _subpartResolutions.GetValueOrDefault(subpartNode);
            if (ownerSubpartStableId is null)
            {
                parentResolved = false;
            }
            else
            {
                ownerQuestionStableId = OwnerQuestionOfSubpart(ownerSubpartStableId);
            }
        }
        else
        {
            var questionNode = node.Question!;
            ownerQuestionStableId = _questionResolutions.GetValueOrDefault(questionNode);
            if (ownerQuestionStableId is null && !allowUnresolvedOwner && !IsGroupingShell(questionNode))
                parentResolved = false;
        }
        if (!parentResolved)
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.InvalidReference;
            resolution.Detail = "the position parent container did not resolve";
            AddOutcome(node, resolution);
            return;
        }
        resolution = ResolvePosition(node, ownerQuestionStableId, ownerSubpartStableId);
        FinalizeNode(node, resolution);
    }

    private bool Precheck(SubmittedNode node, out Resolution resolution)
    {
        resolution = NewResolution(node);
        if (!ExamRecordJson.IsLocalId(node.Ref))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.InvalidRequest;
            resolution.Detail = "a container requires a valid document-local reference";
            return false;
        }
        if (_duplicateRefs.Contains(node.Ref))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.DuplicateReference;
            resolution.Detail = "the same local reference is supplied for more than one container";
            return false;
        }
        if (node.StableId is not null && _duplicateStableIds.Contains(node.StableId))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.DuplicateStableId;
            resolution.Detail = "the same stable identifier is supplied more than once";
            return false;
        }
        if (ExamRecordJson.HasServiceOnlyMember(node.Node))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.ServiceOnlyMember;
            resolution.Detail = "clients never author unresolvedAlignment or externalLinks";
            return false;
        }
        return true;
    }

    private void RejectDescendants(SubmittedNode node, ExamRecordRejectionCode code, string? detail)
    {
        foreach (var child in AllChildren(node))
        {
            if (child.OutcomeRecorded) continue;
            var rejected = NewResolution(child);
            rejected.Kind = ResolutionKind.Rejected;
            rejected.Rejection = code;
            rejected.Detail = detail ?? "a parent container was not resolved";
            AddOutcome(child, rejected);
        }
    }

    private static IEnumerable<SubmittedNode> AllChildren(SubmittedNode node)
    {
        foreach (var subpart in node.Subparts)
        {
            yield return subpart;
            foreach (var child in AllChildren(subpart)) yield return child;
        }
        foreach (var position in node.DirectPositions) yield return position;
        foreach (var sharedMark in node.SharedMarks) yield return sharedMark;
        foreach (var scoreGroup in node.ScoreGroups) yield return scoreGroup;
    }

    private Resolution ResolveQuestion(SubmittedNode node)
    {
        var res = NewResolution(node);
        if (node.StableId is not null)
            return ResolveExistingReference(node, res, out _);
        var byReference = ResolveExistingReference(node, res, out var handled);
        if (handled) return byReference;

        var citations = CheckCitations(node.Node);
        if (citations.Rejection is not null || citations.UnresolvedReason is not null)
            return ApplyCitationFailure(node, res, citations);
        var hasEvidence = citations.Ids.Count > 0;

        var section = FactForSignature(node, "paperSection");
        var number = FactForSignature(node, "printedNumber");
        if (section is not null && number is not null)
        {
            var candidates = _base.Questions.Where(q =>
                string.Equals(q.PaperSection, section, StringComparison.Ordinal) &&
                string.Equals(q.PrintedNumber, number, StringComparison.Ordinal)).ToList();
            if (candidates.Count == 1)
            {
                if (!ScopeEvidenceConsistent(citations.Descriptors, QuestionScopeContainers(candidates[0])))
                    return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, candidates,
                        SourcesFor(node, candidates),
                        "the claim's paper section, printed number, page and evidence region must all agree with the question");
                res.Kind = ResolutionKind.Matched;
                res.Existing = candidates[0];
                res.StableId = candidates[0].StableId;
                return res;
            }
            if (candidates.Count > 1)
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.RepeatedNumber, candidates,
                    SourcesFor(node, candidates), "more than one question carries this section and printed number");
            if (IsAnswerCardOnly(citations))
                return UnresolvedPending(res, node, ExamRecordAlignmentReason.DistantAnswerCard, citations.Ids,
                    "an answer-card page never creates a question");
            if (!hasEvidence)
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.InvalidEvidence;
                res.Detail = "a new question requires archived evidence";
                return res;
            }
            res.Kind = ResolutionKind.Created;
            return res;
        }
        if (number is not null)
        {
            var candidates = _base.Questions.Where(q =>
                string.Equals(q.PrintedNumber, number, StringComparison.Ordinal)).ToList();
            if (candidates.Count > 1)
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.RepeatedNumber, candidates,
                    SourcesFor(node, candidates), "the printed number alone matches more than one section");
            if (candidates.Count == 1)
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.Continuation, candidates,
                    SourcesFor(node, candidates),
                    "without a paper section the reading could be a continuation header or a new item");
            return UnresolvedPending(res, node, ExamRecordAlignmentReason.Other, citations.Ids,
                "a question container requires a paper section and printed number");
        }
        if (section is not null)
            return UnresolvedPending(res, node, ExamRecordAlignmentReason.Other, citations.Ids,
                "a question container requires a paper section and printed number");
        if (ExamRecordJson.HasCorrectionFact(node.Node))
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.ExpiredReference;
            res.Detail = "the reference does not resolve in the base revision";
            return res;
        }
        return UnresolvedPending(res, node, ExamRecordAlignmentReason.Other, citations.Ids,
            "a reading without a container identity cannot be matched or created");
    }

    private Resolution ResolveSubpart(SubmittedNode node)
    {
        var res = NewResolution(node);
        var ownerQuestion = node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question);
        res.OwnerQuestionStableId = ownerQuestion;
        if (node.StableId is not null)
            return ResolveExistingReference(node, res, out _);
        var byReference = ResolveExistingReference(node, res, out var handled);
        if (handled) return byReference;

        var citations = CheckCitations(node.Node);
        if (citations.Rejection is not null || citations.UnresolvedReason is not null)
            return ApplyCitationFailure(node, res, citations);
        if (ownerQuestion is null)
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.InvalidReference;
            res.Detail = "a subpart requires a resolved owning question";
            return res;
        }
        var path = FactForSignature(node, "printedPath");
        if (path is null)
            return UnresolvedPending(res, node, ExamRecordAlignmentReason.Other, citations.Ids,
                "a subpart container requires a printed path");
        var candidates = _base.Subparts.Where(s =>
            string.Equals(s.OwnerQuestion?.StableId, ownerQuestion, StringComparison.Ordinal) &&
            string.Equals(s.PrintedPath, path, StringComparison.Ordinal)).ToList();
        if (candidates.Count == 1)
        {
            if (!ScopeEvidenceConsistent(citations.Descriptors, SubpartScopeContainers(candidates[0])))
                return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, candidates,
                    SourcesFor(node, candidates),
                    "the claim's printed path, page and evidence region must all agree with the subpart");
            res.Kind = ResolutionKind.Matched;
            res.Existing = candidates[0];
            res.StableId = candidates[0].StableId;
            return res;
        }
        if (candidates.Count > 1)
            return UnresolvedOnCandidates(res, node, ExamRecordAlignmentReason.CompetingBoundaries, candidates,
                SourcesFor(node, candidates), "more than one subpart carries this printed path");
        if (IsAnswerCardOnly(citations))
            return UnresolvedPending(res, node, ExamRecordAlignmentReason.DistantAnswerCard, citations.Ids,
                "an answer-card page never creates a subpart");
        if (citations.Ids.Count == 0)
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.InvalidEvidence;
            res.Detail = "a new subpart requires archived evidence";
            return res;
        }
        res.Kind = ResolutionKind.Created;
        return res;
    }

    private Resolution ResolveExistingReference(SubmittedNode node, Resolution res, out bool handled)
    {
        handled = false;
        BaseContainer? existing = null;
        if (node.StableId is not null)
        {
            if (_base.ByStableId.TryGetValue(node.StableId, out existing))
            {
                if (existing.Kind != node.Kind)
                {
                    res.Kind = ResolutionKind.Rejected;
                    res.Rejection = ExamRecordRejectionCode.KindMismatch;
                    res.Detail = "the supplied stable identifier names another container kind";
                    handled = true;
                    return res;
                }
                if (_base.Retired.Contains(node.StableId) || _retiredPredecessors.Contains(node.StableId) ||
                    _retiredDependents.Contains(node.StableId))
                {
                    res.Kind = ResolutionKind.Rejected;
                    res.Rejection = ExamRecordRejectionCode.RetiredStableId;
                    res.Detail = "the supplied stable identifier is retired and never reissued";
                    handled = true;
                    return res;
                }
                handled = true;
                return AcceptExisting(node, res, existing);
            }
            res.Kind = ResolutionKind.Rejected;
            handled = true;
            if (_base.Retired.Contains(node.StableId) || _retiredPredecessors.Contains(node.StableId) ||
                _retiredDependents.Contains(node.StableId) || _scope.RetiredStableIds.Contains(node.StableId))
            {
                res.Rejection = ExamRecordRejectionCode.RetiredStableId;
                res.Detail = "the supplied stable identifier is retired and never reissued";
            }
            else if (_scope.ForeignStableIds.Contains(node.StableId))
            {
                res.Rejection = ExamRecordRejectionCode.ForeignReference;
                res.Detail = "the supplied stable identifier belongs to another learner activity";
            }
            else
            {
                res.Rejection = ExamRecordRejectionCode.UnknownStableId;
                res.Detail = "the supplied stable identifier does not name a container of the base revision";
            }
            return res;
        }

        if (_base.ByRef.TryGetValue((node.Kind, node.Ref), out existing))
        {
            handled = true;
            return AcceptExisting(node, res, existing);
        }
        if (_base.ByRefAny.TryGetValue(node.Ref, out var wrongKind) && wrongKind.Kind != node.Kind)
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.KindMismatch;
            res.Detail = "the local reference belongs to another container kind";
            handled = true;
            return res;
        }
        foreach (var receipt in _scope.EarlierReceipts)
        {
            if (!receipt.ReferencesToStableIds.TryGetValue(node.Ref, out var mapped)) continue;
            handled = true;
            if (!string.Equals(receipt.ActivityId, _scope.ActivityId, StringComparison.Ordinal))
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.ForeignReference;
                res.Detail = "the reference was issued for another learner activity";
                return res;
            }
            if (receipt.BaseRevision != _scope.BaseRevision)
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.ExpiredReference;
                res.Detail = "the reference was issued against another base revision";
                return res;
            }
            if (_base.ByStableId.TryGetValue(mapped, out existing))
            {
                if (existing.Kind != node.Kind)
                {
                    res.Kind = ResolutionKind.Rejected;
                    res.Rejection = ExamRecordRejectionCode.KindMismatch;
                    res.Detail = "the receipt reference names another container kind";
                    return res;
                }
                return AcceptExisting(node, res, existing);
            }
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.ExpiredReference;
            res.Detail = "the receipt reference no longer resolves in the base revision";
            return res;
        }
        if (_scope.ForeignLocalRefs.Contains(node.Ref))
        {
            handled = true;
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.ForeignReference;
            res.Detail = "the reference belongs to another learner activity";
            return res;
        }
        if (_scope.ExpiredLocalRefs.Contains(node.Ref))
        {
            handled = true;
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.ExpiredReference;
            res.Detail = "the reference was issued against another base or earlier submission";
            return res;
        }
        return res;
    }

    private Resolution AcceptExisting(SubmittedNode node, Resolution res, BaseContainer existing)
    {
        if (existing.StableId is { Length: > 0 } stable && (_retiredPredecessors.Contains(stable) || _retiredDependents.Contains(stable)))
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.RetiredStableId;
            res.Detail = "the container was retired by an earlier change in this submission";
            return res;
        }
        if (node.Kind == ExamRecordContainerKind.Question)
        {
            var section = FactForSignature(node, "paperSection");
            var number = FactForSignature(node, "printedNumber");
            if ((section is not null && existing.PaperSection is not null && section != existing.PaperSection) ||
                (number is not null && existing.PrintedNumber is not null && number != existing.PrintedNumber))
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.ConflictingSignature;
                res.Detail = "the submitted question facts contradict the referenced container";
                return res;
            }
        }
        else if (node.Kind == ExamRecordContainerKind.Subpart)
        {
            var ownerQuestion = node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question);
            if (ownerQuestion is not null && existing.OwnerQuestion?.StableId is not null &&
                ownerQuestion != existing.OwnerQuestion.StableId)
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.ConflictingSignature;
                res.Detail = "the subpart belongs to another question";
                return res;
            }
            var path = FactForSignature(node, "printedPath");
            if (path is not null && existing.PrintedPath is not null && path != existing.PrintedPath)
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.ConflictingSignature;
                res.Detail = "the submitted printed path contradicts the referenced subpart";
                return res;
            }
        }
        else if (node.Kind is ExamRecordContainerKind.SharedMark or ExamRecordContainerKind.ScoreGroup)
        {
            var ownerQuestion = node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question);
            if (ownerQuestion is not null && existing.OwnerQuestion?.StableId is not null &&
                ownerQuestion != existing.OwnerQuestion.StableId)
            {
                res.Kind = ResolutionKind.Rejected;
                res.Rejection = ExamRecordRejectionCode.ConflictingSignature;
                res.Detail = "the container belongs to another question";
                return res;
            }
        }
        res.Kind = ResolutionKind.Matched;
        res.Existing = existing;
        res.StableId = existing.StableId;
        res.OwnerQuestionStableId = existing.OwnerQuestion?.StableId;
        res.OwnerSubpartStableId = existing.OwnerSubpart?.StableId;
        return res;
    }

    private static string? FactForSignature(SubmittedNode node, string member)
    {
        if (node.Node[member] is JsonObject fact &&
            ExamRecordJson.StringMember(fact, "origin") == "correction" &&
            fact.ContainsKey("supersedes"))
            return null;
        return ExamRecordJson.FactString(node.Node, member);
    }

    private Resolution ApplyCitationFailure(SubmittedNode node, Resolution res, CitationCheck citations)
    {
        if (citations.Rejection is not null)
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = citations.Rejection;
            res.Detail = citations.Detail;
            return res;
        }
        res.Kind = ResolutionKind.Unresolved;
        res.UnresolvedReason = citations.UnresolvedReason ?? ExamRecordAlignmentReason.MissingSource;
        res.Detail = citations.Detail;
        res.Sources.AddRange(citations.Sources);
        res.Alignments.Add(new ExamRecordRecordedAlignment(
            res.Existing?.StableId,
            node.Ref,
            res.UnresolvedReason.Value,
            res.Sources.ToList(),
            [],
            res.Detail));
        return res;
    }

    private bool IsAnswerCardOnly(CitationCheck citations) =>
        citations.Descriptors.Count > 0 &&
        citations.Descriptors.All(descriptor => string.Equals(descriptor.PageRole, "answer_card", StringComparison.Ordinal));

    private List<string> CitationIds(JsonObject node)
    {
        var ids = new List<string>();
        ExamRecordJson.CollectEvidenceIds(node, ids);
        return ids.Distinct(StringComparer.Ordinal).ToList();
    }

    private List<string> SourcesFor(SubmittedNode node, IReadOnlyList<BaseContainer> candidates)
    {
        var sources = CitationIds(node.Node);
        foreach (var candidate in candidates)
            foreach (var id in candidate.EvidenceIds)
                if (!sources.Contains(id)) sources.Add(id);
        return sources;
    }

    private Resolution UnresolvedPending(Resolution res, SubmittedNode node, ExamRecordAlignmentReason reason,
        IReadOnlyList<string> sources, string note, IReadOnlyList<ExamRecordAlignmentCandidate>? candidates = null)
    {
        var safeSources = sources.Count > 0 ? sources.ToList() : CitationIds(node.Node);
        if (safeSources.Count == 0 && (candidates is null || candidates.Count == 0))
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.InvalidReference;
            res.Detail = "an alignment requires at least one archived evidence source pointer";
            return res;
        }
        res.Kind = ResolutionKind.Unresolved;
        res.UnresolvedReason = reason;
        res.Detail = note;
        res.Sources.AddRange(safeSources);
        if (candidates is not null) res.Candidates.AddRange(candidates);
        res.Alignments.Add(new ExamRecordRecordedAlignment(
            res.Existing?.StableId,
            node.Ref,
            reason,
            safeSources,
            candidates?.ToList() ?? new List<ExamRecordAlignmentCandidate>(),
            note));
        return res;
    }

    private Resolution UnresolvedOnCandidates(Resolution res, SubmittedNode node, ExamRecordAlignmentReason reason,
        IReadOnlyList<BaseContainer> candidates, IReadOnlyList<string> sources, string note)
    {
        var candidateList = candidates
            .Where(candidate => candidate.StableId is { Length: > 0 })
            .Select(candidate => new ExamRecordAlignmentCandidate(candidate.StableId!, candidate.Ref, candidate.Kind))
            .ToList();
        var safeSources = sources.Count > 0 ? sources.ToList() : CitationIds(node.Node);
        if (safeSources.Count == 0)
        {
            res.Kind = ResolutionKind.Rejected;
            res.Rejection = ExamRecordRejectionCode.InvalidReference;
            res.Detail = "an alignment requires at least one archived evidence source pointer";
            return res;
        }
        res.Kind = ResolutionKind.Unresolved;
        res.UnresolvedReason = reason;
        res.Detail = note;
        res.Sources.AddRange(safeSources);
        res.Candidates.AddRange(candidateList);
        foreach (var candidate in candidates)
        {
            if (candidate.StableId is not { Length: > 0 }) continue;
            res.Alignments.Add(new ExamRecordRecordedAlignment(
                candidate.StableId,
                node.Ref,
                reason,
                safeSources,
                candidateList,
                note));
        }
        if (candidateList.Count == 0)
            res.Alignments.Add(new ExamRecordRecordedAlignment(null, node.Ref, reason, safeSources, candidateList, note));
        return res;
    }

    // Position resolution lives in ExamRecordMatcher.Position.cs.
}
