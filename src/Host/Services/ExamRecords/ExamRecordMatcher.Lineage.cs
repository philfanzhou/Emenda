using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

public sealed partial class ExamRecordMatcher
{
    private sealed record SubmittedPredecessorLink(string Kind, string StableId, List<string> EvidenceIds);

    private static List<SubmittedPredecessorLink> ReadLineageLinks(JsonObject node)
    {
        var links = new List<SubmittedPredecessorLink>();
        if (node["lineage"] is not JsonObject lineage || lineage["predecessors"] is not JsonArray predecessors) return links;
        foreach (var link in predecessors.OfType<JsonObject>())
        {
            var kind = ExamRecordJson.StringMember(link, "kind") ?? "";
            var stableId = ExamRecordJson.StringMember(link, "stableId") ?? "";
            var ids = new List<string>();
            if (link["evidence"] is JsonArray evidence)
                foreach (var item in evidence)
                    if (item is JsonValue value && value.TryGetValue<string>(out var id)) ids.Add(id);
            links.Add(new SubmittedPredecessorLink(kind, stableId, ids.Distinct(StringComparer.Ordinal).ToList()));
        }
        return links;
    }

    private void ConfigureLineageGroups()
    {
        var splitGroups = new Dictionary<string, LineageGroup>(StringComparer.Ordinal);
        foreach (var node in _allNodes)
        {
            if (!node.Node.ContainsKey("lineage")) continue;
            if (node.Node["lineage"] is not JsonObject)
            {
                var malformed = new LineageGroup
                {
                    PredecessorStableId = "",
                    Valid = false,
                    Rejection = ExamRecordRejectionCode.StaleLineage,
                    Detail = "lineage must be an object carrying split or merge predecessor links with evidence",
                };
                malformed.Nodes.Add(node);
                _lineageGroups[node] = malformed;
                continue;
            }
            var links = ReadLineageLinks(node.Node);
            LineageGroup? invalid = null;
            if (links.Count == 0 || links.Any(link => link.Kind is not ("split" or "merge") ||
                                                      string.IsNullOrEmpty(link.StableId) || link.EvidenceIds.Count == 0))
            {
                invalid = new LineageGroup { PredecessorStableId = "", Valid = false, Rejection = ExamRecordRejectionCode.StaleLineage, Detail = "lineage requires non-empty split or merge predecessor links with evidence" };
            }
            else if (links.Any(link => link.Kind == "split") && links.Any(link => link.Kind == "merge"))
            {
                invalid = new LineageGroup { PredecessorStableId = links[0].StableId, Valid = false, Rejection = ExamRecordRejectionCode.StaleLineage, Detail = "one container cannot mix split and merge predecessor links" };
            }
            if (invalid is not null)
            {
                invalid.Nodes.Add(node);
                _lineageGroups[node] = invalid;
                continue;
            }
            if (links[0].Kind == "split")
            {
                if (links.Count != 1)
                {
                    var bad = new LineageGroup { PredecessorStableId = links[0].StableId, Valid = false, Rejection = ExamRecordRejectionCode.StaleLineage, Detail = "a split descendant names one split predecessor link" };
                    bad.Nodes.Add(node);
                    _lineageGroups[node] = bad;
                    continue;
                }
                var predecessorId = links[0].StableId;
                if (!splitGroups.TryGetValue(predecessorId, out var group))
                {
                    group = new LineageGroup { PredecessorStableId = predecessorId, IsSplit = true, PredecessorStableIds = [predecessorId] };
                    splitGroups[predecessorId] = group;
                }
                group.Nodes.Add(node);
                _lineageGroups[node] = group;
            }
            else
            {
                var distinctPredecessors = links.Select(link => link.StableId).Distinct(StringComparer.Ordinal).ToList();
                if (links.Any(link => link.Kind != "merge") || distinctPredecessors.Count < 2)
                {
                    var bad = new LineageGroup { PredecessorStableId = links[0].StableId, Valid = false, Rejection = ExamRecordRejectionCode.StaleLineage, Detail = "a merge requires two or more distinct merge predecessors" };
                    bad.Nodes.Add(node);
                    _lineageGroups[node] = bad;
                    continue;
                }
                var group = new LineageGroup
                {
                    PredecessorStableId = distinctPredecessors[0],
                    IsSplit = false,
                    PredecessorStableIds = distinctPredecessors,
                };
                group.Nodes.Add(node);
                _lineageGroups[node] = group;
            }
        }
        foreach (var group in _lineageGroups.Values.Distinct())
            EvaluateLineageGroup(group);
    }

