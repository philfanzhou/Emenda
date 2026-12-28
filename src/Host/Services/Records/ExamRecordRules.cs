using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Emenda.Host.Services.Records;

/// <summary>
/// Stable rule codes published by the exam record rule catalogue (E05, #223).
/// A finding code identifies the deterministic check outcome; a finding ruleId is
/// <c>emenda.exam-record.&lt;code&gt;</c>. Codes are never reused for another meaning.
/// </summary>
public static class ExamRecordRuleCodes
{
    // Structural / schema-enforced checks.
    public const string ForbiddenIdentityMember = "forbidden_identity_member";
    public const string NullNotAllowedForField = "null_not_allowed_for_field";
    public const string UnknownMemberNotNamespaced = "unknown_member_not_namespaced";
    public const string CoarseLocatorNotACrop = "coarse_locator_not_a_crop";
    public const string CorrectionRequiresSupersedes = "correction_requires_supersedes";
    public const string FactEvidenceRequired = "fact_evidence_required";
    public const string UnsupportedFormatVersion = "unsupported_format_version";

    // Evidence, references, authority and ranges.
    public const string InvalidImageReference = "invalid_image_reference";
    public const string InvalidEvidence = "invalid_evidence";
    public const string DanglingEvidenceReference = "dangling_evidence_reference";
    public const string StaleEvidence = "stale_evidence";
    public const string StaleAnnotation = "stale_annotation";
    public const string ForeignReference = "foreign_reference";
    public const string InvalidRange = "invalid_range";
    public const string InvalidAlignment = "invalid_alignment";
    public const string FalseConfirmation = "false_confirmation";
    public const string FalseCertainty = "false_certainty";
    public const string UncertainMark = "uncertain_mark";

    // Response evidence.
    public const string MissingRegionWithoutMissingEvidence = "missing_region_without_missing_evidence";
    public const string ResponseStateConflict = "response_state_conflict";
    public const string MissingEvidence = "missing_evidence";
    public const string WorkWithoutFinalAnswer = "work_without_final_answer";
    public const string AnswerOutsideBox = "answer_outside_box";
    public const string PendingReview = "pending_review";
    public const string UnknownAnswer = "unknown_answer";
    public const string UnknownHelp = "unknown_help";
    public const string UnknownActivityContext = "unknown_activity_context";
    public const string AgentInspectionRequired = "agent_inspection_required";

    // Groups, marks, scores and reconciliation.
    public const string DanglingGroupMember = "dangling_group_member";
    public const string DuplicateMember = "duplicate_member";
    public const string SharedMarkCardinality = "shared_mark_cardinality";
    public const string DuplicateGroup = "duplicate_group";
    public const string ControlScoreReuse = "control_score_reuse";
    public const string ScoreMismatch = "score_mismatch";
    public const string ScoreBasisMissing = "score_basis_missing";
    public const string ScoreIncomplete = "score_incomplete";
    public const string EstimatedScore = "estimated_score";

    // Identity, lineage, alignment and corrections.
    public const string DuplicateLocalId = "duplicate_local_id";
    public const string DuplicateStableId = "duplicate_stable_id";
    public const string RetiredStableId = "retired_stable_id";
    public const string UnknownStableId = "unknown_stable_id";
    public const string ExpiredReference = "expired_reference";
    public const string StaleLineage = "stale_lineage";
    public const string UnresolvedAlignmentBlocksScope = "unresolved_alignment_blocks_scope";
    public const string InvalidCorrection = "invalid_correction";
    public const string UnverifiedExternalLink = "unverified_external_link";

    // Coverage and change shape.
    public const string IncompleteCoverage = "incomplete_coverage";
    public const string CoverageTotalMismatch = "coverage_total_mismatch";
    public const string CoverageGapMismatch = "coverage_gap_mismatch";
    public const string WholeDocumentReplacement = "whole_document_replacement";
}

