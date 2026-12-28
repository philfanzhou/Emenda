using System.Text.Json.Nodes;
using Emenda.Host.Services.Records;

namespace Emenda.Service.Tests;

/// <summary>
/// Synthetic formatVersion 1 exam record documents, scoped changes and validation contexts for the
/// deterministic check tests. Every identifier, answer, digest and timestamp is synthetic; no real
/// student material, names or identifiers are present.
/// </summary>
internal static class ExamRecordFixtures
{
    internal const string PageId = "11111111-1111-4111-8111-111111111111";
    internal const string PageId2 = "22222222-2222-4222-8222-222222222222";
    internal const string RegionId = "33333333-3333-4333-8333-333333333333";
    internal const string EvidenceId = "ev-1";
    internal const string FreshEvidenceId = "ev-crop-new";
    internal const string PageVersion = "page-v1";
    internal static readonly string DigestA = new string('a', 64);
    internal static readonly string DigestB = new string('b', 64);

    internal sealed class Fixture
    {
        internal JsonObject? Baseline { get; init; }
        internal JsonObject? Document { get; init; }
        internal JsonObject? Change { get; init; }
        internal ExamRecordValidationContext Context { get; init; } = ExamRecordValidationContext.Empty;

        internal static Fixture Snapshot(JsonObject document, JsonObject? baseline = null, ExamRecordValidationContext? context = null) =>
            new() { Document = document, Baseline = baseline, Context = context ?? ExamRecordValidationContext.Empty };

        internal static Fixture Delta(JsonObject baseline, JsonObject change, ExamRecordValidationContext? context = null) =>
            new() { Baseline = baseline, Change = change, Context = context ?? ExamRecordValidationContext.Empty };
    }

