using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

/// <summary>
/// Deterministic matcher for the approved identity rules of docs/design/ExamRecordIdentity.md.
/// It never reads images, never calls a model and never uses page order, list order, wording
/// similarity, agent order, confidence or majority. The matcher is pure: it returns a plan that
/// E07/E10 apply to build the next revision.
/// </summary>
public sealed partial class ExamRecordMatcher
{
    private readonly IExamRecordStableIdSource _stableIds;
    private readonly HashSet<string> _reservedStableIds = new(StringComparer.Ordinal);

    private ExamRecordScope _scope = null!;
    private ExamRecordSubmission _submission = null!;
    private ExamRecordActor _actor = null!;
    private BaseDocumentIndex _base = null!;
    private Dictionary<string, EvidenceDescriptorInfo> _evidence = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (EvidenceError Error, string Detail)> _evidenceErrors = new(StringComparer.Ordinal);
    private readonly List<ExamRecordEvidenceBinding> _newEvidence = new();
    private readonly HashSet<string> _freshBoundaryEvidenceIds = new(StringComparer.Ordinal);
    private List<PageBaseline> _baselinePages = new();

    private readonly List<SubmittedNode> _questionNodes = new();
    private readonly List<SubmittedNode> _allNodes = new();
    private readonly HashSet<string> _duplicateRefs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _duplicateStableIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _referenceCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _stableIdCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<SubmittedNode, LineageGroup> _lineageGroups = new();