/// <summary>Enforcement layer of a catalogue rule.</summary>
public static class ExamRecordRuleLayers
{
    public const string Schema = "schema";
    public const string Provider = "provider";
    public const string Agent = "agent";
}

/// <summary>
/// One immutable entry of the versioned exam record rule catalogue. Changing the meaning of a
/// published rule requires a new catalogue version and digest; an identifier is never reissued.
/// </summary>
public sealed record ExamRecordRuleDefinition(
    string Id,
    string Code,
    string Scope,
    string Layer,
    string Severity,
    string Trigger,
    string EvidenceRequirement,
    string Repair,
    string PositiveFixture,
    string NegativeFixture,
    string ExpectedFinding);

/// <summary>
/// The versioned deterministic rule catalogue for private exam records. The catalogue is a
/// repository artifact: <see cref="ToJson"/> is the canonical published form, and
/// <see cref="Digest"/> is the lower-case SHA-256 of its canonical body
/// (formatVersion, version and ordered rules, without the digest member).
/// </summary>
public static class ExamRecordRuleCatalogue
{
    public const int FormatVersion = 1;
    public const string Version = "2026-12-28";
    public const string IdPrefix = "emenda.exam-record.";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly ExamRecordRuleDefinition[] Definitions = BuildDefinitions()
        .OrderBy(rule => rule.Id, StringComparer.Ordinal)
        .ToArray();