    internal static Fixture Build(string fixtureName) => fixtureName switch
    {
        // Forbidden identity member.
        "identity_key_in_fact_rejected" => Fixture.Snapshot(WithStateFactField(state => state["actorId"] = "actor-1")),
        "valid_document_without_identity_keys" => Fixture.Snapshot(Clean()),

        // Null not allowed.
        "null_final_answer_rejected" => Fixture.Snapshot(WithResponseMember("finalAnswer", null)),
        "explicit_guidance_null_allowed" => Fixture.Snapshot(WithTopLevel("guidance", null)),

        // Unknown members.
        "top_level_custom_field_rejected" => Fixture.Snapshot(WithTopLevel("customField", "custom-value")),
        "namespaced_extension_accepted" => Fixture.Snapshot(WithTopLevel("extensions", new JsonObject { ["emenda.extra"] = "opaque" })),

        // Coarse locator cannot masquerade as a crop.
        "coarse_region_with_region_id_rejected" => Fixture.Snapshot(WithCoarseEvidenceWithRegionId()),
        "valid_coarse_region_accepted" => Fixture.Snapshot(WithCoarseEvidence()),

        // Correction requires supersedes.
        "correction_without_supersedes_rejected" => Fixture.Snapshot(WithStatementFact(TextFact("Unsupported correction", "correction"))),
        "correction_with_supersedes_accepted" => CorrectionAccepted(),

        // Fact evidence required.
        "transcription_without_evidence_rejected" => Fixture.Snapshot(WithStatementFact(TextFact("No evidence", "transcription", "unverified", Array.Empty<string>()))),
        "derivation_with_empty_evidence_accepted" => Fixture.Snapshot(WithObservationDerivation()),

        // Unsupported format version.
        "format_version_two_rejected" => Fixture.Snapshot(WithTopLevel("formatVersion", 2)),
        "format_version_one_accepted" => Fixture.Snapshot(Clean()),

        // Invalid image reference.
        "image_reference_data_url_rejected" => Fixture.Snapshot(WithImage("data:image/png;base64,AAAA", DigestA, "image/png", null)),
        "opaque_image_reference_accepted" => Fixture.Snapshot(WithImage("img-001", DigestA, "image/png", EvidenceId)),

        // Invalid evidence descriptor.
        "evidence_missing_source_digest_rejected" => Fixture.Snapshot(WithMissingSourceDigest()),
        "complete_evidence_descriptor_accepted" => Fixture.Snapshot(Clean()),

        // Dangling evidence reference.
        "dangling_evidence_reference_rejected" => Fixture.Snapshot(WithStatementFact(TextFact("Dangling", evidence: new[] { "ev-missing" }))),
        "resolved_evidence_reference_accepted" => Fixture.Snapshot(Clean()),

        // Stale evidence.
        "stale_evidence_digest_rejected" => Fixture.Snapshot(WithEvidenceSourceDigest(DigestB)),
        "fresh_evidence_matches_page_accepted" => Fixture.Snapshot(Clean()),

        // Stale annotation.
        "stale_annotation_crop_digest_rejected" => Fixture.Snapshot(WithVerifiedCropEvidence(), context: AuthorizedRegionContext(DigestA)),
        "current_annotation_crop_accepted" => Fixture.Snapshot(WithVerifiedCropEvidence(), context: AuthorizedRegionContext(DigestB)),

        // Foreign reference.
        "cross_paper_evidence_page_rejected" => Fixture.Snapshot(CrossPaperEvidenceDocument(), context: AuthorizedPagesContext()),
        "same_paper_evidence_page_accepted" => Fixture.Snapshot(Clean(), context: AuthorizedPagesContext()),

        // Invalid range.
        "region_outside_page_bounds_rejected" => Fixture.Snapshot(WithCoarseEvidence(x: 0.9m, y: 0.1m, width: 0.3m, height: 0.2m)),
        "valid_region_and_score_ranges_accepted" => Fixture.Snapshot(WithCoarseEvidence()),
        "recorded_negative_deduction_accepted" => Fixture.Snapshot(RecordedDeductionDocument()),
        "negative_deduction_with_positive_maximum_rejected" => Fixture.Snapshot(NegativeDeductionWithPositiveMaximumDocument()),
        "score_above_zero_maximum_rejected" => Fixture.Snapshot(ScoreAboveMaximumDocument(1, 0)),
        "score_above_positive_maximum_rejected" => Fixture.Snapshot(ScoreAboveMaximumDocument(6, 5)),

        // Invalid alignment.
        "dangling_alignment_candidate_rejected" => Fixture.Snapshot(WithAlignment("competing_boundaries", new[] { "q1.r1", "q-missing" })),
        "existing_alignment_candidates_accepted" => Fixture.Snapshot(WithAlignment("competing_boundaries", new[] { "q1.r1", "sid-q1" })),

        // False confirmation authority.
        "agent_human_confirmation_rejected" => Fixture.Snapshot(WithRecordContextFact("confirmationScope", TextFact("selected_facts", "human_confirmation", "verified", null, "agent"))),
        "teacher_human_confirmation_accepted" => Fixture.Snapshot(WithRecordContextFact("confirmationScope", TextFact("selected_facts", "human_confirmation", "verified", null, "teacher"))),

        // False certainty.
        "verified_answer_while_ambiguous_rejected" => Fixture.Snapshot(WithResponseMember("uncertainty", TextFact("ambiguous"))),
        "verified_answer_with_clear_uncertainty_accepted" => Fixture.Snapshot(WithResponseMember("uncertainty", TextFact("none"))),

        // Uncertain mark.
        "unverified_mark_value_warned" => Fixture.Snapshot(WithPositionMark(Mark("m1", 2, 5, status: "unverified"))),
        "verified_mark_value_accepted" => Fixture.Snapshot(Clean()),

        // Missing answer region.
        "missing_region_without_missing_evidence_rejected" => Fixture.Snapshot(WithResponse(new JsonObject { ["state"] = TextFact("missing_answer_region") })),
        "missing_region_with_missing_evidence_accepted" => Fixture.Snapshot(MissingRegionDocument()),

        // Response state conflict.
        "blank_answer_line_with_text_rejected" => Fixture.Snapshot(WithResponseState("blank_answer_line")),
        "blank_answer_line_with_full_credit_accepted" => Fixture.Snapshot(BlankLineFullCreditDocument()),

        // Missing evidence warning.
        "missing_region_gap_visible_warned" => Fixture.Snapshot(MissingRegionDocument()),
        "blank_answer_line_with_full_credit_no_gap" => Fixture.Snapshot(BlankLineFullCreditDocument()),

        // Work without final answer.
        "work_without_final_answer_warned" => Fixture.Snapshot(WorkWithoutFinalAnswerDocument()),
        "answered_with_final_answer_accepted" => Fixture.Snapshot(Clean()),

        // Answer outside box.
        "answer_outside_box_warned" => Fixture.Snapshot(WithResponseState("answer_outside_box")),
        "answered_in_box_accepted" => Fixture.Snapshot(Clean()),

        // Pending review.
        "pending_reading_warned" => Fixture.Snapshot(WithRecordContextFact("reviewOrigin", TextFact("teacher", "transcription", "pending"))),
        "resolved_reading_accepted" => Fixture.Snapshot(Clean()),

        // Unknown answer.
        "answered_without_final_answer_unknown" => Fixture.Snapshot(WithFinalAnswerRemoved()),
        "answered_with_final_answer_known" => Fixture.Snapshot(Clean()),

        // Unknown help.
        "omitted_help_remains_unknown" => Fixture.Snapshot(WithRecordContextMemberRemoved("help")),
        "explicit_help_and_attempt_count_accepted" => Fixture.Snapshot(Clean()),

        // Unknown activity context.
        "omitted_independence_remains_unknown" => Fixture.Snapshot(WithRecordContextMemberRemoved("independence")),
        "known_activity_context_accepted" => Fixture.Snapshot(Clean()),
        "absent_record_context_remains_unknown" => Fixture.Snapshot(MissingRecordContextDocument()),

        // Agent inspection required.
        "declared_uncaptured_position_requires_inspection" => Fixture.Snapshot(UncapturedDocument()),
        "captured_position_needs_no_inspection" => Fixture.Snapshot(Clean()),

        // Dangling group member.
        "dangling_score_group_member_rejected" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1", "missing-pos" }, 2, 5, "recorded"))),
        "resolvable_group_members_accepted" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, 2, 5, "recorded"))),

        // Duplicate member.
        "duplicate_score_group_member_rejected" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1", "q1.r1" }, 2, 5, "recorded"))),
        "distinct_group_members_accepted" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, 2, 5, "recorded"))),

        // Shared mark cardinality.
        "single_member_shared_mark_warned" => Fixture.Snapshot(WithSharedMarks(SharedMark("sm1", new[] { "q1.r1" }, 2, 5, "direct"))),
        "shared_mark_across_two_blanks_accepted" => Fixture.Snapshot(TwoBlanksSharedMarkDocument(includeGroup: false)),

        // Duplicate group (repeated scoring in the same basis).
        "repeated_scoring_within_same_basis_rejected" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, 2, 5, "direct"), Group("g2", new[] { "q1.r1" }, 2, 5, "direct"))),
        "shared_mark_across_two_blanks_counted_once" => Fixture.Snapshot(TwoBlanksSharedMarkDocument(includeGroup: true)),

        // Control score reuse and residual derivation.
        "control_total_reused_in_reconstructed_group_rejected" => Fixture.Snapshot(WithScoreGroups(Group("g-control", new[] { "q1.r1" }, 2, 5, "recorded"), Group("g-recon", new[] { "q1.r1" }, 2, 5, "reconstructed"))),
        "control_total_with_direct_and_one_residual_group_accepted" => Fixture.Snapshot(AcceptanceResidualDocument()),

        // Score mismatch.
        "reconstructed_group_declared_value_mismatch_warned" => Fixture.Snapshot(WithScoreGroups(Group("g-rec", new[] { "q1.r1" }, 3, 5, "reconstructed"))),
        "reconstructed_group_matches_member_sum_accepted" => Fixture.Snapshot(WithScoreGroups(Group("g-rec", new[] { "q1.r1" }, 2, 5, "reconstructed"))),

        // Score basis.
        "score_group_without_basis_warned" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, 2, 5, basis: null))),
        "score_group_with_basis_accepted" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, 2, 5, "recorded"))),

        // Score incomplete.
        "score_group_without_earned_warned" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, null, 5, "recorded"))),
        "score_group_with_earned_and_maximum_accepted" => Fixture.Snapshot(WithScoreGroups(Group("g1", new[] { "q1.r1" }, 2, 5, "recorded"))),

        // Estimated score.
        "estimated_score_kept_separate_info" => Fixture.Snapshot(WithScoreGroups(Group("g-est", new[] { "q1.r1" }, 2, 5, "estimated"))),
        "recorded_score_no_estimate_info" => Fixture.Snapshot(Clean()),
        "estimated_only_question_stays_unofficial" => Fixture.Snapshot(ImplicitEstimatedOnlyDocument()),
        "mixed_basis_question_keeps_bases_separate" => Fixture.Snapshot(ImplicitMixedBasisDocument()),
        "unknown_basis_question_stays_unofficial" => Fixture.Snapshot(ImplicitUnknownBasisDocument()),

        // Duplicate local id.
        "duplicate_position_ref_rejected" => Fixture.Snapshot(DuplicatePositionRefDocument()),
        "unique_local_references_accepted" => Fixture.Snapshot(Clean()),

        // Duplicate stable id.
        "duplicate_stable_id_rejected" => Fixture.Snapshot(DuplicateStableIdDocument()),
        "distinct_stable_ids_accepted" => Fixture.Snapshot(Clean()),

        // Retired stable id.
        "reissued_predecessor_stable_id_rejected" => Fixture.Delta(RetiredBaseline(), new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject { ["ref"] = "q1", ["stableId"] = "sid-old" }),
        }),
        "new_stable_id_with_lineage_accepted" => Fixture.Snapshot(FreshSplitDocument(withNewStableId: true), Clean()),

        // Unknown stable id in change.
        "unknown_stable_id_in_change_rejected" => Fixture.Delta(Clean(), ScopedQuestionDelta("sid-invented")),
        "existing_base_stable_id_in_change_accepted" => Fixture.Delta(Clean(), ScopedQuestionDelta("sid-q1")),

        // Expired reference in change.
        "expired_reference_in_change_rejected" => Fixture.Delta(Clean(), PositionDeltaChange(), ContextWithExpired("q1.r1")),
        "current_reference_in_change_accepted" => Fixture.Delta(Clean(), PositionDeltaChange(), ContextWithExpired("q1.r0")),

        // Lineage freshness.
        "split_with_reused_evidence_rejected" => Fixture.Snapshot(ReusedEvidenceSplitDocument(), Clean()),
        "verified_split_with_fresh_crops_accepted" => Fixture.Snapshot(FreshSplitDocument(withNewStableId: false), Clean()),

        // Unresolved alignment blocks scope changes.
        "mark_change_on_unresolved_scope_blocked" => Fixture.Delta(UnresolvedBaseline(), BlockedMarkChange()),
        "unverified_observation_on_unresolved_scope_allowed" => Fixture.Delta(UnresolvedBaseline(), AllowedObservationChange()),

        // Correction path and previous value.
        "correction_path_missing_in_base_rejected" => CorrectionPathMissing(),
        "correction_path_resolves_in_base_accepted" => CorrectionAccepted(),

        // External links.
        "unverified_external_link_warned_as_non_association" => Fixture.Snapshot(WithExternalLink("unverified")),
        "verified_service_external_link_accepted" => Fixture.Snapshot(WithExternalLink("verified"), context: new ExamRecordValidationContext
        {
            AuthorizedExternalTargets = new HashSet<string>(StringComparer.Ordinal) { "candidate:candidate-1" },
        }),

        // Coverage completeness.
        "partial_declared_inventory_incomplete_coverage_warned" => Fixture.Snapshot(UncapturedDocument()),
        "complete_declared_inventory_accepted" => Fixture.Snapshot(Clean()),
        "question_level_alignment_makes_descendants_pending_review" => Fixture.Snapshot(QuestionAlignmentDocument()),
        "subpart_level_alignment_makes_descendants_pending_review" => Fixture.Snapshot(SubpartAlignmentDocument()),

        // Coverage totals.
        "coverage_total_exceeds_declared_containers_rejected" => Fixture.Snapshot(WithCoverageSlice("pages", Slice(2, 1))),
        "coverage_totals_equal_declared_containers_accepted" => Fixture.Snapshot(Clean()),

        // Coverage gap summary.
        "coverage_gap_summary_mismatch_warned" => Fixture.Snapshot(WithCoverageSlice("answerAreas", Slice(1, 0))),
        "coverage_gap_summary_consistent_accepted" => Fixture.Snapshot(Clean()),

        // Whole document replacement.
        "full_document_change_rejected" => Fixture.Delta(Clean(), Clean()),
        "scoped_delta_change_accepted" => Fixture.Delta(Clean(), ScopedQuestionDelta("sid-q1")),

        _ => throw new ArgumentOutOfRangeException(nameof(fixtureName), fixtureName, "No synthetic fixture is registered for this catalogue fixture name."),
    };

    internal static JsonObject Clean()
    {
        return new JsonObject
        {
            ["formatVersion"] = 1,
            ["rules"] = new JsonObject
            {
                ["version"] = ExamRecordRuleCatalogue.Version,
                ["digest"] = ExamRecordRuleCatalogue.Digest,
            },
            ["source"] = new JsonObject
            {
                ["recordContext"] = new JsonObject
                {
                    ["stage"] = TextFact("formal_exam", "original_evidence"),
                    ["independence"] = TextFact("independent", "original_evidence"),
                    ["help"] = TextFact("none", "original_evidence"),
                    ["attemptCount"] = NumberFact(1, "original_evidence"),
                    ["performanceTime"] = PerformanceTimeFact(1800, "exact"),
                    ["scoreStatus"] = TextFact("recorded", "original_evidence"),
                },
                ["times"] = new JsonObject { ["examDate"] = "2026-05-12" },
                ["evidence"] = new JsonArray(PageEvidence()),
            },
            ["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(1, 1), Slice(1, 1)),
            ["pages"] = new JsonArray(Page()),
            ["questions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "q1",
                ["stableId"] = "sid-q1",
                ["paperSection"] = TextFact("Section A", "transcription"),
                ["responsePositions"] = new JsonArray(Position()),
            }),
        };
    }

    internal static JsonObject AcceptanceResidualDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var positions = new JsonArray();
        for (var index = 1; index <= 6; index++)
            positions.Add(Position($"p{index}", $"sid-p{index}", withMark: false));
        question["responsePositions"] = positions;
        question["sharedMarks"] = new JsonArray(SharedMark("sm1", new[] { "p1", "p2", "p3", "p4", "p5" }, 1, 5, "direct"));
        question["scoreGroups"] = new JsonArray(Group("g-control", new[] { "p1", "p2", "p3", "p4", "p5", "p6" }, 9, 13, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(6, 6), Slice(6, 6));
        return document;
    }

    internal static JsonObject UnresolvedBaseline()
    {
        var document = Clean();
        var source = document["source"]!.AsObject();
        source["evidence"]!.AsArray().Add(CoarseEvidence("ev-coarse-1"));
        var position = PositionOf(document);
        position["ref"] = "q1.r2";
        position["stableId"] = "sid-q1-r2";
        position["unresolvedAlignment"] = new JsonObject
        {
            ["reason"] = "competing_boundaries",
            ["sources"] = StringArray(new[] { "ev-coarse-1" }),
            ["candidates"] = StringArray(new[] { "q1.r2", "sid-q1" }),
        };
        return document;
    }

    internal static JsonObject BlockedMarkChange() => new()
    {
        ["questions"] = new JsonArray(new JsonObject
        {
            ["ref"] = "q1",
            ["stableId"] = "sid-q1",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "q1.r2",
                ["stableId"] = "sid-q1-r2",
                ["originalMarking"] = new JsonArray(new JsonObject
                {
                    ["id"] = "m-blocked",
                    ["value"] = new JsonObject
                    {
                        ["value"] = 2,
                        ["origin"] = "transcription",
                        ["evidence"] = StringArray(new[] { "ev-coarse-1" }),
                    },
                }),
            }),
        }),
    };

    internal static JsonObject AllowedObservationChange() => new()
    {
        ["questions"] = new JsonArray(new JsonObject
        {
            ["ref"] = "q1",
            ["stableId"] = "sid-q1",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "q1.r2",
                ["stableId"] = "sid-q1-r2",
                ["observations"] = new JsonArray(new JsonObject
                {
                    ["id"] = "o-new",
                    ["kind"] = new JsonObject { ["value"] = "note", ["origin"] = "transcription", ["evidence"] = StringArray(new[] { "ev-1" }) },
                    ["text"] = new JsonObject { ["value"] = "Unverified observation", ["origin"] = "transcription", ["evidence"] = StringArray(new[] { "ev-coarse-1" }) },
                }),
            }),
        }),
    };

    internal static JsonObject Position(string reference = "q1.r1", string? stableId = "sid-q1-r1", bool withMark = true)
    {
        var position = new JsonObject
        {
            ["ref"] = reference,
            ["response"] = new JsonObject
            {
                ["state"] = TextFact("answered"),
                ["verbatimText"] = TextFact("42"),
                ["finalAnswer"] = TextFact("42"),
            },
        };
        if (stableId is not null)
            position["stableId"] = stableId;
        if (withMark)
            position["originalMarking"] = new JsonArray(Mark("m1", 2, 5));
        return position;
    }

    internal static JsonObject Mark(
        string id,
        decimal earned,
        decimal? maximum = 5,
        string basis = "recorded",
        IEnumerable<string>? evidence = null,
        string status = "verified",
        string valueOrigin = "original_evidence")
    {
        var mark = new JsonObject
        {
            ["id"] = id,
            ["value"] = NumberFact(earned, valueOrigin, status, evidence),
            ["basis"] = TextFact(basis, "transcription", status, evidence),
        };
        if (maximum is { } maximumValue)
            mark["maximum"] = NumberFact(maximumValue, valueOrigin, status, evidence);
        return mark;
    }

    internal static JsonObject Group(
        string id,
        IEnumerable<string> members,
        decimal? earned,
        decimal? maximum,
        string? basis = "recorded",
        IEnumerable<string>? evidence = null,
        string status = "verified")
    {
        var group = new JsonObject
        {
            ["id"] = id,
            ["members"] = StringArray(members),
        };
        if (earned is { } earnedValue)
            group["earned"] = NumberFact(earnedValue, "original_evidence", status, evidence);
        if (maximum is { } maximumValue)
            group["maximum"] = NumberFact(maximumValue, "original_evidence", status, evidence);
        if (basis is not null)
            group["basis"] = TextFact(basis, "transcription", status, evidence);
        return group;
    }

    internal static JsonObject SharedMark(
        string id,
        IEnumerable<string> appliesTo,
        decimal value,
        decimal maximum,
        string basis = "direct",
        IEnumerable<string>? evidence = null,
        string status = "verified")
    {
        return new JsonObject
        {
            ["id"] = id,
            ["appliesTo"] = StringArray(appliesTo),
            ["value"] = NumberFact(value, "original_evidence", status, evidence),
            ["maximum"] = NumberFact(maximum, "original_evidence", status, evidence),
            ["basis"] = TextFact(basis, "transcription", status, evidence),
        };
    }

    internal static JsonObject Fact(
        JsonNode? value,
        string origin = "transcription",
        string status = "verified",
        IEnumerable<string>? evidence = null,
        string role = "service",
        string recordedRef = "actor-1")
    {
        return new JsonObject
        {
            ["value"] = value?.DeepClone(),
            ["origin"] = origin,
            ["status"] = status,
            ["evidence"] = StringArray(evidence ?? new[] { EvidenceId }),
            ["recordedBy"] = new JsonObject { ["role"] = role, ["ref"] = recordedRef },
            ["recordedAt"] = "2026-05-12T10:00:00Z",
        };
    }

    internal static JsonObject TextFact(
        string value,
        string origin = "transcription",
        string status = "verified",
        IEnumerable<string>? evidence = null,
        string role = "service") =>
        Fact(JsonValue.Create(value), origin, status, evidence, role);

    internal static JsonObject NumberFact(
        decimal value,
        string origin = "original_evidence",
        string status = "verified",
        IEnumerable<string>? evidence = null,
        string role = "service") =>
        Fact(JsonValue.Create(value), origin, status, evidence, role);

    internal static JsonObject PerformanceTimeFact(int seconds, string precision)
    {
        var value = new JsonObject { ["seconds"] = seconds, ["precision"] = precision };
        return Fact(value, "original_evidence");
    }

    internal static JsonObject Supersedes(string path, IEnumerable<string>? evidence = null, JsonNode? previousValue = null)
    {
        var supersedes = new JsonObject
        {
            ["path"] = path,
            ["evidence"] = StringArray(evidence ?? new[] { EvidenceId }),
        };
        if (previousValue is not null)
            supersedes["previousValue"] = previousValue.DeepClone();
        return supersedes;
    }

    internal static JsonObject Page(string pageId = PageId, string? digest = null, string version = PageVersion, int order = 1) => new()
    {
        ["pageId"] = pageId,
        ["order"] = order,
        ["digest"] = digest ?? DigestA,
        ["sourceVersion"] = version,
        ["role"] = "mixed",
    };

    internal static JsonObject Region(decimal x = 0.1m, decimal y = 0.1m, decimal width = 0.8m, decimal height = 0.2m) => new()
    {
        ["x"] = x,
        ["y"] = y,
        ["width"] = width,
        ["height"] = height,
    };

    internal static JsonObject PageEvidence(string id = EvidenceId, string pageId = PageId, string? digest = null, string version = PageVersion) => new()
    {
        ["id"] = id,
        ["pageId"] = pageId,
        ["sourceVersion"] = version,
        ["sourceDigest"] = digest ?? DigestA,
        ["locator"] = new JsonObject { ["kind"] = "page" },
    };

    internal static JsonObject CoarseEvidence(
        string id = EvidenceId,
        string pageId = PageId,
        string? digest = null,
        string version = PageVersion,
        decimal x = 0.1m,
        decimal y = 0.1m,
        decimal width = 0.8m,
        decimal height = 0.2m) => new()
    {
        ["id"] = id,
        ["pageId"] = pageId,
        ["sourceVersion"] = version,
        ["sourceDigest"] = digest ?? DigestA,
        ["locator"] = new JsonObject
        {
            ["kind"] = "coarse_region",
            ["region"] = Region(x, y, width, height),
        },
    };

    internal static JsonObject VerifiedCropEvidence(
        string id = EvidenceId,
        string regionId = RegionId,
        string? cropDigest = null,
        string pageId = PageId,
        string? digest = null,
        string version = PageVersion) => new()
    {
        ["id"] = id,
        ["pageId"] = pageId,
        ["sourceVersion"] = version,
        ["sourceDigest"] = digest ?? DigestA,
        ["locator"] = new JsonObject
        {
            ["kind"] = "verified_crop",
            ["region"] = Region(),
            ["regionId"] = regionId,
            ["cropDigest"] = cropDigest ?? DigestB,
        },
    };

    internal static JsonObject Slice(int total, int covered, params (string Kind, int Count)[] gaps)
    {
        var gapArray = new JsonArray();
        foreach (var (kind, count) in gaps)
            gapArray.Add(new JsonObject { ["kind"] = kind, ["count"] = count });
        return new JsonObject { ["total"] = total, ["covered"] = covered, ["gaps"] = gapArray };
    }

    internal static JsonObject Coverage(JsonObject pages, JsonObject questions, JsonObject answerAreas, JsonObject evaluation) => new()
    {
        ["basis"] = "declared_inventory",
        ["pages"] = pages,
        ["questions"] = questions,
        ["answerAreas"] = answerAreas,
        ["evaluation"] = evaluation,
    };

    internal static JsonArray StringArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add(JsonValue.Create(value));
        return array;
    }

    private static JsonObject QuestionOf(JsonObject document) => document["questions"]!.AsArray()[0]!.AsObject();

    private static JsonObject PositionOf(JsonObject document) => QuestionOf(document)["responsePositions"]!.AsArray()[0]!.AsObject();

    private static JsonObject ResponseOf(JsonObject document) => PositionOf(document)["response"]!.AsObject();

    private static JsonObject WithTopLevel(string member, JsonNode? value)
    {
        var document = Clean();
        document[member] = value;
        return document;
    }

    private static JsonObject WithStateFactField(Action<JsonObject> mutate)
    {
        var document = Clean();
        mutate(ResponseOf(document)["state"]!.AsObject());
        return document;
    }

    private static JsonObject WithResponseMember(string member, JsonNode? value)
    {
        var document = Clean();
        ResponseOf(document)[member] = value;
        return document;
    }

    private static JsonObject WithResponseState(string state)
    {
        var document = Clean();
        ResponseOf(document)["state"] = TextFact(state);
        return document;
    }

    private static JsonObject WithResponse(JsonObject response)
    {
        var document = Clean();
        PositionOf(document)["response"] = response;
        return document;
    }

    private static JsonObject WithFinalAnswerRemoved()
    {
        var document = Clean();
        ResponseOf(document).Remove("finalAnswer");
        return document;
    }

    private static JsonObject WithStatementFact(JsonObject fact)
    {
        var document = Clean();
        QuestionOf(document)["statement"] = fact;
        return document;
    }

    private static JsonObject WithObservationDerivation()
    {
        var document = Clean();
        QuestionOf(document)["observations"] = new JsonArray(new JsonObject
        {
            ["id"] = "o1",
            ["kind"] = TextFact("note"),
            ["text"] = TextFact("Derived note", "derivation", evidence: Array.Empty<string>()),
        });
        return document;
    }

    private static JsonObject WithRecordContextFact(string member, JsonObject fact)
    {
        var document = Clean();
        document["source"]!.AsObject()["recordContext"]!.AsObject()[member] = fact;
        return document;
    }

    private static JsonObject WithRecordContextMemberRemoved(string member)
    {
        var document = Clean();
        document["source"]!.AsObject()["recordContext"]!.AsObject().Remove(member);
        return document;
    }

    private static JsonObject WithImage(string reference, string digest, string mediaType, string? evidenceId)
    {
        var document = Clean();
        var image = new JsonObject
        {
            ["ref"] = reference,
            ["digest"] = digest,
            ["mediaType"] = mediaType,
        };
        if (evidenceId is not null)
            image["evidence"] = StringArray(new[] { evidenceId });
        ResponseOf(document)["images"] = new JsonArray(image);
        return document;
    }

    private static JsonObject WithCoarseEvidenceWithRegionId()
    {
        var document = WithCoarseEvidence();
        var locator = document["source"]!.AsObject()["evidence"]!.AsArray()[0]!.AsObject()["locator"]!.AsObject();
        locator["regionId"] = RegionId;
        return document;
    }

    private static JsonObject WithCoarseEvidence(decimal x = 0.1m, decimal y = 0.1m, decimal width = 0.8m, decimal height = 0.2m)
    {
        var document = Clean();
        document["source"]!.AsObject()["evidence"] = new JsonArray(CoarseEvidence(x: x, y: y, width: width, height: height));
        return document;
    }

    private static JsonObject WithVerifiedCropEvidence()
    {
        var document = Clean();
        document["source"]!.AsObject()["evidence"] = new JsonArray(VerifiedCropEvidence());
        return document;
    }

    private static JsonObject WithMissingSourceDigest()
    {
        var document = Clean();
        document["source"]!.AsObject()["evidence"]!.AsArray()[0]!.AsObject().Remove("sourceDigest");
        return document;
    }

    private static JsonObject WithEvidenceSourceDigest(string digest)
    {
        var document = Clean();
        document["source"]!.AsObject()["evidence"]!.AsArray()[0]!.AsObject()["sourceDigest"] = digest;
        return document;
    }

    private static JsonObject CrossPaperEvidenceDocument()
    {
        var document = Clean();
        document["pages"] = new JsonArray(Page(), Page(PageId2, DigestB, order: 2));
        document["source"]!.AsObject()["evidence"] = new JsonArray(
            PageEvidence(id: "ev-1", pageId: PageId2, digest: DigestB),
            PageEvidence(id: "ev-2", pageId: PageId, digest: DigestA));
        document["coverage"] = Coverage(Slice(2, 2), Slice(1, 1), Slice(1, 1), Slice(1, 1));
        return document;
    }

    private static JsonObject WithAlignment(string reason, string[] candidates)
    {
        var document = Clean();
        PositionOf(document)["unresolvedAlignment"] = new JsonObject
        {
            ["reason"] = reason,
            ["sources"] = StringArray(new[] { EvidenceId }),
            ["candidates"] = StringArray(candidates),
        };
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(1, 1), Slice(1, 0, ("pending_review", 1)));
        return document;
    }

    private static JsonObject WithPositionMark(JsonObject mark)
    {
        var document = Clean();
        PositionOf(document)["originalMarking"] = new JsonArray(mark);
        return document;
    }

    private static JsonObject MissingRegionDocument()
    {
        var document = Clean();
        var position = PositionOf(document);
        position["response"] = new JsonObject
        {
            ["state"] = TextFact("missing_answer_region"),
            ["missingEvidence"] = new JsonArray(TextFact("missing_region")),
        };
        position.Remove("originalMarking");
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(1, 0, ("missing_region", 1)), Slice(1, 0, ("missing_region", 1)));
        return document;
    }

    private static JsonObject BlankLineFullCreditDocument()
    {
        var document = Clean();
        var position = PositionOf(document);
        position["response"] = new JsonObject { ["state"] = TextFact("blank_answer_line") };
        position["originalMarking"] = new JsonArray(Mark("m1", 5, 5));
        return document;
    }

    private static JsonObject WorkWithoutFinalAnswerDocument()
    {
        var document = Clean();
        PositionOf(document)["response"] = new JsonObject
        {
            ["state"] = TextFact("no_final_answer"),
            ["process"] = TextFact("42 = 6 * 7"),
        };
        return document;
    }

    private static JsonObject UncapturedDocument()
    {
        var document = Clean();
        var position = PositionOf(document);
        position["response"] = new JsonObject();
        position.Remove("originalMarking");
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(1, 0, ("unchecked", 1)), Slice(1, 0, ("unchecked", 1)));
        return document;
    }

    private static JsonObject WithScoreGroups(params JsonObject[] groups)
    {
        var document = Clean();
        var array = new JsonArray();
        foreach (var group in groups)
            array.Add(group);
        QuestionOf(document)["scoreGroups"] = array;
        return document;
    }

    private static JsonObject WithSharedMarks(params JsonObject[] sharedMarks)
    {
        var document = Clean();
        var array = new JsonArray();
        foreach (var sharedMark in sharedMarks)
            array.Add(sharedMark);
        QuestionOf(document)["sharedMarks"] = array;
        return document;
    }

    private static JsonObject TwoBlanksSharedMarkDocument(bool includeGroup)
    {
        var document = Clean();
        var question = QuestionOf(document);
        question["responsePositions"] = new JsonArray(
            Position("q1.r1", "sid-q1-r1", withMark: false),
            Position("q1.r2", "sid-q1-r2", withMark: false));
        question["sharedMarks"] = new JsonArray(SharedMark("sm1", new[] { "q1.r1", "q1.r2" }, 1, 5, "direct"));
        if (includeGroup)
            question["scoreGroups"] = new JsonArray(Group("g1", new[] { "sm1" }, 1, 5, "direct"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    private static JsonObject DuplicatePositionRefDocument()
    {
        var document = Clean();
        var positions = QuestionOf(document)["responsePositions"]!.AsArray();
        positions.Add(Position("q1.r1", "sid-q1-r2", withMark: false));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 1, ("pending_review", 1)));
        return document;
    }

    private static JsonObject DuplicateStableIdDocument()
    {
        var document = Clean();
        var positions = QuestionOf(document)["responsePositions"]!.AsArray();
        positions.Add(Position("q1.r2", "sid-q1-r1", withMark: false));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 1, ("pending_review", 1)));
        return document;
    }

    private static JsonObject WithCoverageSlice(string slice, JsonObject declared)
    {
        var document = Clean();
        document["coverage"]!.AsObject()[slice] = declared;
        return document;
    }

    private static JsonObject WithExternalLink(string status)
    {
        var document = Clean();
        var target = new JsonObject { ["kind"] = "candidate", ["targetId"] = "candidate-1" };
        PositionOf(document)["externalLinks"] = new JsonArray(Fact(target, "transcription", status, new[] { EvidenceId }, "service"));
        return document;
    }

    private static Fixture CorrectionAccepted()
    {
        var baseline = Clean();
        var previousValue = baseline["questions"]!.AsArray()[0]!.AsObject()["paperSection"]!.DeepClone();
        var proposed = Clean();
        var correction = TextFact("Corrected statement", "correction");
        correction["supersedes"] = Supersedes("/questions/0/paperSection", new[] { EvidenceId }, previousValue);
        QuestionOf(proposed)["statement"] = correction;
        return Fixture.Snapshot(proposed, baseline);
    }

    private static Fixture CorrectionPathMissing()
    {
        var baseline = Clean();
        var proposed = Clean();
        var correction = TextFact("Missing correction", "correction");
        correction["supersedes"] = Supersedes("/questions/0/nonexistent", new[] { EvidenceId });
        QuestionOf(proposed)["statement"] = correction;
        return Fixture.Snapshot(proposed, baseline);
    }

    private static JsonObject RetiredBaseline()
    {
        var baseline = Clean();
        QuestionOf(baseline)["lineage"] = new JsonObject
        {
            ["predecessors"] = new JsonArray(new JsonObject
            {
                ["kind"] = "split",
                ["stableId"] = "sid-old",
                ["evidence"] = StringArray(new[] { EvidenceId }),
            }),
        };
        return baseline;
    }

    private static JsonObject ScopedQuestionDelta(string stableId) => new()
    {
        ["questions"] = new JsonArray(new JsonObject { ["ref"] = "q1", ["stableId"] = stableId }),
    };

    private static JsonObject PositionDeltaChange() => new()
    {
        ["questions"] = new JsonArray(new JsonObject
        {
            ["ref"] = "q1",
            ["stableId"] = "sid-q1",
            ["responsePositions"] = new JsonArray(new JsonObject
            {
                ["ref"] = "q1.r1",
                ["stableId"] = "sid-q1-r1",
            }),
        }),
    };

    private static ExamRecordValidationContext ContextWithExpired(string expired) => new()
    {
        ExpiredReferences = new HashSet<string>(StringComparer.Ordinal) { expired },
    };

    private static JsonObject FreshSplitDocument(bool withNewStableId)
    {
        var document = Clean();
        document["source"]!.AsObject()["evidence"]!.AsArray().Add(VerifiedCropEvidence(FreshEvidenceId));
        var question = QuestionOf(document);
        var evidence = new[] { FreshEvidenceId };
        var position = new JsonObject
        {
            ["ref"] = "q1.r2",
            ["lineage"] = new JsonObject
            {
                ["predecessors"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "split",
                    ["stableId"] = "sid-q1-r1",
                    ["evidence"] = StringArray(evidence),
                }),
            },
            ["response"] = new JsonObject
            {
                ["state"] = TextFact("answered", "transcription", "verified", evidence),
                ["verbatimText"] = TextFact("42", "transcription", "verified", evidence),
                ["finalAnswer"] = TextFact("42", "transcription", "verified", evidence),
            },
            ["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "recorded", evidence, "verified")),
        };
        if (withNewStableId)
            position["stableId"] = "sid-q1-r2-new";
        question["responsePositions"] = new JsonArray(position);
        return document;
    }

    private static JsonObject ReusedEvidenceSplitDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var position = new JsonObject
        {
            ["ref"] = "q1.r2",
            ["lineage"] = new JsonObject
            {
                ["predecessors"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "split",
                    ["stableId"] = "sid-q1-r1",
                    ["evidence"] = StringArray(new[] { EvidenceId }),
                }),
            },
            ["response"] = new JsonObject
            {
                ["state"] = TextFact("answered"),
                ["verbatimText"] = TextFact("42"),
                ["finalAnswer"] = TextFact("42"),
            },
            ["originalMarking"] = new JsonArray(Mark("m1", 2, 5)),
        };
        question["responsePositions"] = new JsonArray(position);
        return document;
    }

    internal static JsonObject RecordedDeductionDocument() => WithDeductionMark(Mark("m1", -1, 0));

    internal static JsonObject RecordedDeductionWithoutMaximumDocument() => WithDeductionMark(Mark("m1", -1, null));

    internal static JsonObject NegativeDeductionWithPositiveMaximumDocument() => WithDeductionMark(Mark("m1", -1, 5));

    internal static JsonObject ScoreAboveMaximumDocument(decimal earned, decimal maximum) => WithDeductionMark(Mark("m1", earned, maximum));

    private static JsonObject WithDeductionMark(JsonObject mark)
    {
        var document = Clean();
        PositionOf(document)["originalMarking"] = new JsonArray(mark);
        return document;
    }

    internal static JsonObject ImplicitEstimatedOnlyDocument() => ImplicitBasisDocument(("estimated", 4, 5));

    internal static JsonObject ImplicitMixedBasisDocument() => ImplicitBasisDocument(
        ("recorded", 2, 5),
        ("direct", 1, 2),
        ("reconstructed", 2, 3),
        ("estimated", 4, 4));

    internal static JsonObject ImplicitUnknownBasisDocument() => ImplicitBasisDocument(
        ("recorded", 2, 5),
        (null, 3, 4));

    private static JsonObject ImplicitBasisDocument(params (string? Basis, decimal Earned, decimal Maximum)[] marks)
    {
        var document = Clean();
        var question = QuestionOf(document);
        var positions = new JsonArray();
        var index = 1;
        foreach (var (basis, earned, maximum) in marks)
        {
            var position = Position($"q1.r{index}", $"sid-q1-r{index}", withMark: false);
            var mark = Mark($"m{index}", earned, maximum, basis ?? "recorded");
            if (basis is null)
                mark.Remove("basis");
            position["originalMarking"] = new JsonArray(mark);
            positions.Add(position);
            index++;
        }
        question["responsePositions"] = positions;
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(marks.Length, marks.Length), Slice(marks.Length, marks.Length));
        return document;
    }

    internal static JsonObject EstimatedMemberInReconstructedGroupDocument()
    {
        var document = Clean();
        PositionOf(document)["originalMarking"] = new JsonArray(Mark("m1", 4, 4, "estimated"));
        QuestionOf(document)["scoreGroups"] = new JsonArray(
            Group("g-reconstructed", new[] { "q1.r1" }, null, null, "reconstructed"));
        return document;
    }

    internal static JsonObject DirectMemberInRecordedGroupDocument()
    {
        var document = Clean();
        PositionOf(document)["originalMarking"] = new JsonArray(Mark("m1", 3, 4, "direct"));
        QuestionOf(document)["scoreGroups"] = new JsonArray(
            Group("g-recorded", new[] { "q1.r1" }, null, null, "recorded"));
        return document;
    }

    internal static JsonObject GroupWithAbsentDeclaredMaximumDocument()
    {
        var document = Clean();
        PositionOf(document)["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "reconstructed"));
        QuestionOf(document)["scoreGroups"] = new JsonArray(
            Group("g-reconstructed", new[] { "q1.r1" }, 2, null, "reconstructed"));
        return document;
    }

    internal static JsonObject ControlWithExplicitDirectGroupDocument()
    {
        var document = AcceptanceResidualDocument();
        QuestionOf(document)["scoreGroups"]!.AsArray().Add(Group("g-direct", new[] { "p6" }, 2, 3, "direct"));
        return document;
    }

    internal static JsonObject MixedBasisGroupReproductionDocument() => MixedBasisGroupDocument(3, null);

    internal static JsonObject MixedBasisGroupWithDeclaredValuesDocument() => MixedBasisGroupDocument(5, 7);

    internal static JsonObject MixedBasisGroupWithCapturedMembersDocument() => MixedBasisGroupDocument(null, null);

    private static JsonObject MixedBasisGroupDocument(decimal? earned, decimal? maximum)
    {
        var document = Clean();
        var question = QuestionOf(document);
        var reconstructed = Position("p1", "sid-p1", withMark: false);
        reconstructed["originalMarking"] = new JsonArray(Mark("m1", 3, 5, "reconstructed"));
        var direct = Position("p2", "sid-p2", withMark: false);
        direct["originalMarking"] = new JsonArray(Mark("m2", 2, 2, "direct"));
        question["responsePositions"] = new JsonArray(reconstructed, direct);
        question["scoreGroups"] = new JsonArray(
            Group("g-recon", new[] { "p1", "p2" }, earned, maximum, "reconstructed"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject UngroupedMarkKeptBesideRecordedControlDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        first["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "direct"));
        var second = Position("p2", "sid-p2", withMark: false);
        second["originalMarking"] = new JsonArray(Mark("m2", 3, 4, "direct"));
        question["responsePositions"] = new JsonArray(first, second);
        question["scoreGroups"] = new JsonArray(Group("g1", new[] { "p1" }, 2, 5, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject UngroupedMarkKeptBesideExplicitGroupDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        var second = Position("p2", "sid-p2", withMark: false);
        second["originalMarking"] = new JsonArray(Mark("m2", 3, 4, "direct"));
        question["responsePositions"] = new JsonArray(first, second);
        question["scoreGroups"] = new JsonArray(Group("g1", new[] { "p1" }, 2, 5, "reconstructed"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject UngroupedRecordedMarkKeptBesideEstimatedGroupDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        var second = Position("p2", "sid-p2", withMark: false);
        second["originalMarking"] = new JsonArray(Mark("m2", 3, 4, "recorded"));
        question["responsePositions"] = new JsonArray(first, second);
        question["scoreGroups"] = new JsonArray(Group("g-est", new[] { "p1" }, 2, 5, "estimated"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject SharedMarkKeptBesideExplicitGroupDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        var second = Position("p2", "sid-p2", withMark: false);
        var third = Position("p3", "sid-p3", withMark: false);
        third["originalMarking"] = new JsonArray(Mark("m3", 2, 2, "recorded"));
        question["responsePositions"] = new JsonArray(first, second, third);
        question["sharedMarks"] = new JsonArray(SharedMark("sm1", new[] { "p1", "p2" }, 1, 5, "direct"));
        question["scoreGroups"] = new JsonArray(Group("g1", new[] { "p3" }, 2, 2, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(3, 3), Slice(3, 3));
        return document;
    }

    internal static JsonObject MixedBasisGroupPartiallyDeclaredEarnedDocument() => MixedBasisGroupDocument(5, null);

    internal static JsonObject MixedBasisGroupPartiallyDeclaredMaximumDocument() => MixedBasisGroupDocument(null, 7);

    internal static JsonObject RecordedMixedBasisGroupPartiallyDeclaredDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var recorded = Position("p1", "sid-p1", withMark: false);
        recorded["originalMarking"] = new JsonArray(Mark("m1", 3, 5, "recorded"));
        var direct = Position("p2", "sid-p2", withMark: false);
        direct["originalMarking"] = new JsonArray(Mark("m2", 2, 2, "direct"));
        question["responsePositions"] = new JsonArray(recorded, direct);
        question["scoreGroups"] = new JsonArray(Group("g-rec", new[] { "p1", "p2" }, 5, null, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject RecordedGroupPartiallyDeclaredMismatchDocument()
    {
        var document = Clean();
        PositionOf(document)["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "recorded"));
        QuestionOf(document)["scoreGroups"] = new JsonArray(
            Group("g-rec", new[] { "q1.r1" }, 4, null, "recorded"));
        return document;
    }

    internal static JsonObject ControlWithNegativeResidualDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        first["originalMarking"] = new JsonArray(Mark("m1", 2, 3, "direct"));
        var second = Position("p2", "sid-p2", withMark: false);
        question["responsePositions"] = new JsonArray(first, second);
        question["scoreGroups"] = new JsonArray(Group("g-control", new[] { "p1", "p2" }, 1, 5, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject EstimatedMemberInFullyDeclaredGroupDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var recorded = Position("p1", "sid-p1", withMark: false);
        recorded["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "recorded"));
        var estimated = Position("p2", "sid-p2", withMark: false);
        estimated["originalMarking"] = new JsonArray(Mark("m2", 1, 2, "estimated"));
        question["responsePositions"] = new JsonArray(recorded, estimated);
        question["scoreGroups"] = new JsonArray(Group("g-recorded", new[] { "p1", "p2" }, 3, 7, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject UnknownMemberInRecordedControlDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var recorded = Position("p1", "sid-p1", withMark: false);
        recorded["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "recorded"));
        var unknown = Position("p2", "sid-p2", withMark: false);
        var unknownMark = Mark("m2", 1, 2);
        unknownMark.Remove("basis");
        unknown["originalMarking"] = new JsonArray(unknownMark);
        question["responsePositions"] = new JsonArray(recorded, unknown);
        question["scoreGroups"] = new JsonArray(Group("g-control", new[] { "p1", "p2" }, 3, 7, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject UnscoredPaperWithMarksDocument()
    {
        var document = Clean();
        document["source"]!.AsObject()["recordContext"]!.AsObject()["scoreStatus"] =
            TextFact("unscored", "original_evidence");
        var question = QuestionOf(document);
        var recorded = Position("p1", "sid-p1", withMark: false);
        recorded["originalMarking"] = new JsonArray(Mark("m1", 3, 5, "recorded"));
        var direct = Position("p2", "sid-p2", withMark: false);
        direct["originalMarking"] = new JsonArray(Mark("m2", 1, 2, "direct"));
        var estimated = Position("p3", "sid-p3", withMark: false);
        estimated["originalMarking"] = new JsonArray(Mark("m3", 4, 4, "estimated"));
        question["responsePositions"] = new JsonArray(recorded, direct, estimated);
        question["scoreGroups"] = new JsonArray(Group("g-rec", new[] { "p1" }, 3, 5, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(3, 3), Slice(3, 3));
        return document;
    }

    internal static JsonObject OverlappingBasisGroupsDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var scored = Position("q1.r1", "sid-q1-r1", withMark: false);
        scored["originalMarking"] = new JsonArray(Mark("m1", 2, 5, "recorded"));
        var controlMember = Position("p2", "sid-p2", withMark: false);
        question["responsePositions"] = new JsonArray(scored, controlMember);
        question["scoreGroups"] = new JsonArray(
            Group("g-rec", new[] { "q1.r1", "p2" }, 2, 5, "recorded"),
            Group("g-dir", new[] { "q1.r1" }, 2, 5, "direct"),
            Group("g-recon", new[] { "q1.r1" }, 2, 5, "reconstructed"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject ControlWithMismatchingDirectSumDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        first["originalMarking"] = new JsonArray(Mark("m1", 3, 5, "direct"));
        var second = Position("p2", "sid-p2", withMark: false);
        second["originalMarking"] = new JsonArray(Mark("m2", 1, 2, "direct"));
        question["responsePositions"] = new JsonArray(first, second);
        question["scoreGroups"] = new JsonArray(Group("g-control", new[] { "p1", "p2" }, 2, 5, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject ControlWithAllMembersDirectlyScoredDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var first = Position("p1", "sid-p1", withMark: false);
        first["originalMarking"] = new JsonArray(Mark("m1", 2, 3, "direct"));
        var second = Position("p2", "sid-p2", withMark: false);
        second["originalMarking"] = new JsonArray(Mark("m2", 1, 2, "direct"));
        question["responsePositions"] = new JsonArray(first, second);
        question["scoreGroups"] = new JsonArray(
            Group("g-control", new[] { "p1", "p2" }, 3, 5, "recorded"));
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(2, 2), Slice(2, 2));
        return document;
    }

    internal static JsonObject QuestionAlignmentDocument()
    {
        var document = Clean();
        QuestionOf(document)["unresolvedAlignment"] = Alignment("competing_boundaries", "q1.r1", "sid-q1");
        document["coverage"] = Coverage(Slice(1, 1), Slice(1, 1), Slice(1, 1), Slice(1, 0, ("pending_review", 1)));
        return document;
    }

    internal static JsonObject SubpartAlignmentDocument()
    {
        var document = Clean();
        var question = QuestionOf(document);
        var captured = Position("q1.s1.r1", "sid-q1-s1-r1", withMark: true);
        var uncaptured = Position("q1.s1.r2", "sid-q1-s1-r2", withMark: false);
        uncaptured["response"] = new JsonObject();
        question["responsePositions"] = new JsonArray();
        question["subparts"] = new JsonArray(new JsonObject
        {
            ["ref"] = "q1.s1",
            ["stableId"] = "sid-q1-s1",
            ["responsePositions"] = new JsonArray(captured, uncaptured),
            ["unresolvedAlignment"] = Alignment("competing_boundaries", "q1.s1.r1", "sid-q1-s1"),
        });
        document["coverage"] = Coverage(
            Slice(1, 1),
            Slice(1, 1),
            Slice(2, 1, ("pending_review", 1)),
            Slice(2, 0, ("pending_review", 2)));
        return document;
    }

    private static JsonObject Alignment(string reason, params string[] candidates) => new()
    {
        ["reason"] = reason,
        ["sources"] = StringArray(new[] { EvidenceId }),
        ["candidates"] = StringArray(candidates),
    };

    internal static JsonObject MissingRecordContextDocument()
    {
        var document = Clean();
        document["source"]!.AsObject().Remove("recordContext");
        return document;
    }

    private static ExamRecordValidationContext AuthorizedRegionContext(string authorizedCropDigest) => new()
    {
        AuthorizedRegions = new Dictionary<Guid, ExamRecordAuthorizedRegion>
        {
            [Guid.Parse(RegionId)] = new(Guid.Parse(PageId), authorizedCropDigest),
        },
    };

    private static ExamRecordValidationContext AuthorizedPagesContext() => new()
    {
        AuthorizedPages = new Dictionary<Guid, ExamRecordAuthorizedPage>
        {
            [Guid.Parse(PageId)] = new(PageVersion, DigestA),
        },
    };
}
