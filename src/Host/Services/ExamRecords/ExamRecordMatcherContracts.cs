using System.Text.Json.Nodes;

namespace Emenda.Host.Services.ExamRecords;

/// <summary>The five identity-bearing containers of a formatVersion 1 exam record.</summary>
public enum ExamRecordContainerKind
{
    Question,
    Subpart,
    ResponsePosition,
    SharedMark,
    ScoreGroup,
}

/// <summary>Per-reference outcome reported in a save receipt (ruoyu.study/exam-record/v1).</summary>
public enum ExamRecordMatchOutcome
{
    Matched,
    Created,
    Unresolved,
    Rejected,
}

/// <summary>Stable reason codes for rejected references, boundary changes and links.</summary>
public enum ExamRecordRejectionCode
{
    ForeignReference,
    ExpiredReference,
    TargetNotFound,
    CrossScopeTarget,
    UnknownStableId,
    RetiredStableId,
    DuplicateReference,
    DuplicateStableId,
    KindMismatch,
    ServiceOnlyMember,
    InvalidEvidence,
    StaleSource,
    MissingSource,
    InvalidCorrection,
    Unauthorized,
    StaleLineage,
    UnresolvedAlignmentBlocksScope,
    DuplicateMember,
    DuplicateGroup,
    ConflictingSignature,
    SharedMarkNeverMergesPositions,
    InferredLink,
    NotVerifiedLink,
    InvalidReference,
    InvalidRequest,
}

/// <summary>Reasons carried by an explicit unresolved alignment.</summary>
public enum ExamRecordAlignmentReason
{
    RepeatedNumber,
    Continuation,
    DistantAnswerCard,
    CompetingBoundaries,
    MissingSource,
    Other,
}

