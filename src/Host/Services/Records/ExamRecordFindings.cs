using System.Text.Json.Serialization;

namespace Emenda.Host.Services.Records;

/// <summary>Severity of an exam record finding: error rejects or blocks, warning is an acceptable gap or unresolved detail, info is optional detail or a retained unknown.</summary>
public static class ExamRecordSeverity
{
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";
}

/// <summary>Outcome of a preflight or synchronous validation, matching the record wire contract.</summary>
public static class ExamRecordOutcome
{
    public const string Accepted = "accepted";
    public const string AcceptedWithGaps = "accepted_with_gaps";
    public const string Rejected = "rejected";
}

/// <summary>Optional location detail of a finding: page, evidence descriptor and container identifiers plus the field path relative to that scope.</summary>
public sealed record ExamRecordFindingLocation(
    [property: JsonPropertyName("pageId")] string? PageId = null,
    [property: JsonPropertyName("evidenceId")] string? EvidenceId = null,
    [property: JsonPropertyName("container")] string? Container = null,
    [property: JsonPropertyName("field")] string? Field = null);

/// <summary>
/// One deterministic finding in the versioned wire diagnostic shape. RuleId is the stable catalogue identifier,
/// RuleVersion is the applied catalogue version, Pointer is an RFC 6901 pointer to the scoped fact or field,
/// and Repair is the safe recovery action. Findings never remove or rewrite recorded facts.
/// </summary>
public sealed record ExamRecordFinding(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("ruleId")] string RuleId,
    [property: JsonPropertyName("ruleVersion")] string RuleVersion,
    [property: JsonPropertyName("pointer")] string Pointer,
    [property: JsonPropertyName("location")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExamRecordFindingLocation? Location,
    [property: JsonPropertyName("repair")] string Repair,
    [property: JsonPropertyName("details")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, object?>? Details = null)
{
    public static ExamRecordFinding FromRule(
        string code,
        string pointer,
        ExamRecordFindingLocation? location = null,
        IReadOnlyDictionary<string, object?>? details = null)
    {
        var rule = ExamRecordRuleCatalogue.Require(code);
        return new(rule.Code, rule.Severity, rule.Id, ExamRecordRuleCatalogue.Version, pointer, location, rule.Repair, details);
    }
}

/// <summary>Internal rule hit collected by the checks before it is turned into a catalogue finding.</summary>
internal sealed record ExamRecordRuleHit(
    string Code,
    string Pointer,
    ExamRecordFindingLocation? Location = null,
    IReadOnlyDictionary<string, object?>? Details = null);

/// <summary>An outstanding evidence, alignment or review item that remains after the proposed change.</summary>
public sealed record ExamRecordPendingItem(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("pointer")] string Pointer,
    [property: JsonPropertyName("containerRef")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContainerRef = null,
    [property: JsonPropertyName("count")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Count = null);

/// <summary>One gap kind and its positive count inside a coverage slice.</summary>
public sealed record ExamRecordCoverageGap(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("note")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

/// <summary>One independent coverage slice: total equals the declared inventory containers, covered plus gap counts equals total.</summary>
public sealed record ExamRecordCoverageSlice(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("covered")] int Covered,
    [property: JsonPropertyName("gaps")] IReadOnlyList<ExamRecordCoverageGap> Gaps);

/// <summary>
/// The four independent coverage slices over the declared inventory (pages, questions, answer areas and evaluation).
/// The slices are never collapsed into one percentage; basis is declared_inventory until an independent inventory exists.
/// </summary>
public sealed record ExamRecordCoverage(
    [property: JsonPropertyName("basis")] string Basis,
    [property: JsonPropertyName("pages")] ExamRecordCoverageSlice Pages,
    [property: JsonPropertyName("questions")] ExamRecordCoverageSlice Questions,
    [property: JsonPropertyName("answerAreas")] ExamRecordCoverageSlice AnswerAreas,
    [property: JsonPropertyName("evaluation")] ExamRecordCoverageSlice Evaluation);

/// <summary>Page inspection states distinguished by page coverage.</summary>
public enum PageInspectionState
{
    Unchecked,
    Checked,
    CheckedBlank,
    Unreadable,
    Inaccessible,
}

/// <summary>Authorized page baseline entry (digest and optional source version) used for stale-evidence checks.</summary>
public sealed record ExamRecordAuthorizedPage(string? SourceVersion, string Digest);

/// <summary>Authorized extraction region identity used to verify a verified_crop descriptor.</summary>
public sealed record ExamRecordAuthorizedRegion(Guid PageId, string CropDigest);

/// <summary>
/// Authorized snapshot context shared by preview and save checks. Every member is optional; an absent member
/// means the check that needs it cannot be evaluated and is skipped rather than assumed.
/// </summary>
public sealed class ExamRecordValidationContext
{
    /// <summary>Page inspection observations from the authorized archive snapshot; absent means derive from cited evidence.</summary>
    public IReadOnlyDictionary<Guid, PageInspectionState>? PageStates { get; init; }

    /// <summary>Authorized page baseline (pageId to digest and source version) for stale-evidence checks.</summary>
    public IReadOnlyDictionary<Guid, ExamRecordAuthorizedPage>? AuthorizedPages { get; init; }

    /// <summary>Authorized verified extraction regions (regionId to page and crop digest) for stale-annotation checks.</summary>
    public IReadOnlyDictionary<Guid, ExamRecordAuthorizedRegion>? AuthorizedRegions { get; init; }

    /// <summary>Authorized external link targets as "kind:targetId" strings; absent means target existence is not rechecked here.</summary>
    public IReadOnlySet<string>? AuthorizedExternalTargets { get; init; }

    /// <summary>Authorized paper identifier used to reject a paper link targeting another paper.</summary>
    public Guid? AuthorizedPaperId { get; init; }

    /// <summary>Local references known by the reference resolver to be expired from an earlier base or submission.</summary>
    public IReadOnlySet<string>? ExpiredReferences { get; init; }

    internal IReadOnlyDictionary<(string Page, string Id), ScoreSource> Marks { get; init; } = new Dictionary<(string, string), ScoreSource>();

    public static ExamRecordValidationContext Empty { get; } = new();
}

/// <summary>Result of validating a complete proposed snapshot against an optional authorized baseline.</summary>
public sealed record ExamRecordValidationResult(
    [property: JsonPropertyName("ruleVersion")] string RuleVersion,
    [property: JsonPropertyName("ruleDigest")] string RuleDigest,
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("findings")] IReadOnlyList<ExamRecordFinding> Findings,
    [property: JsonPropertyName("coverage")] ExamRecordCoverage Coverage,
    [property: JsonPropertyName("reconciliation")] ExamRecordReconciliation Reconciliation,
    [property: JsonPropertyName("pendingItems")] IReadOnlyList<ExamRecordPendingItem> PendingItems);

/// <summary>Result of checking a scoped proposed change (delta) against an authorized baseline.</summary>
public sealed record ExamRecordChangeResult(
    [property: JsonPropertyName("ruleVersion")] string RuleVersion,
    [property: JsonPropertyName("ruleDigest")] string RuleDigest,
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("findings")] IReadOnlyList<ExamRecordFinding> Findings);
