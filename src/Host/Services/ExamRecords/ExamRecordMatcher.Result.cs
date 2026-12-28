using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private ExamRecordMatchResult BuildResult()
    {
        ComputeRetiredDependents();
        IncludeBaseAlignments();
        var memberships = BuildMemberships();
        var containers = new List<ExamRecordResolvedContainer>();
        foreach (var container in _base.All)
        {
            if (container.StableId is not { Length: > 0 } stableId) continue;
            if (_retiredAll.Contains(stableId)) continue;
            var ownerQuestion = container.OwnerQuestion?.StableId;
            var ownerSubpart = container.OwnerSubpart?.StableId;
            if (_ownerOverrides.TryGetValue(stableId, out var overridden))
            {
                ownerQuestion = overridden.Question;
                ownerSubpart = overridden.Subpart;
            }
            containers.Add(new ExamRecordResolvedContainer(
                stableId,
                container.Kind,
                container.PaperSection,
                container.PrintedNumber,
                container.PrintedPath,
                container.PrintedLabel,
                ownerQuestion,
                ownerSubpart,
                Created: false,
                Matched: _matchedStableIds.Contains(stableId),
                DeclaredButUncaptured: container.DeclaredButUncaptured,
                ResolvedAlignment: _resolvedAlignmentIds.Contains(stableId),
                Lineage: BaseLineage(container)));
        }
        containers.AddRange(_createdContainers);

        var unallocated = _createdContainers
            .Where(container => container.Lineage is not null && container.Kind == ExamRecordContainerKind.ResponsePosition &&
                                !_allocatedBoundaryIds.Contains(container.StableId))
            .Select(container => new ExamRecordUnallocatedDescendant(container.StableId, container.Kind,
                "no_fresh_allocation_evidence"))
            .OrderBy(entry => entry.StableId, StringComparer.Ordinal)
            .ToList();

        var basePositions = _base.Positions.Count(position =>
            position.StableId is { Length: > 0 } stable &&
            !_retiredAll.Contains(stable));
        var effectiveAnswerAreas = basePositions + _createdContainers.Count(c => c.Kind == ExamRecordContainerKind.ResponsePosition);

        return new ExamRecordMatchResult
        {
            Outcomes = _outcomes
                .OrderBy(outcome => outcome.Reference, StringComparer.Ordinal)
                .ThenBy(outcome => outcome.Kind)
                .ToList(),
            Alignments = _recordedAlignments
                .OrderBy(alignment => alignment.ContainerStableId ?? "", StringComparer.Ordinal)
                .ThenBy(alignment => alignment.SubmittedRef, StringComparer.Ordinal)
                .ToList(),
            Lineages = _lineages.OrderBy(lineage => lineage.StableId, StringComparer.Ordinal).ToList(),
            RetiredStableIds = _retiredAll.Concat(_base.Retired).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList(),
            DetachedMemberships = _detached
                .OrderBy(entry => entry.ContainerStableId, StringComparer.Ordinal)
                .ThenBy(entry => entry.Reason, StringComparer.Ordinal)
                .ToList(),
            ResolvedAlignmentStableIds = _resolvedAlignmentIds.OrderBy(id => id, StringComparer.Ordinal).ToList(),
            NewEvidence = _newEvidence.OrderBy(binding => binding.Id, StringComparer.Ordinal).ToList(),
            Containers = containers.OrderBy(container => container.StableId, StringComparer.Ordinal).ToList(),
            Memberships = memberships.OrderBy(entry => entry.ContainerStableId, StringComparer.Ordinal).ToList(),
            UnallocatedDescendants = unallocated,
            EffectiveAnswerAreaTotal = effectiveAnswerAreas,
        };
    }

    private ExamRecordLineageRecord? BaseLineage(BaseContainer container)
    {
        if (container.Node["lineage"] is not JsonObject lineage || lineage["predecessors"] is not JsonArray predecessors) return null;
        var links = new List<ExamRecordPredecessorLink>();
        foreach (var link in predecessors.OfType<JsonObject>())
        {
            var kind = ExamRecordJson.StringMember(link, "kind") ?? "";
            var stableId = ExamRecordJson.StringMember(link, "stableId") ?? "";
            var ids = new List<string>();
            if (link["evidence"] is JsonArray evidence)
                foreach (var item in evidence)
                    if (item is JsonValue value && value.TryGetValue<string>(out var id)) ids.Add(id);
            var bindings = BindEvidenceIds(ids, out _);
            links.Add(new ExamRecordPredecessorLink(kind, stableId, bindings));
        }
        return links.Count == 0
            ? null
            : new ExamRecordLineageRecord(container.StableId ?? "", container.Kind, links);
    }

    private void ComputeRetiredDependents()
    {
        var retiredMembers = new HashSet<string>(_retiredPredecessors, StringComparer.Ordinal);

        var dependentIds = new HashSet<string>(_retiredDependents, StringComparer.Ordinal);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var container in _base.SharedMarks.Concat(_base.ScoreGroups))
            {
                if (container.StableId is not { Length: > 0 } stableId) continue;
                if (dependentIds.Contains(stableId) || retiredMembers.Contains(stableId)) continue;
                var members = ResolveBaseMembers(container);
                var removed = members.Where(m => retiredMembers.Contains(m) || dependentIds.Contains(m)).ToList();
                if (removed.Count == 0) continue;
                dependentIds.Add(stableId);
                _retiredDependents.Add(stableId);
                _retiredAll.Add(stableId);
                AddDetached(container, removed, "predecessor_retired");
                changed = true;
            }
        }
        foreach (var dependent in dependentIds) _retiredAll.Add(dependent);
        foreach (var predecessor in _retiredPredecessors) _retiredAll.Add(predecessor);
    }

    private void AddDetached(BaseContainer container, IReadOnlyList<string> members, string reason)
    {
        if (members.Count == 0) return;
        var existing = _detached.FirstOrDefault(entry =>
            entry.ContainerStableId == container.StableId && entry.Reason == reason);
        if (existing is not null)
        {
            var merged = existing.MemberStableIds.Concat(members).Distinct(StringComparer.Ordinal).ToList();
            _detached.Remove(existing);
            _detached.Add(new ExamRecordDetachedDependency(container.StableId ?? "", container.Kind, merged, reason));
            return;
        }
        _detached.Add(new ExamRecordDetachedDependency(container.StableId ?? "", container.Kind, members.ToList(), reason));
    }

    private List<string> ResolveBaseMembers(BaseContainer container)
    {
        var members = new List<string>();
        if (container.Kind == ExamRecordContainerKind.SharedMark)
        {
            foreach (var reference in ExamRecordJson.MemberRefs(container.Node, "appliesTo"))
            {
                var member = ResolveBasePositionReference(container, reference);
                if (member?.StableId is { Length: > 0 } stableId) members.Add(stableId);
            }
        }
        else if (container.Kind == ExamRecordContainerKind.ScoreGroup)
        {
            foreach (var reference in ExamRecordJson.MemberRefs(container.Node, "members"))
            {
                var member = ResolveBaseGroupMemberReference(container, reference);
                if (member?.StableId is { Length: > 0 } stableId) members.Add(stableId);
            }
        }
        return members;
    }

    private BaseContainer? ResolveBasePositionReference(BaseContainer owner, string reference)
    {
        var ownerQuestion = owner.OwnerQuestion;
        if (ownerQuestion is null) return null;
        foreach (var position in _base.Positions)
        {
            if (!string.Equals(position.Ref, reference, StringComparison.Ordinal)) continue;
            if (position.OwnerQuestion?.StableId != ownerQuestion.StableId) continue;
            return position;
        }
        return null;
    }

    private BaseContainer? ResolveBaseGroupMemberReference(BaseContainer owner, string reference)
    {
        var ownerQuestion = owner.OwnerQuestion;
        if (ownerQuestion is null) return null;
        foreach (var mark in _base.SharedMarks)
            if (string.Equals(mark.Ref, reference, StringComparison.Ordinal) &&
                mark.OwnerQuestion?.StableId == ownerQuestion.StableId)
                return mark;
        return ResolveBasePositionReference(owner, reference);
    }

    private List<ExamRecordResolvedMembership> BuildMemberships()
    {
        var memberships = new List<ExamRecordResolvedMembership>();
        foreach (var container in _base.SharedMarks.Concat(_base.ScoreGroups))
        {
            if (container.StableId is not { Length: > 0 } stableId) continue;
            if (_retiredAll.Contains(stableId)) continue;
            List<string> members;
            if (_membershipOverrides.TryGetValue(stableId, out var overridden))
                members = overridden.ToList();
            else
                members = ResolveBaseMembers(container);
            if (_droppedMemberships.TryGetValue(stableId, out var dropped))
                members = members.Where(member => !dropped.Contains(member)).ToList();
            memberships.Add(new ExamRecordResolvedMembership(
                container.OwnerQuestion?.StableId ?? "",
                stableId,
                container.Kind,
                container.Ref,
                members.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList()));
        }
        foreach (var created in _createdContainers)
        {
            if (created.Kind is not (ExamRecordContainerKind.SharedMark or ExamRecordContainerKind.ScoreGroup)) continue;
            if (!_membershipOverrides.TryGetValue(created.StableId, out var members)) continue;
            if (memberships.Any(existing => string.Equals(existing.ContainerStableId, created.StableId, StringComparison.Ordinal)))
                continue;
            memberships.Add(new ExamRecordResolvedMembership(
                created.OwnerQuestionStableId ?? "",
                created.StableId,
                created.Kind,
                _createdLocalIds.GetValueOrDefault(created.StableId),
                members.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList()));
        }
        return memberships;
    }
}