    private static readonly IReadOnlyDictionary<string, ExamRecordRuleDefinition> ById =
        Definitions.ToDictionary(rule => rule.Id, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, ExamRecordRuleDefinition> ByCode =
        Definitions.ToDictionary(rule => rule.Code, StringComparer.Ordinal);

    private static readonly string CanonicalBody = Canonicalize(new CatalogueBody(FormatVersion, Version, Definitions));

    static ExamRecordRuleCatalogue()
    {
        Digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalBody)));
        Json = Canonicalize(new PublishedCatalogue(FormatVersion, Version, Digest, Definitions));
    }

    /// <summary>Lower-case SHA-256 of the canonical catalogue body.</summary>
    public static string Digest { get; }

    /// <summary>Canonical published catalogue JSON, including the digest member.</summary>
    public static string Json { get; }

    /// <summary>All catalogue rules ordered by stable identifier.</summary>
    public static IReadOnlyList<ExamRecordRuleDefinition> All => Definitions;

    /// <summary>Finds a rule by its stable identifier (<c>emenda.exam-record.&lt;code&gt;</c>).</summary>
    public static ExamRecordRuleDefinition? Find(string ruleId) => ById.GetValueOrDefault(ruleId);

    /// <summary>Finds the rule whose finding code is <paramref name="code"/>.</summary>
    public static ExamRecordRuleDefinition Require(string code) =>
        ByCode.TryGetValue(code, out var definition)
            ? definition
            : throw new InvalidOperationException($"Unknown exam record rule code '{code}'.");

    /// <summary>Stable identifier of a finding code.</summary>
    public static string RuleId(string code) => IdPrefix + code;

    private static string Canonicalize<T>(T value) =>
        JsonSerializer.Serialize(value, SerializerOptions);

    private sealed record CatalogueBody(int FormatVersion, string Version, ExamRecordRuleDefinition[] Rules);

    private sealed record PublishedCatalogue(
        int FormatVersion,
        string Version,
        string Digest,
        ExamRecordRuleDefinition[] Rules);

    private static ExamRecordRuleDefinition[] BuildDefinitions()
    {
        static ExamRecordRuleDefinition Rule(
            string code,
            string scope,
            string layer,
            string severity,
            string trigger,
            string evidence,
            string repair,
            string positive,
            string negative,
            string expected) =>
            new(IdPrefix + code, code, scope, layer, severity, trigger, evidence, repair, positive, negative, expected);

        const string Schema = ExamRecordRuleLayers.Schema;
        const string Provider = ExamRecordRuleLayers.Provider;
        const string Agent = ExamRecordRuleLayers.Agent;

        return
        [
            Rule(ExamRecordRuleCodes.ForbiddenIdentityMember, "document", Schema, "error",
                "A fact or nested object carries a banned learner, actor or archive-scope identity key.",
                "None; identity and archive scope are supplied by the service outside the body.",
                "Remove the identity member; the service supplies identity, actor and archive scope.",
                "identity_key_in_fact_rejected", "valid_document_without_identity_keys",
                "error forbidden_identity_member at the offending member pointer"),
            Rule(ExamRecordRuleCodes.NullNotAllowedForField, "document", Schema, "error",
                "An explicit JSON null appears anywhere except top-level guidance.",
                "None; observed absence uses an explicit state value and unknown members are omitted.",
                "Omit an unknown member or use the documented explicit value or observed absence state.",
                "null_final_answer_rejected", "explicit_guidance_null_allowed",
                "error null_not_allowed_for_field at the null member"),
            Rule(ExamRecordRuleCodes.UnknownMemberNotNamespaced, "document", Schema, "error",
                "An authored object carries a member outside its closed shape.",
                "None; only dotted lowercase namespaced keys under extensions are open.",
                "Remove the member or place foreign content under a dotted namespaced extensions key.",
                "top_level_custom_field_rejected", "namespaced_extension_accepted",
                "error unknown_member_not_namespaced at the unknown member"),
            Rule(ExamRecordRuleCodes.CoarseLocatorNotACrop, "evidence.locator", Schema, "error",
                "A coarse_region locator carries regionId, cropDigest or another member, or a verified_crop lacks a verified identity.",
                "A verified crop requires a service-issued regionId and cropDigest matching an authorized extraction region.",
                "Use coarse_region for an approximate page-relative area or a complete verified_crop from a verified extraction region.",
                "coarse_region_with_region_id_rejected", "valid_coarse_region_accepted",
                "error coarse_locator_not_a_crop at the offending locator member"),
            Rule(ExamRecordRuleCodes.CorrectionRequiresSupersedes, "fact", Schema, "error",
                "A fact with origin correction lacks a supersedes object with an RFC 6901 path and justifying evidence.",
                "Non-empty supersedes.evidence naming the archived evidence that justifies the supersession.",
                "Name the exact superseded field with a supersedes path and citing evidence, or record an unverified reading.",
                "correction_without_supersedes_rejected", "correction_with_supersedes_accepted",
                "error correction_requires_supersedes at the correction fact"),
            Rule(ExamRecordRuleCodes.FactEvidenceRequired, "fact", Schema, "error",
                "A fact whose origin is not derivation cites no evidence.",
                "At least one source.evidence id for every origin except deterministic derivation.",
                "Cite the page or region evidence supporting the fact, or omit the unsupported fact.",
                "transcription_without_evidence_rejected", "derivation_with_empty_evidence_accepted",
                "error fact_evidence_required at the fact evidence array"),
            Rule(ExamRecordRuleCodes.UnsupportedFormatVersion, "document.formatVersion", Schema, "error",
                "formatVersion is not 1.",
                "None; an unknown format is never partially interpreted.",
                "Submit a supported document format; never partially interpret or downgrade an unsupported snapshot.",
                "format_version_two_rejected", "format_version_one_accepted",
                "error unsupported_format_version at /formatVersion"),

            Rule(ExamRecordRuleCodes.InvalidImageReference, "response.images", Provider, "error",
                "An image reference carries inline binary, a data URL, a remote URL or a malformed opaque reference.",
                "Opaque service-issued image reference and SHA-256 digest with declared media type.",
                "Replace with an opaque service-issued reference and digest; never inline binary or a remote URL.",
                "image_reference_data_url_rejected", "opaque_image_reference_accepted",
                "error invalid_image_reference at the image reference"),
            Rule(ExamRecordRuleCodes.InvalidEvidence, "source.evidence", Provider, "error",
                "An evidence descriptor is malformed, repeats an id or carries an invalid locator.",
                "Descriptor needs a unique id, authorized pageId, sourceVersion, SHA-256 sourceDigest and valid locator.",
                "Cite an authorized page with a complete valid descriptor and unique id.",
                "evidence_missing_source_digest_rejected", "complete_evidence_descriptor_accepted",
                "error invalid_evidence at the evidence descriptor"),
            Rule(ExamRecordRuleCodes.DanglingEvidenceReference, "fact.evidence", Provider, "error",
                "A reference names an evidence id absent from source.evidence.",
                "Every fact, supersedes, lineage, alignment, link and image evidence reference resolves to source.evidence.",
                "Cite an existing evidence descriptor or add the missing descriptor with its page evidence.",
                "dangling_evidence_reference_rejected", "resolved_evidence_reference_accepted",
                "error dangling_evidence_reference at the evidence reference"),
            Rule(ExamRecordRuleCodes.StaleEvidence, "source.evidence", Provider, "error",
                "A descriptor sourceDigest or sourceVersion differs from its declared page or the authorized evidence baseline.",
                "Descriptor must match the authorized page digest and source version.",
                "Reload the authorized page baseline and resubmit evidence matching the current page digest and version.",
                "stale_evidence_digest_rejected", "fresh_evidence_matches_page_accepted",
                "error stale_evidence at the stale evidence field"),
            Rule(ExamRecordRuleCodes.StaleAnnotation, "source.evidence.locator", Provider, "error",
                "A verified_crop regionId or cropDigest does not match the authorized extraction region.",
                "Authorized extraction region identity and current crop digest.",
                "Re-read the authorized page and annotation source and resubmit the current verified crop.",
                "stale_annotation_crop_digest_rejected", "current_annotation_crop_accepted",
                "error stale_annotation at the verified crop digest"),
            Rule(ExamRecordRuleCodes.ForeignReference, "references", Provider, "error",
                "A reference names a page, paper or target outside this authorized paper and learner scope (cross-paper reference).",
                "Page must be declared and authorized for this paper; a link target must exist in the authorized scope.",
                "Use evidence and links from this paper's authorized scope only; never reference another paper or learner.",
                "cross_paper_evidence_page_rejected", "same_paper_evidence_page_accepted",
                "error foreign_reference at the cross-paper reference"),
            Rule(ExamRecordRuleCodes.InvalidRange, "evidence.region and score values", Provider, "error",
                "A region lies outside 0..1 or exceeds the page rectangle, or a numeric score or count lies outside its valid bounds.",
                "Normalized region coordinates and bounded numeric values.",
                "Correct the coordinates or values; keep deductions explicit and maximum at least the awarded value.",
                "region_outside_page_bounds_rejected", "valid_region_and_score_ranges_accepted",
                "error invalid_range at the out-of-range field"),
            Rule(ExamRecordRuleCodes.InvalidAlignment, "container.unresolvedAlignment", Provider, "error",
                "An unresolved alignment lists a candidate that is not a container in this snapshot.",
                "Candidate references must name existing competing containers.",
                "List only existing competing container references or omit candidates when none exist.",
                "dangling_alignment_candidate_rejected", "existing_alignment_candidates_accepted",
                "error invalid_alignment at the alignment candidates"),
            Rule(ExamRecordRuleCodes.FalseConfirmation, "fact.origin and actor", Provider, "error",
                "Fabricated authority: human_confirmation is authored by an agent, service or learner, or a correction by an agent or learner.",
                "Human confirmation requires an authorized teacher actor; corrections require authorized teacher or service authority.",
                "Use the trusted human path with an authorized teacher actor; an agent cannot promote its own reading.",
                "agent_human_confirmation_rejected", "teacher_human_confirmation_accepted",
                "error false_confirmation at the recordedBy actor"),
            Rule(ExamRecordRuleCodes.FalseCertainty, "response and fact.status", Provider, "error",
                "A blank, unreadable, pending or uncertain reading is marked verified, or a verified non-derivation fact cites no evidence.",
                "Verified readings need supporting evidence and a consistent uncertainty and response state.",
                "Record the reading as unverified or pending, or add the evidence and authoritative resolution that supports verification.",
                "verified_answer_while_ambiguous_rejected", "verified_answer_with_clear_uncertainty_accepted",
                "error false_certainty at the verified fact"),
            Rule(ExamRecordRuleCodes.UncertainMark, "mark, sharedMark and scoreGroup", Provider, "warning",
                "A mark or score rests on an unverified or pending fact or an uncertain response reading.",
                "A verified crop or authoritative record supporting the mark.",
                "Add a verified crop or authoritative record; keep the mark unverified otherwise.",
                "unverified_mark_value_warned", "verified_mark_value_accepted",
                "warning uncertain_mark at the uncertain mark"),
            Rule(ExamRecordRuleCodes.MissingRegionWithoutMissingEvidence, "responsePosition", Provider, "error",
                "response.state is missing_answer_region without a missingEvidence entry for missing_region or missing_page.",
                "A missingEvidence fact with provenance for the missing answer region.",
                "Record the missingEvidence entry with provenance, or record blank_answer_line when the line is present and blank.",
                "missing_region_without_missing_evidence_rejected", "missing_region_with_missing_evidence_accepted",
                "error missing_region_without_missing_evidence at the response missingEvidence"),
            Rule(ExamRecordRuleCodes.ResponseStateConflict, "responsePosition", Provider, "error",
                "A recorded state contradicts captured response text: blank, missing, unreadable or no_final_answer states carry excluded text.",
                "Content facts must be consistent with the observed response state.",
                "Keep the observed state and move inconsistent text into an unverified reading or observation with evidence.",
                "blank_answer_line_with_text_rejected", "blank_answer_line_with_full_credit_accepted",
                "error response_state_conflict at the conflicting response member"),
            Rule(ExamRecordRuleCodes.MissingEvidence, "responsePosition", Provider, "warning",
                "A response records missing answer evidence, an unreadable reading or missingEvidence facts.",
                "missingEvidence facts with provenance and visible coverage gaps.",
                "Keep the gap visible in coverage and capture the evidence when it becomes available.",
                "missing_region_gap_visible_warned", "blank_answer_line_with_full_credit_no_gap",
                "warning missing_evidence at the response state or missingEvidence"),
            Rule(ExamRecordRuleCodes.WorkWithoutFinalAnswer, "responsePosition", Provider, "warning",
                "response.state is no_final_answer with recorded process work.",
                "Evidence for the process work and the absence of a final response.",
                "Keep process and final answer separate; assess partial credit only on verified evidence.",
                "work_without_final_answer_warned", "answered_with_final_answer_accepted",
                "warning work_without_final_answer at the response state"),
            Rule(ExamRecordRuleCodes.AnswerOutsideBox, "responsePosition", Provider, "warning",
                "response.state is answer_outside_box.",
                "Evidence of the answer written outside its answer box.",
                "Preserve the outside-box state and evidence; never rewrite it as an in-box answered state.",
                "answer_outside_box_warned", "answered_in_box_accepted",
                "warning answer_outside_box at the response state"),
            Rule(ExamRecordRuleCodes.PendingReview, "fact and unresolvedAlignment", Provider, "warning",
                "A pending fact, pending response, competing reading or unresolved alignment leaves a judgment pending.",
                "Resolved verified evidence or an authorized decision naming the exact scope.",
                "Resolve with verified evidence or an authorized correction naming the scope; keep the gap visible until then.",
                "pending_reading_warned", "resolved_reading_accepted",
                "warning pending_review at the pending fact or alignment"),
            Rule(ExamRecordRuleCodes.UnknownAnswer, "responsePosition", Provider, "info",
                "response.state is answered while finalAnswer is omitted.",
                "None; omission leaves the answer unknown and is never inferred.",
                "Keep the final answer unknown or transcribe it with evidence; never infer it from work or a mark count.",
                "answered_without_final_answer_unknown", "answered_with_final_answer_known",
                "info unknown_answer at the response finalAnswer omission"),
            Rule(ExamRecordRuleCodes.UnknownHelp, "source.recordContext", Provider, "info",
                "help or attemptCount is omitted and remains unknown.",
                "Authoritative record evidence to establish the value.",
                "Leave unknown or cite authoritative evidence; never default help to none or attemptCount to 1.",
                "omitted_help_remains_unknown", "explicit_help_and_attempt_count_accepted",
                "info unknown_help at the omitted help or attemptCount"),
            Rule(ExamRecordRuleCodes.UnknownActivityContext, "source.recordContext and source.times", Provider, "info",
                "independence, performanceTime or a timing member is omitted and remains unknown.",
                "Authoritative sitting record or paper evidence establishing the value.",
                "Leave unknown or cite authoritative evidence; never infer independence or timing.",
                "omitted_independence_remains_unknown", "known_activity_context_accepted",
                "info unknown_activity_context at the omitted context member"),
            Rule(ExamRecordRuleCodes.AgentInspectionRequired, "declaredInventory", Agent, "info",
                "A declared response position has no captured response members; an agent must inspect the paper to record its observed state.",
                "Archived page and answer-area inspection recorded with evidence.",
                "Inspect the declared page or answer area and record the observed state with evidence.",
                "declared_uncaptured_position_requires_inspection", "captured_position_needs_no_inspection",
                "info agent_inspection_required at the uncaptured declared position"),
            Rule(ExamRecordRuleCodes.DanglingGroupMember, "sharedMark.appliesTo and scoreGroup.members", Provider, "error",
                "A group member or shared-mark appliesTo reference does not name a response position or shared mark of the owning question.",
                "Members must resolve inside the owning question.",
                "Remove the dangling member or reference a position or shared mark of the owning question.",
                "dangling_score_group_member_rejected", "resolvable_group_members_accepted",
                "error dangling_group_member at the dangling member reference"),
            Rule(ExamRecordRuleCodes.DuplicateMember, "sharedMark.appliesTo and scoreGroup.members", Provider, "error",
                "The same member appears twice in one score group or shared mark.",
                "Unique member list.",
                "List each member once.",
                "duplicate_score_group_member_rejected", "distinct_group_members_accepted",
                "error duplicate_member at the repeated member"),
            Rule(ExamRecordRuleCodes.SharedMarkCardinality, "sharedMark", Provider, "warning",
                "A shared mark applies to a single response position and is a degenerate non-shared form.",
                "Two or more response positions sharing one recorded mark.",
                "Record a shared mark over two or more positions or use an ordinary position mark.",
                "single_member_shared_mark_warned", "shared_mark_across_two_blanks_accepted",
                "warning shared_mark_cardinality at the single-member shared mark"),
            Rule(ExamRecordRuleCodes.DuplicateGroup, "scoreGroups", Provider, "error",
                "A response position is scored by more than one score group of the same basis, including shared-mark membership.",
                "Disjoint scoring membership per basis.",
                "Merge duplicate groups or remove the repeated member; a shared mark is counted once.",
                "repeated_scoring_within_same_basis_rejected", "shared_mark_across_two_blanks_counted_once",
                "error duplicate_group at the repeated scoring group"),
            Rule(ExamRecordRuleCodes.ControlScoreReuse, "scoreGroups", Provider, "error",
                "A recorded control total is reused as the value or membership of another score group instead of reconciling only the residual.",
                "The recorded control total, direct member marks and residual members.",
                "Keep the recorded control total once and derive only the unscored residual; never add the control again or claim independent corroboration.",
                "control_total_reused_in_reconstructed_group_rejected", "control_total_with_direct_and_one_residual_group_accepted",
                "error control_score_reuse at the reused control total"),
            Rule(ExamRecordRuleCodes.DuplicateLocalId, "question local references", Provider, "error",
                "A local ref or id is used twice within one question's containers, marks, groups or observations.",
                "Document-local references unique within the owning scope.",
                "Re-key the duplicate local reference; local references are not identity.",
                "duplicate_position_ref_rejected", "unique_local_references_accepted",
                "error duplicate_local_id at the repeated local reference"),
            Rule(ExamRecordRuleCodes.DuplicateStableId, "stableId", Provider, "error",
                "The same stableId appears on two containers in one snapshot.",
                "Distinct service-issued stable identities across the five container kinds.",
                "Keep distinct existing identities only; never reissue an identity.",
                "duplicate_stable_id_rejected", "distinct_stable_ids_accepted",
                "error duplicate_stable_id at the repeated stableId"),
            Rule(ExamRecordRuleCodes.RetiredStableId, "stableId", Provider, "error",
                "A stableId names a retired predecessor and is reissued for another container, or a change addresses a retired identifier.",
                "Current replacement container.",
                "Use the current replacement container; a retired stableId is never reissued.",
                "reissued_predecessor_stable_id_rejected", "new_stable_id_with_lineage_accepted",
                "error retired_stable_id at the retired identifier"),
            Rule(ExamRecordRuleCodes.UnknownStableId, "change.stableId", Provider, "error",
                "A proposed change supplies a stableId that does not name an existing container of the base revision.",
                "Read-base container identity.",
                "Read the base revision and omit stableId for new containers.",
                "unknown_stable_id_in_change_rejected", "existing_base_stable_id_in_change_accepted",
                "error unknown_stable_id at the supplied stableId"),
            Rule(ExamRecordRuleCodes.ExpiredReference, "change.references", Provider, "error",
                "A proposed change uses a local reference known to be expired from an earlier base or submission.",
                "Current revision references or stable identifiers.",
                "Re-read the current revision and use its current references or stable identifiers.",
                "expired_reference_in_change_rejected", "current_reference_in_change_accepted",
                "error expired_reference at the expired reference"),
            Rule(ExamRecordRuleCodes.StaleLineage, "container.lineage", Provider, "error",
                "A split or merge lacks fresh verified-crop boundary evidence, has an invalid predecessor count or missing base predecessor, applies lineage to an existing container, or inherits marks without fresh evidence.",
                "Fresh verified_crop evidence for the new boundaries and predecessor identities current in the base revision.",
                "Read the prior revision and submit verified boundaries with fresh evidence; never inherit marks or membership.",
                "split_with_reused_evidence_rejected", "verified_split_with_fresh_crops_accepted",
                "error stale_lineage at the lineage container"),
            Rule(ExamRecordRuleCodes.UnresolvedAlignmentBlocksScope, "unresolvedAlignment scope", Provider, "error",
                "A change adds or changes marks, scores, scoring membership, verified status, split or merge on a scope carrying unresolvedAlignment, or removes an alignment without new evidence or an authorized correction.",
                "New archived evidence leaving one candidate or an authorized correction naming the exact scope.",
                "Resolve the alignment with new evidence or an authorized correction; only unverified readings, evidence, observations and notes may be added.",
                "mark_change_on_unresolved_scope_blocked", "unverified_observation_on_unresolved_scope_allowed",
                "error unresolved_alignment_blocks_scope at the blocked change"),
            Rule(ExamRecordRuleCodes.InvalidCorrection, "correction fact", Provider, "error",
                "A correction's supersedes path does not name a field in the preceding snapshot, previousValue disagrees, or justifying evidence is missing.",
                "Exact field path in the preceding snapshot and non-empty justifying evidence.",
                "Name the exact superseded field in the preceding snapshot with justifying evidence and the correct previousValue.",
                "correction_path_missing_in_base_rejected", "correction_path_resolves_in_base_accepted",
                "error invalid_correction at the supersedes fact"),
            Rule(ExamRecordRuleCodes.UnverifiedExternalLink, "container.externalLinks", Provider, "warning",
                "An external link entry is not verified and therefore is not an association.",
                "Service-authored verified link to an existing authorized target.",
                "Verify the link through the trusted service path or treat the entry as a non-association.",
                "unverified_external_link_warned_as_non_association", "verified_service_external_link_accepted",
                "warning unverified_external_link at the link fact"),
            Rule(ExamRecordRuleCodes.IncompleteCoverage, "coverage", Provider, "warning",
                "The computed declared-inventory coverage has uncovered containers or gaps.",
                "Coverage gaps recorded for the declared inventory.",
                "Continue an incremental capture; leave gaps visible and never drop facts for a limit.",
                "partial_declared_inventory_incomplete_coverage_warned", "complete_declared_inventory_accepted",
                "warning incomplete_coverage at the affected coverage slice"),
            Rule(ExamRecordRuleCodes.CoverageTotalMismatch, "coverage", Provider, "error",
                "A declared coverage total differs from the current declared containers or exceeds them.",
                "Totals equal the current declared containers only.",
                "Recompute totals from current containers only; never count a retired predecessor.",
                "coverage_total_exceeds_declared_containers_rejected", "coverage_totals_equal_declared_containers_accepted",
                "error coverage_total_mismatch at the mismatched coverage total"),
            Rule(ExamRecordRuleCodes.CoverageGapMismatch, "coverage", Provider, "warning",
                "Declared covered counts and gaps do not match the computed declared-inventory coverage.",
                "Computed coverage over declared containers.",
                "Recompute the coverage summary from the current containers and their observed gaps.",
                "coverage_gap_summary_mismatch_warned", "coverage_gap_summary_consistent_accepted",
                "warning coverage_gap_mismatch at the mismatched coverage slice"),
            Rule(ExamRecordRuleCodes.ScoreMismatch, "scoreGroup", Provider, "warning",
                "A score group's declared earned or maximum differs from the sum of its member values or from the residual control total.",
                "Member marks, shared mark counted once and recorded control total.",
                "Keep the discrepancy visible; reconcile members or record a verified correction instead of rewriting the score.",
                "reconstructed_group_declared_value_mismatch_warned", "reconstructed_group_matches_member_sum_accepted",
                "warning score_mismatch at the score group"),
            Rule(ExamRecordRuleCodes.ScoreBasisMissing, "scoreGroup", Provider, "warning",
                "A score group carries earned or maximum without a recorded, direct, reconstructed or estimated basis.",
                "Explicit score basis fact.",
                "Record the score basis; never default an unknown basis to recorded.",
                "score_group_without_basis_warned", "score_group_with_basis_accepted",
                "warning score_basis_missing at the score group"),
            Rule(ExamRecordRuleCodes.ScoreIncomplete, "scoreGroup", Provider, "warning",
                "An explicit score group omits earned or maximum, leaving the value unknown.",
                "Both earned and maximum, or an explicit gap.",
                "Leave unknown values explicit and visible; never assign zero.",
                "score_group_without_earned_warned", "score_group_with_earned_and_maximum_accepted",
                "warning score_incomplete at the score group"),
            Rule(ExamRecordRuleCodes.EstimatedScore, "mark, sharedMark and scoreGroup", Provider, "info",
                "A score is recorded with estimated basis.",
                "Estimate provenance kept separate from recorded and direct scores.",
                "Keep estimated values separate from recorded and direct scores; never present an estimate as recorded.",
                "estimated_score_kept_separate_info", "recorded_score_no_estimate_info",
                "info estimated_score at the estimated score"),
            Rule(ExamRecordRuleCodes.WholeDocumentReplacement, "proposed change", Provider, "error",
                "A proposed change carries full-document members instead of scoped additions and explicit corrections.",
                "Scoped delta with recordContext, evidence and questions only.",
                "Submit only changed fields with supersedes paths; never replace the whole document.",
                "full_document_change_rejected", "scoped_delta_change_accepted",
                "error whole_document_replacement at the change root"),
        ];
    }
}