    private readonly List<ExamRecordReferenceOutcome> _outcomes = new();
    private readonly List<ExamRecordRecordedAlignment> _recordedAlignments = new();
    private readonly Dictionary<string, ExamRecordRecordedAlignment> _mountedAlignments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _freshBoundaryContainerIds = new(StringComparer.Ordinal);
    private readonly List<ExamRecordLineageRecord> _lineages = new();
    private readonly List<ExamRecordDetachedDependency> _detached = new();
    private readonly List<string> _retiredPredecessors = new();
    private readonly List<string> _retiredDependents = new();
    private readonly HashSet<string> _retiredAll = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resolvedAlignmentIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _matchedStableIds = new(StringComparer.Ordinal);
    private readonly List<ExamRecordResolvedContainer> _createdContainers = new();
    private readonly List<ExamRecordResolvedMembership> _createdMemberships = new();
    private readonly List<ExamRecordUnallocatedDescendant> _unallocated = new();
    private readonly Dictionary<string, HashSet<string>> _droppedMemberships = new(StringComparer.Ordinal);
    private readonly HashSet<string> _allocatedBoundaryIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Question, string? Subpart)> _ownerOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _membershipOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _createdLocalIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _submittedStableIdsByRef = new(StringComparer.Ordinal);

    public ExamRecordMatcher(IExamRecordStableIdSource? stableIds = null)
    {
        _stableIds = stableIds ?? new ExamRecordStableIdSource();
    }

    public ExamRecordMatchResult Match(ExamRecordScope scope, ExamRecordSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(submission);
        ArgumentNullException.ThrowIfNull(submission.Actor);
        ResetState();
        _scope = scope;
        _submission = submission;
        _actor = submission.Actor;
        _base = ExamRecordBaseReader.Read(scope);
        foreach (var stableId in _base.ByStableId.Keys) _reservedStableIds.Add(stableId);
        foreach (var stableId in _base.Retired) _reservedStableIds.Add(stableId);
        foreach (var stableId in scope.RetiredStableIds) _reservedStableIds.Add(stableId);
        foreach (var priorId in PriorStableIds(scope)) _reservedStableIds.Add(priorId);

        PrepareEvidence();
        BuildSubmission();

        foreach (var question in _questionNodes)
            ProcessQuestion(question);

        return BuildResult();
    }

    private void ResetState()
    {
        _reservedStableIds.Clear();
        _evidenceErrors.Clear();
        _newEvidence.Clear();
        _freshBoundaryEvidenceIds.Clear();
        _questionNodes.Clear();
        _allNodes.Clear();
        _duplicateRefs.Clear();
        _duplicateStableIds.Clear();
        _referenceCounts.Clear();
        _stableIdCounts.Clear();
        _lineageGroups.Clear();
        _outcomes.Clear();
        _recordedAlignments.Clear();
        _mountedAlignments.Clear();
        _freshBoundaryContainerIds.Clear();
        _lineages.Clear();
        _detached.Clear();
        _retiredPredecessors.Clear();
        _retiredDependents.Clear();
        _retiredAll.Clear();
        _resolvedAlignmentIds.Clear();
        _matchedStableIds.Clear();
        _createdContainers.Clear();
        _createdMemberships.Clear();
        _unallocated.Clear();
        _droppedMemberships.Clear();
        _allocatedBoundaryIds.Clear();
        _ownerOverrides.Clear();
        _membershipOverrides.Clear();
        _createdLocalIds.Clear();
        _submittedStableIdsByRef.Clear();
        _lineageCreatedStableIds.Clear();
        _questionResolutions.Clear();
        _subpartResolutions.Clear();
    }

    private static IEnumerable<string> PriorStableIds(ExamRecordScope scope)
    {
        foreach (var prior in scope.PriorRevisions)
        {
            if (prior["questions"] is not JsonArray questions) continue;
            foreach (var question in questions.OfType<JsonObject>())
            {
                if (ExamRecordJson.StringMember(question, "stableId") is { Length: > 0 } q) yield return q;
                if (question["subparts"] is JsonArray subparts)
                    foreach (var subpart in subparts.OfType<JsonObject>())
                    {
                        if (ExamRecordJson.StringMember(subpart, "stableId") is { Length: > 0 } s) yield return s;
                        if (subpart["responsePositions"] is JsonArray subPositions)
                            foreach (var position in subPositions.OfType<JsonObject>())
                                if (ExamRecordJson.StringMember(position, "stableId") is { Length: > 0 } sp) yield return sp;
                    }
                if (question["responsePositions"] is JsonArray positions)
                    foreach (var position in positions.OfType<JsonObject>())
                        if (ExamRecordJson.StringMember(position, "stableId") is { Length: > 0 } p) yield return p;
                if (question["sharedMarks"] is JsonArray marks)
                    foreach (var mark in marks.OfType<JsonObject>())
                        if (ExamRecordJson.StringMember(mark, "stableId") is { Length: > 0 } m) yield return m;
                if (question["scoreGroups"] is JsonArray groups)
                    foreach (var group in groups.OfType<JsonObject>())
                        if (ExamRecordJson.StringMember(group, "stableId") is { Length: > 0 } g) yield return g;
            }
        }
    }

    private void PrepareEvidence()
    {
        _baselinePages = _scope.CurrentPages is null
            ? new List<PageBaseline>(_base.BasePages)
            : _scope.CurrentPages.Select(page => new PageBaseline(page.PageId, page.Order, page.Digest, page.SourceVersion, page.Role)).ToList();
        _evidence = new Dictionary<string, EvidenceDescriptorInfo>(_base.EvidenceById, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in _submission.Evidence)
        {
            if (item is not JsonObject descriptor) continue;
            var id = ExamRecordJson.StringMember(descriptor, "id");
            if (ExamRecordEvidenceReader.TryParse(descriptor, out var parsed, out var detail) != EvidenceError.None || parsed is null)
            {
                if (id is not null) _evidenceErrors[id] = (EvidenceError.Invalid, detail);
                continue;
            }
            if (!seen.Add(parsed.Id))
            {
                _evidenceErrors[parsed.Id] = (EvidenceError.Invalid, "duplicate evidence id in one submission");
                continue;
            }
            if (_base.EvidenceById.TryGetValue(parsed.Id, out var existingBase))
            {
                if (!string.Equals(existingBase.ShapeKey(), parsed.ShapeKey(), StringComparison.Ordinal))
                    _evidenceErrors[parsed.Id] = (EvidenceError.StaleSource,
                        "submission redefines an existing evidence descriptor with a different source version or region");
                continue; // identical re-declaration is not fresh evidence
            }
            var checkedInfo = ExamRecordEvidenceReader.WithBaseline(parsed, _baselinePages, fromBase: false, fresh: true,
                out var error, out var errorDetail);
            if (error != EvidenceError.None)
            {
                _evidenceErrors[parsed.Id] = (error, errorDetail);
                continue;
            }
            _evidence[parsed.Id] = checkedInfo;
            _newEvidence.Add(checkedInfo.ToBinding());
            if (string.Equals(checkedInfo.LocatorKind, "verified_crop", StringComparison.Ordinal))
                _freshBoundaryEvidenceIds.Add(checkedInfo.Id);
        }
    }

    private void BuildSubmission()
    {
        foreach (var item in _submission.Questions)
        {
            if (item is not JsonObject question) continue;
            var node = BuildQuestionNode(question, null);
            _questionNodes.Add(node);
        }
        foreach (var node in _allNodes)
        {
            if (_referenceCounts[node.Ref] > 1) _duplicateRefs.Add(node.Ref);
            if (node.StableId is not null && _stableIdCounts[node.StableId] > 1) _duplicateStableIds.Add(node.StableId);
        }
        ConfigureLineageGroups();
    }

    private void Register(SubmittedNode node)
    {
        _allNodes.Add(node);
        _referenceCounts[node.Ref] = _referenceCounts.GetValueOrDefault(node.Ref) + 1;
        if (node.StableId is not null) _stableIdCounts[node.StableId] = _stableIdCounts.GetValueOrDefault(node.StableId) + 1;
    }

    private SubmittedNode BuildQuestionNode(JsonObject node, SubmittedNode? parent)
    {
        var submitted = new SubmittedNode
        {
            Kind = ExamRecordContainerKind.Question,
            Ref = ExamRecordJson.StringMember(node, "ref") ?? "",
            Node = node,
            Parent = parent,
        };
        submitted.StableId = ExamRecordJson.StringMember(node, "stableId");
        Register(submitted);
        if (node["subparts"] is JsonArray subparts)
            foreach (var subpart in subparts.OfType<JsonObject>())
                submitted.Subparts.Add(BuildSubpartNode(subpart, submitted, submitted));
        if (node["responsePositions"] is JsonArray positions)
            foreach (var position in positions.OfType<JsonObject>())
                submitted.DirectPositions.Add(BuildPositionNode(position, submitted, submitted, null));
        if (node["sharedMarks"] is JsonArray sharedMarks)
            foreach (var mark in sharedMarks.OfType<JsonObject>())
                submitted.SharedMarks.Add(BuildSharedMarkNode(mark, submitted));
        if (node["scoreGroups"] is JsonArray scoreGroups)
            foreach (var group in scoreGroups.OfType<JsonObject>())
                submitted.ScoreGroups.Add(BuildScoreGroupNode(group, submitted));
        return submitted;
    }

    private SubmittedNode BuildSubpartNode(JsonObject node, SubmittedNode parent, SubmittedNode question)
    {
        var submitted = new SubmittedNode
        {
            Kind = ExamRecordContainerKind.Subpart,
            Ref = ExamRecordJson.StringMember(node, "ref") ?? "",
            Node = node,
            Parent = parent,
            Question = question,
        };
        submitted.StableId = ExamRecordJson.StringMember(node, "stableId");
        Register(submitted);
        if (node["responsePositions"] is JsonArray positions)
            foreach (var position in positions.OfType<JsonObject>())
                submitted.DirectPositions.Add(BuildPositionNode(position, submitted, question, submitted));
        return submitted;
    }

    private SubmittedNode BuildPositionNode(JsonObject node, SubmittedNode parent, SubmittedNode question, SubmittedNode? subpart)
    {
        var submitted = new SubmittedNode
        {
            Kind = ExamRecordContainerKind.ResponsePosition,
            Ref = ExamRecordJson.StringMember(node, "ref") ?? "",
            Node = node,
            Parent = parent,
            Question = question,
            Subpart = subpart,
        };
        submitted.StableId = ExamRecordJson.StringMember(node, "stableId");
        Register(submitted);
        return submitted;
    }

    private SubmittedNode BuildSharedMarkNode(JsonObject node, SubmittedNode question)
    {
        var submitted = new SubmittedNode
        {
            Kind = ExamRecordContainerKind.SharedMark,
            Ref = ExamRecordJson.StringMember(node, "id") ?? "",
            Node = node,
            Parent = question,
            Question = question,
        };
        submitted.StableId = ExamRecordJson.StringMember(node, "stableId");
        Register(submitted);
        return submitted;
    }

    private SubmittedNode BuildScoreGroupNode(JsonObject node, SubmittedNode question)
    {
        var submitted = new SubmittedNode
        {
            Kind = ExamRecordContainerKind.ScoreGroup,
            Ref = ExamRecordJson.StringMember(node, "id") ?? "",
            Node = node,
            Parent = question,
            Question = question,
        };
        submitted.StableId = ExamRecordJson.StringMember(node, "stableId");
        Register(submitted);
        return submitted;
    }

    private sealed class SubmittedNode
    {
        public required ExamRecordContainerKind Kind { get; init; }
        public required string Ref { get; init; }
        public required JsonObject Node { get; init; }
        public string? StableId { get; set; }
        public SubmittedNode? Parent { get; init; }
        public SubmittedNode? Question { get; init; }
        public SubmittedNode? Subpart { get; init; }
        public List<SubmittedNode> Subparts { get; } = new();
        public List<SubmittedNode> DirectPositions { get; } = new();
        public List<SubmittedNode> SharedMarks { get; } = new();
        public List<SubmittedNode> ScoreGroups { get; } = new();
        public Resolution? Resolution { get; set; }
        public bool OutcomeRecorded { get; set; }
    }

    private enum ResolutionKind
    {
        Matched,
        Created,
        Unresolved,
        Rejected,
    }

    private sealed class Resolution
    {
        public ResolutionKind Kind { get; set; }
        public string Ref { get; set; } = "";
        public ExamRecordContainerKind ContainerKind { get; set; }
        public string? StableId { get; set; }
        public BaseContainer? Existing { get; set; }
        public bool CreatedByLineage { get; set; }
        public bool OwnerChanged { get; set; }
        public BaseContainer? FormerOwnerQuestion { get; set; }
        public BaseContainer? FormerOwnerSubpart { get; set; }
        public string? NewOwnerSubpartStableId { get; set; }
        public string? OwnerQuestionStableId { get; set; }
        public string? OwnerSubpartStableId { get; set; }
        public ExamRecordLineageRecord? Lineage { get; set; }
        public ExamRecordRejectionCode? Rejection { get; set; }
        public ExamRecordAlignmentReason? UnresolvedReason { get; set; }
        public string? Detail { get; set; }
        public List<ExamRecordRecordedAlignment> Alignments { get; } = new();
        public List<string> Sources { get; } = new();
        public List<ExamRecordAlignmentCandidate> Candidates { get; } = new();
        public bool ResolutionCandidate { get; set; }
        public string? Note { get; set; }
        public List<string>? Membership { get; set; }
    }

    private string NewStableId()
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var candidate = _stableIds.Next();
            if (string.IsNullOrEmpty(candidate) || candidate.Length > 64) continue;
            if (_reservedStableIds.Contains(candidate)) continue;
            if (_base.ByStableId.ContainsKey(candidate) || _base.Retired.Contains(candidate)) continue;
            if (_createdContainers.Any(container => string.Equals(container.StableId, candidate, StringComparison.Ordinal))) continue;
            _reservedStableIds.Add(candidate);
            return candidate;
        }
        throw new InvalidOperationException("stable identifier source did not produce an unused identifier");
    }

    private void AddOutcome(SubmittedNode node, Resolution resolution)
    {
        if (node.OutcomeRecorded) return;
        node.OutcomeRecorded = true;
        var alignment = resolution.Alignments.FirstOrDefault();
        _outcomes.Add(new ExamRecordReferenceOutcome(
            node.Ref,
            node.Kind,
            resolution.Kind switch
            {
                ResolutionKind.Matched => ExamRecordMatchOutcome.Matched,
                ResolutionKind.Created => ExamRecordMatchOutcome.Created,
                ResolutionKind.Unresolved => ExamRecordMatchOutcome.Unresolved,
                _ => ExamRecordMatchOutcome.Rejected,
            },
            resolution.Kind is ResolutionKind.Matched or ResolutionKind.Created ? resolution.StableId : null,
            resolution.Kind == ResolutionKind.Rejected ? resolution.Rejection ?? ExamRecordRejectionCode.InvalidReference : null,
            resolution.Kind == ResolutionKind.Unresolved ? resolution.UnresolvedReason ?? ExamRecordAlignmentReason.Other : null,
            resolution.Detail,
            alignment));
    }
}