    private void EvaluateLineageGroup(LineageGroup group)
    {
        if (group.Evaluated) return;
        group.Evaluated = true;
        if (group.Rejection is not null) return;

        if (!_actor.IsAuthorizedCorrectionActor)
        {
            group.Rejection = ExamRecordRejectionCode.Unauthorized;
            group.Detail = "a split or merge requires an authorized teacher or service verification";
            return;
        }
        if (group.IsSplit && group.Nodes.Count < 2)
        {
            group.Rejection = ExamRecordRejectionCode.StaleLineage;
            group.Detail = "a split requires two or more descendant containers";
            return;
        }
        if (!group.IsSplit && group.Nodes.Count != 1)
        {
            group.Rejection = ExamRecordRejectionCode.StaleLineage;
            group.Detail = "a merge produces one container";
            return;
        }

        var predecessors = new List<BaseContainer>();
        foreach (var predecessorId in group.PredecessorStableIds)
        {
            if (_base.Retired.Contains(predecessorId) || _retiredPredecessors.Contains(predecessorId) ||
                _scope.RetiredStableIds.Contains(predecessorId))
            {
                group.Rejection = ExamRecordRejectionCode.RetiredStableId;
                group.Detail = "a predecessor stable identifier is retired and preserved only in history";
                return;
            }
            if (_scope.ForeignStableIds.Contains(predecessorId))
            {
                group.Rejection = ExamRecordRejectionCode.ForeignReference;
                group.Detail = "a predecessor stable identifier belongs to another learner activity";
                return;
            }
            if (!_base.ByStableId.TryGetValue(predecessorId, out var predecessor))
            {
                group.Rejection = ExamRecordRejectionCode.UnknownStableId;
                group.Detail = "a predecessor stable identifier does not name a container of the base revision";
                return;
            }
            var nodeKind = group.Nodes[0].Kind;
            if (predecessor.Kind != nodeKind || group.Nodes.Any(node => node.Kind != nodeKind))
            {
                group.Rejection = ExamRecordRejectionCode.KindMismatch;
                group.Detail = "a lineage container and its predecessor must have the same container kind";
                return;
            }
            predecessors.Add(predecessor);
        }

        var splitRegionKeys = new HashSet<string>(StringComparer.Ordinal);
        var allSources = new List<string>();
        foreach (var node in group.Nodes)
        {
            var links = ReadLineageLinks(node.Node);
            foreach (var link in links)
            {
                var linkFreshCrop = false;
                var linkFreshOther = false;
                foreach (var id in link.EvidenceIds)
                {
                    allSources.Add(id);
                    if (_evidenceErrors.TryGetValue(id, out var error))
                    {
                        if (error.Error == EvidenceError.MissingSource)
                        {
                            group.Disputed = true;
                            group.DisputedSources.Add(id);
                            continue;
                        }
                        group.Rejection = error.Error == EvidenceError.StaleSource
                            ? ExamRecordRejectionCode.StaleSource
                            : ExamRecordRejectionCode.InvalidEvidence;
                        group.Detail = error.Detail;
                        return;
                    }
                    if (!_evidence.TryGetValue(id, out var descriptor))
                    {
                        group.Rejection = ExamRecordRejectionCode.InvalidEvidence;
                        group.Detail = "lineage evidence is not defined in the base snapshot or this submission";
                        return;
                    }
                    if (_freshBoundaryEvidenceIds.Contains(id))
                    {
                        linkFreshCrop = true;
                        var key = string.Join("|", descriptor.PageId.ToLowerInvariant(), descriptor.RegionId ?? "", descriptor.CropDigest ?? "",
                            descriptor.X.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                            descriptor.Y.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                            descriptor.Width.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                            descriptor.Height.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                        splitRegionKeys.Add(key);
                    }
                    else if (descriptor.Fresh)
                    {
                        linkFreshOther = true;
                    }
                }
                if (!linkFreshCrop)
                {
                    if (linkFreshOther)
                    {
                        group.Disputed = true;
                        group.DisputedSources.AddRange(link.EvidenceIds);
                    }
                    else
                    {
                        group.Rejection = ExamRecordRejectionCode.StaleLineage;
                        group.Detail = "a change of granularity requires fresh verified boundary evidence, not stored evidence";
                        return;
                    }
                }
            }
        }
        if (group.IsSplit && splitRegionKeys.Count < 2)
        {
            group.Disputed = true;
            if (group.DisputedSources.Count == 0) group.DisputedSources.AddRange(allSources);
        }
        if (group.Disputed)
        {
            group.DisputedSources = group.DisputedSources.Distinct(StringComparer.Ordinal).ToList();
            if (group.DisputedSources.Count == 0) group.DisputedSources = allSources.Distinct(StringComparer.Ordinal).ToList();
            return;
        }
        foreach (var predecessor in predecessors)
        {
            if (IsBlocked(predecessor) && _resolvedAlignmentIds.Contains(predecessor.StableId ?? ""))
                continue;
            if (IsBlocked(predecessor) && !_actor.IsAuthorizedCorrectionActor)
            {
                group.Rejection = ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope;
                group.Detail = "a scope carrying unresolvedAlignment cannot be split or merged until new evidence resolves it";
                return;
            }
        }
        group.Valid = true;
    }

    private Resolution NewLineageResolution(SubmittedNode node)
    {
        var resolution = new Resolution
        {
            Ref = node.Ref,
            ContainerKind = node.Kind,
            CreatedByLineage = true,
        };
        if (node.Kind == ExamRecordContainerKind.ResponsePosition)
        {
            if (node.Subpart is not null)
            {
                resolution.OwnerSubpartStableId = _subpartResolutions.GetValueOrDefault(node.Subpart);
                resolution.OwnerQuestionStableId = resolution.OwnerSubpartStableId is not null
                    ? OwnerQuestionOfSubpart(resolution.OwnerSubpartStableId)
                    : (node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question));
            }
            else
            {
                resolution.OwnerQuestionStableId = node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question);
            }
        }
        else
        {
            resolution.OwnerQuestionStableId = node.Question is null ? null : _questionResolutions.GetValueOrDefault(node.Question);
        }
        return resolution;
    }

    private SubmittedNode? ProcessLineageNode(SubmittedNode node)
    {
        if (node.StableId is not null)
        {
            var rejected = NewResolution(node);
            rejected.Kind = ResolutionKind.Rejected;
            rejected.Rejection = ExamRecordRejectionCode.UnknownStableId;
            rejected.Detail = "a client-supplied stable identifier cannot name a new lineage container";
            node.Resolution = rejected;
            AddOutcome(node, rejected);
            return null;
        }
        if (!_lineageGroups.TryGetValue(node, out var group))
        {
            ConfigureLineageGroups();
            group = _lineageGroups[node];
        }
        var resolution = NewLineageResolution(node);

        if (group.Rejection is not null)
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = group.Rejection;
            resolution.Detail = group.Detail;
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }
        if (group.Disputed)
        {
            var alignment = new ExamRecordRecordedAlignment(
                group.PredecessorStableId is { Length: > 0 } predecessorStable ? predecessorStable : null,
                group.Nodes[0].Ref,
                ExamRecordAlignmentReason.CompetingBoundaries,
                group.DisputedSources,
                [],
                "the submitted evidence does not establish a unique change of granularity");
            resolution.Kind = ResolutionKind.Unresolved;
            resolution.UnresolvedReason = ExamRecordAlignmentReason.CompetingBoundaries;
            resolution.Detail = alignment.Note;
            resolution.Alignments.Add(alignment);
            MountAlignments(resolution);
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }
        if (node.Kind == ExamRecordContainerKind.ResponsePosition && resolution.OwnerQuestionStableId is null)
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.InvalidReference;
            resolution.Detail = "a lineage descendant position requires a resolved owning question";
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }
        if (node.Kind == ExamRecordContainerKind.Subpart && resolution.OwnerQuestionStableId is null)
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = ExamRecordRejectionCode.InvalidReference;
            resolution.Detail = "a lineage descendant subpart requires a resolved owning question";
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }

        var citations = CheckCitations(node.Node);
        if (citations.Rejection is not null)
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = citations.Rejection;
            resolution.Detail = citations.Detail;
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }
        if (citations.UnresolvedReason is not null)
        {
            resolution.Kind = ResolutionKind.Unresolved;
            resolution.UnresolvedReason = citations.UnresolvedReason;
            resolution.Detail = citations.Detail;
            resolution.Sources.AddRange(citations.Sources);
            resolution.Alignments.Add(new ExamRecordRecordedAlignment(null, node.Ref,
                citations.UnresolvedReason.Value, citations.Sources.ToList(), [], citations.Detail));
            MountAlignments(resolution);
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }
        if (!ValidateFactAuthority(node.Node, out var authorityCode, out var authorityDetail))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = authorityCode;
            resolution.Detail = authorityDetail;
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }
        if (!ValidateCorrections(node.Node, null, out var correctionCode, out var correctionDetail))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = correctionCode;
            resolution.Detail = correctionDetail;
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }

        var links = ReadLineageLinks(node.Node);
        var predecessorLinks = new List<ExamRecordPredecessorLink>();
        foreach (var link in links)
        {
            var bindings = BindEvidenceIds(link.EvidenceIds, out var missing);
            if (missing)
            {
                resolution.Kind = ResolutionKind.Rejected;
                resolution.Rejection = ExamRecordRejectionCode.InvalidEvidence;
                resolution.Detail = "lineage evidence is not defined in the base snapshot or this submission";
                node.Resolution = resolution;
                AddOutcome(node, resolution);
                return null;
            }
            predecessorLinks.Add(new ExamRecordPredecessorLink(link.Kind, link.StableId, bindings));
        }

        var createdCheck = new Resolution
        {
            Ref = node.Ref,
            ContainerKind = node.Kind,
            Kind = ResolutionKind.Created,
            CreatedByLineage = true,
        };
        if (!ValidateFreshBoundaryEvidence(node, createdCheck, out var freshCode, out var freshDetail))
        {
            resolution.Kind = ResolutionKind.Rejected;
            resolution.Rejection = freshCode;
            resolution.Detail = freshDetail;
            node.Resolution = resolution;
            AddOutcome(node, resolution);
            return null;
        }

        if (node.Kind == ExamRecordContainerKind.ResponsePosition)
        {
            var lineageDescriptors = new List<EvidenceDescriptorInfo>(citations.Descriptors);
            foreach (var link in links)
                foreach (var id in link.EvidenceIds)
                    if (_evidence.TryGetValue(id, out var descriptor)) lineageDescriptors.Add(descriptor);
            var cropConflict = CropConflictResolution(resolution, node, lineageDescriptors);
            if (cropConflict is not null)
            {
                MountAlignments(cropConflict);
                node.Resolution = cropConflict;
                AddOutcome(node, cropConflict);
                return null;
            }
        }

        var stableId = NewStableId();
        var lineageRecord = new ExamRecordLineageRecord(stableId, node.Kind, predecessorLinks);
        _lineages.Add(lineageRecord);
        _freshBoundaryContainerIds.Add(stableId);
        if (HasAcceptedFreshAllocation(node.Node)) _allocatedBoundaryIds.Add(stableId);
        _createdLocalIds[stableId] = node.Ref;

        var label = ExamRecordJson.FactString(node.Node, "printedLabel");
        _createdContainers.Add(new ExamRecordResolvedContainer(
            stableId,
            node.Kind,
            ExamRecordJson.FactString(node.Node, "paperSection"),
            ExamRecordJson.FactString(node.Node, "printedNumber"),
            ExamRecordJson.FactString(node.Node, "printedPath"),
            label,
            resolution.OwnerQuestionStableId,
            resolution.OwnerSubpartStableId,
            Created: true,
            Matched: false,
            DeclaredButUncaptured: false,
            ResolvedAlignment: false,
            Lineage: lineageRecord));

        foreach (var predecessorId in group.PredecessorStableIds)
        {
            if (_retiredPredecessors.Contains(predecessorId)) continue;
            _retiredPredecessors.Add(predecessorId);
            _retiredAll.Add(predecessorId);
            _reservedStableIds.Add(predecessorId);
            if (_base.ByStableId.TryGetValue(predecessorId, out var predecessor) && predecessor.AlignmentReason is not null)
                _resolvedAlignmentIds.Add(predecessorId);
        }

        resolution.Kind = ResolutionKind.Created;
        resolution.StableId = stableId;
        resolution.Lineage = lineageRecord;
        node.Resolution = resolution;
        _submittedStableIdsByRef[node.Ref] = stableId;
        _lineageCreatedStableIds.Add(stableId);
        AddOutcome(node, resolution);
        return node;
    }

    private readonly HashSet<string> _lineageCreatedStableIds = new(StringComparer.Ordinal);
    private readonly Dictionary<SubmittedNode, string> _questionResolutions = new();
    private readonly Dictionary<SubmittedNode, string> _subpartResolutions = new();

    private string? OwnerQuestionOfSubpart(string subpartStableId)
    {
        if (_base.ByStableId.TryGetValue(subpartStableId, out var subpart)) return subpart.OwnerQuestion?.StableId;
        var created = _createdContainers.FirstOrDefault(container =>
            string.Equals(container.StableId, subpartStableId, StringComparison.Ordinal));
        return created?.OwnerQuestionStableId;
    }

    private sealed class LineageGroup
    {
        public required string PredecessorStableId { get; init; }
        public bool IsSplit { get; init; }
        public List<string> PredecessorStableIds { get; init; } = new();
        public List<SubmittedNode> Nodes { get; } = new();
        public bool Evaluated { get; set; }
        public bool Valid { get; set; }
        public bool Disputed { get; set; }
        public List<string> DisputedSources { get; set; } = new();
        public ExamRecordRejectionCode? Rejection { get; set; }
        public string? Detail { get; set; }
    }
}