/// <summary>Wire and body spelling of container kinds, reasons and rejection codes.</summary>
public static class ExamRecordWireNames
{
    public static string Kind(ExamRecordContainerKind kind) => kind switch
    {
        ExamRecordContainerKind.Question => "question",
        ExamRecordContainerKind.Subpart => "subpart",
        ExamRecordContainerKind.ResponsePosition => "responsePosition",
        ExamRecordContainerKind.SharedMark => "sharedMark",
        ExamRecordContainerKind.ScoreGroup => "scoreGroup",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string Outcome(ExamRecordMatchOutcome outcome) => outcome switch
    {
        ExamRecordMatchOutcome.Matched => "matched",
        ExamRecordMatchOutcome.Created => "created",
        ExamRecordMatchOutcome.Unresolved => "unresolved",
        ExamRecordMatchOutcome.Rejected => "rejected",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };

    public static string AlignmentReason(ExamRecordAlignmentReason reason) => reason switch
    {
        ExamRecordAlignmentReason.RepeatedNumber => "repeated_number",
        ExamRecordAlignmentReason.Continuation => "continuation",
        ExamRecordAlignmentReason.DistantAnswerCard => "distant_answer_card",
        ExamRecordAlignmentReason.CompetingBoundaries => "competing_boundaries",
        ExamRecordAlignmentReason.MissingSource => "missing_source",
        ExamRecordAlignmentReason.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    public static string ReasonCode(ExamRecordRejectionCode code) => code switch
    {
        ExamRecordRejectionCode.ForeignReference => "foreign_reference",
        ExamRecordRejectionCode.ExpiredReference => "expired_reference",
        ExamRecordRejectionCode.TargetNotFound => "target_not_found",
        ExamRecordRejectionCode.CrossScopeTarget => "cross_scope_target",
        ExamRecordRejectionCode.UnknownStableId => "unknown_stable_id",
        ExamRecordRejectionCode.RetiredStableId => "retired_stable_id",
        ExamRecordRejectionCode.DuplicateReference => "duplicate_reference",
        ExamRecordRejectionCode.DuplicateStableId => "duplicate_stable_id",
        ExamRecordRejectionCode.KindMismatch => "kind_mismatch",
        ExamRecordRejectionCode.ServiceOnlyMember => "untrusted_field",
        ExamRecordRejectionCode.InvalidEvidence => "invalid_evidence",
        ExamRecordRejectionCode.StaleSource => "stale_evidence",
        ExamRecordRejectionCode.MissingSource => "missing_source",
        ExamRecordRejectionCode.InvalidCorrection => "invalid_correction",
        ExamRecordRejectionCode.Unauthorized => "unauthorized",
        ExamRecordRejectionCode.StaleLineage => "stale_lineage",
        ExamRecordRejectionCode.UnresolvedAlignmentBlocksScope => "unresolved_alignment_blocks_scope",
        ExamRecordRejectionCode.DuplicateMember => "duplicate_member",
        ExamRecordRejectionCode.DuplicateGroup => "duplicate_group",
        ExamRecordRejectionCode.ConflictingSignature => "conflicting_signature",
        ExamRecordRejectionCode.SharedMarkNeverMergesPositions => "shared_mark_never_merges_positions",
        ExamRecordRejectionCode.InferredLink => "inferred_link",
        ExamRecordRejectionCode.NotVerifiedLink => "not_verified_link",
        ExamRecordRejectionCode.InvalidReference => "invalid_reference",
        ExamRecordRejectionCode.InvalidRequest => "invalid_request",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };

    public static string LinkKind(ExamRecordExternalLinkKind kind) => kind switch
    {
        ExamRecordExternalLinkKind.Paper => "paper",
        ExamRecordExternalLinkKind.Question => "question",
        ExamRecordExternalLinkKind.Candidate => "candidate",
        ExamRecordExternalLinkKind.Mistake => "mistake",
        ExamRecordExternalLinkKind.Catalog => "catalog",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

/// <summary>Trusted actor reference from the request context. Never taken from a client payload.</summary>
public sealed record ExamRecordActor(string Role, string Ref)
{
    public bool IsService => string.Equals(Role, "service", StringComparison.Ordinal);
    public bool IsAuthorizedCorrectionActor => Role is "teacher" or "service";

    public static ExamRecordActor Agent(string reference) => new("agent", reference);
    public static ExamRecordActor Teacher(string reference) => new("teacher", reference);
    public static ExamRecordActor Service(string reference) => new("service", reference);
}

/// <summary>Authorized archive page descriptor used for evidence baseline checks.</summary>
public sealed record ExamRecordPage(
    string PageId,
    int Order,
    string Digest,
    string? SourceVersion = null,
    string? Role = null);

/// <summary>References returned by an earlier receipt for one activity and base revision.</summary>
public sealed record ExamRecordEarlierReceipt(
    string ActivityId,
    int BaseRevision,
    IReadOnlyDictionary<string, string> ReferencesToStableIds);

/// <summary>
/// One learner activity (an archived exam) and the base revision a submission is matched against.
/// Everything the matcher knows about other scopes and history is explicit here so the matcher is pure.
/// </summary>
public sealed record ExamRecordScope
{
    public required string ActivityId { get; init; }
    public required int BaseRevision { get; init; }
    public required JsonObject BaseBody { get; init; }
    public IReadOnlyList<JsonObject> PriorRevisions { get; init; } = [];
    public IReadOnlySet<string> RetiredStableIds { get; init; } = new HashSet<string>();
    public IReadOnlyList<ExamRecordEarlierReceipt> EarlierReceipts { get; init; } = [];
    public IReadOnlySet<string> ForeignLocalRefs { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> ForeignStableIds { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> ExpiredLocalRefs { get; init; } = new HashSet<string>();
    public IReadOnlyList<ExamRecordPage>? CurrentPages { get; init; }
}

/// <summary>A submitted delta in formatVersion 1 container shape plus its new evidence descriptors.</summary>
public sealed record ExamRecordSubmission
{
    public required ExamRecordActor Actor { get; init; }
    public JsonArray Evidence { get; init; } = [];
    public JsonArray Questions { get; init; } = [];
}

/// <summary>Evidence descriptor binding that keeps its original source version and digest.</summary>
public sealed record ExamRecordEvidenceBinding(
    string Id,
    string PageId,
    string SourceVersion,
    string SourceDigest,
    string LocatorKind,
    string? RegionId,
    string? CropDigest,
    double X,
    double Y,
    double Width,
    double Height,
    bool Approximate,
    bool Fresh);

public sealed record ExamRecordAlignmentCandidate(
    string StableId,
    string Reference,
    ExamRecordContainerKind Kind);

/// <summary>
/// An explicit resolution gap. ContainerStableId is set when the marker mounts on an existing
/// container; it is null when the reading could not be attached to any container and nothing is saved.
/// </summary>
public sealed record ExamRecordRecordedAlignment(
    string? ContainerStableId,
    string SubmittedRef,
    ExamRecordAlignmentReason Reason,
    IReadOnlyList<string> Sources,
    IReadOnlyList<ExamRecordAlignmentCandidate> Candidates,
    string? Note);

public sealed record ExamRecordReferenceOutcome(
    string Reference,
    ExamRecordContainerKind Kind,
    ExamRecordMatchOutcome Outcome,
    string? StableId,
    ExamRecordRejectionCode? Rejection,
    ExamRecordAlignmentReason? UnresolvedReason,
    string? Detail,
    ExamRecordRecordedAlignment? Alignment);

public sealed record ExamRecordPredecessorLink(
    string Kind,
    string PredecessorStableId,
    IReadOnlyList<ExamRecordEvidenceBinding> Evidence);

public sealed record ExamRecordLineageRecord(
    string StableId,
    ExamRecordContainerKind Kind,
    IReadOnlyList<ExamRecordPredecessorLink> Predecessors);

/// <summary>Membership dropped because a predecessor retired or a position changed owner.</summary>
public sealed record ExamRecordDetachedDependency(
    string ContainerStableId,
    ExamRecordContainerKind Kind,
    IReadOnlyList<string> MemberStableIds,
    string Reason);

/// <summary>Current container after applying the match plan; predecessors are never included.</summary>
public sealed record ExamRecordResolvedContainer(
    string StableId,
    ExamRecordContainerKind Kind,
    string? PaperSection,
    string? PrintedNumber,
    string? PrintedPath,
    string? PrintedLabel,
    string? OwnerQuestionStableId,
    string? OwnerSubpartStableId,
    bool Created,
    bool Matched,
    bool DeclaredButUncaptured,
    bool ResolvedAlignment,
    ExamRecordLineageRecord? Lineage);

/// <summary>Effective membership of one shared mark or score group resolved to stable identifiers.</summary>
public sealed record ExamRecordResolvedMembership(
    string OwnerQuestionStableId,
    string ContainerStableId,
    ExamRecordContainerKind Kind,
    string? LocalId,
    IReadOnlyList<string> MemberStableIds);

/// <summary>Created boundary container that received no fresh mark and stays unallocated.</summary>
public sealed record ExamRecordUnallocatedDescendant(
    string StableId,
    ExamRecordContainerKind Kind,
    string Reason);

/// <summary>Result of deterministic matching; E07/E10 apply it to build and validate the next revision.</summary>
public sealed record ExamRecordMatchResult
{
    public required IReadOnlyList<ExamRecordReferenceOutcome> Outcomes { get; init; }
    public required IReadOnlyList<ExamRecordRecordedAlignment> Alignments { get; init; }
    public required IReadOnlyList<ExamRecordLineageRecord> Lineages { get; init; }
    public required IReadOnlyList<string> RetiredStableIds { get; init; }
    public required IReadOnlyList<ExamRecordDetachedDependency> DetachedMemberships { get; init; }
    public required IReadOnlyList<string> ResolvedAlignmentStableIds { get; init; }
    public required IReadOnlyList<ExamRecordEvidenceBinding> NewEvidence { get; init; }
    public required IReadOnlyList<ExamRecordResolvedContainer> Containers { get; init; }
    public required IReadOnlyList<ExamRecordResolvedMembership> Memberships { get; init; }
    public required IReadOnlyList<ExamRecordUnallocatedDescendant> UnallocatedDescendants { get; init; }
    public required int EffectiveAnswerAreaTotal { get; init; }

    public bool HasRejections => Outcomes.Any(outcome => outcome.Outcome == ExamRecordMatchOutcome.Rejected);

    public ExamRecordReferenceOutcome? Outcome(string reference) =>
        Outcomes.LastOrDefault(outcome => string.Equals(outcome.Reference, reference, StringComparison.Ordinal));
}

public enum ExamRecordExternalLinkKind
{
    Paper,
    Question,
    Candidate,
    Mistake,
    Catalog,
}

/// <summary>
/// An existing target in the authorized learner scope (or a global catalog item for kind Catalog).
/// Nothing outside this registry may be linked.
/// </summary>
public sealed record ExamRecordAuthorizedLinkTarget(
    string? ActivityId,
    ExamRecordExternalLinkKind Kind,
    string TargetId,
    string? TargetVersion = null);

public sealed record ExamRecordExternalLinkProposal(
    ExamRecordActor Actor,
    ExamRecordExternalLinkKind Kind,
    string TargetId,
    string? TargetVersion,
    string Status,
    bool Inferred = false,
    IReadOnlyList<string>? Evidence = null);

public sealed record ExamRecordExternalLink(
    string Kind,
    string TargetId,
    string? TargetVersion,
    IReadOnlyList<string> EvidenceIds);

public sealed record ExamRecordExternalLinkDecision(
    bool Accepted,
    ExamRecordExternalLink? Link,
    ExamRecordRejectionCode? Rejection,
    string? Detail);
