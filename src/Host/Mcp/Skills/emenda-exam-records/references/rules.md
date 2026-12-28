# Rule index for format 1

Catalogue `2026-12-28` · SHA-256 `125f62873d40461e9230e7ea901afb357610dd8d4924cd772f1b67ffcfebfc82`

Look up a finding by its full `ruleId`. Match the version before interpreting it. The executable catalogue in Emenda supplies the checks below. Follow the returned pointer and location on the current revision. A schema check concerns the shape, a provider check compares facts or references, and an agent judgment requires an authorized inspection. A warning or information item may remain visible. An error blocks this batch.

Each entry pairs a triggering case with its contrasting fixture. The expected finding describes the trigger. Review the [worked cases](examples.md) for decisions requiring a reader.

## emenda.exam-record.agent_inspection_required

agent · declaredInventory · info

A declared response position has no captured response members; an agent must inspect the paper to record its observed state.

- Evidence — Archived page and answer-area inspection recorded with evidence.
- Expected finding — info agent_inspection_required at the uncaptured declared position
- Recovery — Inspect the declared page or answer area and record the observed state with evidence.
- Trigger and contrast — `declared_uncaptured_position_requires_inspection` / `captured_position_needs_no_inspection`

## emenda.exam-record.answer_outside_box

provider · responsePosition · warning

response.state is answer_outside_box.

- Evidence — Evidence of the answer written outside its answer box.
- Expected finding — warning answer_outside_box at the response state
- Recovery — Preserve the outside-box state and evidence; never rewrite it as an in-box answered state.
- Trigger and contrast — `answer_outside_box_warned` / `answered_in_box_accepted`

## emenda.exam-record.coarse_locator_not_a_crop

schema · evidence.locator · error

A coarse_region locator carries regionId, cropDigest or another member, or a verified_crop lacks a verified identity.

- Evidence — A verified crop requires a service-issued regionId and cropDigest matching an authorized extraction region.
- Expected finding — error coarse_locator_not_a_crop at the offending locator member
- Recovery — Use coarse_region for an approximate page-relative area or a complete verified_crop from a verified extraction region.
- Trigger and contrast — `coarse_region_with_region_id_rejected` / `valid_coarse_region_accepted`

## emenda.exam-record.control_score_reuse

provider · scoreGroups · error

A recorded control total is reused as the value or membership of another score group instead of reconciling only the residual.

- Evidence — The recorded control total, direct member marks and residual members.
- Expected finding — error control_score_reuse at the reused control total
- Recovery — Keep the recorded control total once and derive only the unscored residual; never add the control again or claim independent corroboration.
- Trigger and contrast — `control_total_reused_in_reconstructed_group_rejected` / `control_total_with_direct_and_one_residual_group_accepted`

## emenda.exam-record.correction_requires_supersedes

schema · fact · error

A fact with origin correction lacks a supersedes object with an RFC 6901 path and justifying evidence.

- Evidence — Non-empty supersedes.evidence naming the archived evidence that justifies the supersession.
- Expected finding — error correction_requires_supersedes at the correction fact
- Recovery — Name the exact superseded field with a supersedes path and citing evidence, or record an unverified reading.
- Trigger and contrast — `correction_without_supersedes_rejected` / `correction_with_supersedes_accepted`

## emenda.exam-record.coverage_gap_mismatch

provider · coverage · warning

Declared covered counts and gaps do not match the computed declared-inventory coverage.

- Evidence — Computed coverage over declared containers.
- Expected finding — warning coverage_gap_mismatch at the mismatched coverage slice
- Recovery — Recompute the coverage summary from the current containers and their observed gaps.
- Trigger and contrast — `coverage_gap_summary_mismatch_warned` / `coverage_gap_summary_consistent_accepted`

## emenda.exam-record.coverage_total_mismatch

provider · coverage · error

A declared coverage total differs from the current declared containers or exceeds them.

- Evidence — Totals equal the current declared containers only.
- Expected finding — error coverage_total_mismatch at the mismatched coverage total
- Recovery — Recompute totals from current containers only; never count a retired predecessor.
- Trigger and contrast — `coverage_total_exceeds_declared_containers_rejected` / `coverage_totals_equal_declared_containers_accepted`

## emenda.exam-record.dangling_evidence_reference

provider · fact.evidence · error

A reference names an evidence id absent from source.evidence.

- Evidence — Every fact, supersedes, lineage, alignment, link and image evidence reference resolves to source.evidence.
- Expected finding — error dangling_evidence_reference at the evidence reference
- Recovery — Cite an existing evidence descriptor or add the missing descriptor with its page evidence.
- Trigger and contrast — `dangling_evidence_reference_rejected` / `resolved_evidence_reference_accepted`

## emenda.exam-record.dangling_group_member

provider · sharedMark.appliesTo and scoreGroup.members · error

A group member or shared-mark appliesTo reference does not name a response position or shared mark of the owning question.

- Evidence — Members must resolve inside the owning question.
- Expected finding — error dangling_group_member at the dangling member reference
- Recovery — Remove the dangling member or reference a position or shared mark of the owning question.
- Trigger and contrast — `dangling_score_group_member_rejected` / `resolvable_group_members_accepted`

## emenda.exam-record.duplicate_group

provider · scoreGroups · error

A response position is scored by more than one score group of the same basis, including shared-mark membership.

- Evidence — Disjoint scoring membership per basis.
- Expected finding — error duplicate_group at the repeated scoring group
- Recovery — Merge duplicate groups or remove the repeated member; a shared mark is counted once.
- Trigger and contrast — `repeated_scoring_within_same_basis_rejected` / `shared_mark_across_two_blanks_counted_once`

## emenda.exam-record.duplicate_local_id

provider · question local references · error

A local ref or id is used twice within one question's containers, marks, groups or observations.

- Evidence — Document-local references unique within the owning scope.
- Expected finding — error duplicate_local_id at the repeated local reference
- Recovery — Re-key the duplicate local reference; local references are not identity.
- Trigger and contrast — `duplicate_position_ref_rejected` / `unique_local_references_accepted`

## emenda.exam-record.duplicate_member

provider · sharedMark.appliesTo and scoreGroup.members · error

The same member appears twice in one score group or shared mark.

- Evidence — Unique member list.
- Expected finding — error duplicate_member at the repeated member
- Recovery — List each member once.
- Trigger and contrast — `duplicate_score_group_member_rejected` / `distinct_group_members_accepted`

## emenda.exam-record.duplicate_stable_id

provider · stableId · error

The same stableId appears on two containers in one snapshot.

- Evidence — Distinct service-issued stable identities across the five container kinds.
- Expected finding — error duplicate_stable_id at the repeated stableId
- Recovery — Keep distinct existing identities only; never reissue an identity.
- Trigger and contrast — `duplicate_stable_id_rejected` / `distinct_stable_ids_accepted`

## emenda.exam-record.estimated_score

provider · mark, sharedMark and scoreGroup · info

A score is recorded with estimated basis.

- Evidence — Estimate provenance kept separate from recorded and direct scores.
- Expected finding — info estimated_score at the estimated score
- Recovery — Keep estimated values separate from recorded and direct scores; never present an estimate as recorded.
- Trigger and contrast — `estimated_score_kept_separate_info` / `recorded_score_no_estimate_info`

## emenda.exam-record.expired_reference

provider · change.references · error

A proposed change uses a local reference known to be expired from an earlier base or submission.

- Evidence — Current revision references or stable identifiers.
- Expected finding — error expired_reference at the expired reference
- Recovery — Re-read the current revision and use its current references or stable identifiers.
- Trigger and contrast — `expired_reference_in_change_rejected` / `current_reference_in_change_accepted`

## emenda.exam-record.fact_evidence_required

schema · fact · error

A fact whose origin is not derivation cites no evidence.

- Evidence — At least one source.evidence id for every origin except deterministic derivation.
- Expected finding — error fact_evidence_required at the fact evidence array
- Recovery — Cite the page or region evidence supporting the fact, or omit the unsupported fact.
- Trigger and contrast — `transcription_without_evidence_rejected` / `derivation_with_empty_evidence_accepted`

## emenda.exam-record.false_certainty

provider · response and fact.status · error

A blank, unreadable, pending or uncertain reading is marked verified, or a verified non-derivation fact cites no evidence.

- Evidence — Verified readings need supporting evidence and a consistent uncertainty and response state.
- Expected finding — error false_certainty at the verified fact
- Recovery — Record the reading as unverified or pending, or add the evidence and authoritative resolution that supports verification.
- Trigger and contrast — `verified_answer_while_ambiguous_rejected` / `verified_answer_with_clear_uncertainty_accepted`

## emenda.exam-record.false_confirmation

provider · fact.origin and actor · error

Fabricated authority: human_confirmation is authored by an agent, service or learner, or a correction by an agent or learner.

- Evidence — Human confirmation requires an authorized teacher actor; corrections require authorized teacher or service authority.
- Expected finding — error false_confirmation at the recordedBy actor
- Recovery — Use the trusted human path with an authorized teacher actor; an agent cannot promote its own reading.
- Trigger and contrast — `agent_human_confirmation_rejected` / `teacher_human_confirmation_accepted`

## emenda.exam-record.forbidden_identity_member

schema · document · error

A fact or nested object carries a banned learner, actor or archive-scope identity key.

- Evidence — None; identity and archive scope are supplied by the service outside the body.
- Expected finding — error forbidden_identity_member at the offending member pointer
- Recovery — Remove the identity member; the service supplies identity, actor and archive scope.
- Trigger and contrast — `identity_key_in_fact_rejected` / `valid_document_without_identity_keys`

## emenda.exam-record.foreign_reference

provider · references · error

A reference names a page, paper or target outside this authorized paper and learner scope (cross-paper reference).

- Evidence — Page must be declared and authorized for this paper; a link target must exist in the authorized scope.
- Expected finding — error foreign_reference at the cross-paper reference
- Recovery — Use evidence and links from this paper's authorized scope only; never reference another paper or learner.
- Trigger and contrast — `cross_paper_evidence_page_rejected` / `same_paper_evidence_page_accepted`

## emenda.exam-record.incomplete_coverage

provider · coverage · warning

The computed declared-inventory coverage has uncovered containers or gaps.

- Evidence — Coverage gaps recorded for the declared inventory.
- Expected finding — warning incomplete_coverage at the affected coverage slice
- Recovery — Continue an incremental capture; leave gaps visible and never drop facts for a limit.
- Trigger and contrast — `partial_declared_inventory_incomplete_coverage_warned` / `complete_declared_inventory_accepted`

## emenda.exam-record.invalid_alignment

provider · container.unresolvedAlignment · error

An unresolved alignment lists a candidate that is not a container in this snapshot.

- Evidence — Candidate references must name existing competing containers.
- Expected finding — error invalid_alignment at the alignment candidates
- Recovery — List only existing competing container references or omit candidates when none exist.
- Trigger and contrast — `dangling_alignment_candidate_rejected` / `existing_alignment_candidates_accepted`

## emenda.exam-record.invalid_correction

provider · correction fact · error

A correction's supersedes path does not name a field in the preceding snapshot, previousValue disagrees, or justifying evidence is missing.

- Evidence — Exact field path in the preceding snapshot and non-empty justifying evidence.
- Expected finding — error invalid_correction at the supersedes fact
- Recovery — Name the exact superseded field in the preceding snapshot with justifying evidence and the correct previousValue.
- Trigger and contrast — `correction_path_missing_in_base_rejected` / `correction_path_resolves_in_base_accepted`

## emenda.exam-record.invalid_evidence

provider · source.evidence · error

An evidence descriptor is malformed, repeats an id or carries an invalid locator.

- Evidence — Descriptor needs a unique id, authorized pageId, sourceVersion, SHA-256 sourceDigest and valid locator.
- Expected finding — error invalid_evidence at the evidence descriptor
- Recovery — Cite an authorized page with a complete valid descriptor and unique id.
- Trigger and contrast — `evidence_missing_source_digest_rejected` / `complete_evidence_descriptor_accepted`

## emenda.exam-record.invalid_image_reference

provider · response.images · error

An image reference carries inline binary, a data URL, a remote URL or a malformed opaque reference.

- Evidence — Opaque service-issued image reference and SHA-256 digest with declared media type.
- Expected finding — error invalid_image_reference at the image reference
- Recovery — Replace with an opaque service-issued reference and digest; never inline binary or a remote URL.
- Trigger and contrast — `image_reference_data_url_rejected` / `opaque_image_reference_accepted`

## emenda.exam-record.invalid_range

provider · evidence.region and score values · error

A region lies outside 0..1 or exceeds the page rectangle, or a numeric score or count lies outside its valid bounds.

- Evidence — Normalized region coordinates and bounded numeric values.
- Expected finding — error invalid_range at the out-of-range field
- Recovery — Correct the coordinates or values; keep deductions explicit and maximum at least the awarded value.
- Trigger and contrast — `region_outside_page_bounds_rejected` / `valid_region_and_score_ranges_accepted`

## emenda.exam-record.missing_evidence

provider · responsePosition · warning

A response records missing answer evidence, an unreadable reading or missingEvidence facts.

- Evidence — missingEvidence facts with provenance and visible coverage gaps.
- Expected finding — warning missing_evidence at the response state or missingEvidence
- Recovery — Keep the gap visible in coverage and capture the evidence when it becomes available.
- Trigger and contrast — `missing_region_gap_visible_warned` / `blank_answer_line_with_full_credit_no_gap`

## emenda.exam-record.missing_region_without_missing_evidence

provider · responsePosition · error

response.state is missing_answer_region without a missingEvidence entry for missing_region or missing_page.

- Evidence — A missingEvidence fact with provenance for the missing answer region.
- Expected finding — error missing_region_without_missing_evidence at the response missingEvidence
- Recovery — Record the missingEvidence entry with provenance, or record blank_answer_line when the line is present and blank.
- Trigger and contrast — `missing_region_without_missing_evidence_rejected` / `missing_region_with_missing_evidence_accepted`

## emenda.exam-record.null_not_allowed_for_field

schema · document · error

An explicit JSON null appears anywhere except top-level guidance.

- Evidence — None; observed absence uses an explicit state value and unknown members are omitted.
- Expected finding — error null_not_allowed_for_field at the null member
- Recovery — Omit an unknown member or use the documented explicit value or observed absence state.
- Trigger and contrast — `null_final_answer_rejected` / `explicit_guidance_null_allowed`

## emenda.exam-record.pending_review

provider · fact and unresolvedAlignment · warning

A pending fact, pending response, competing reading or unresolved alignment leaves a judgment pending.

- Evidence — Resolved verified evidence or an authorized decision naming the exact scope.
- Expected finding — warning pending_review at the pending fact or alignment
- Recovery — Resolve with verified evidence or an authorized correction naming the scope; keep the gap visible until then.
- Trigger and contrast — `pending_reading_warned` / `resolved_reading_accepted`

## emenda.exam-record.response_state_conflict

provider · responsePosition · error

A recorded state contradicts captured response text: blank, missing, unreadable or no_final_answer states carry excluded text.

- Evidence — Content facts must be consistent with the observed response state.
- Expected finding — error response_state_conflict at the conflicting response member
- Recovery — Keep the observed state and move inconsistent text into an unverified reading or observation with evidence.
- Trigger and contrast — `blank_answer_line_with_text_rejected` / `blank_answer_line_with_full_credit_accepted`

## emenda.exam-record.retired_stable_id

provider · stableId · error

A stableId names a retired predecessor and is reissued for another container, or a change addresses a retired identifier.

- Evidence — Current replacement container.
- Expected finding — error retired_stable_id at the retired identifier
- Recovery — Use the current replacement container; a retired stableId is never reissued.
- Trigger and contrast — `reissued_predecessor_stable_id_rejected` / `new_stable_id_with_lineage_accepted`

## emenda.exam-record.score_basis_missing

provider · scoreGroup · warning

A score group carries earned or maximum without a recorded, direct, reconstructed or estimated basis.

- Evidence — Explicit score basis fact.
- Expected finding — warning score_basis_missing at the score group
- Recovery — Record the score basis; never default an unknown basis to recorded.
- Trigger and contrast — `score_group_without_basis_warned` / `score_group_with_basis_accepted`

## emenda.exam-record.score_incomplete

provider · scoreGroup · warning

An explicit score group omits earned or maximum, leaving the value unknown.

- Evidence — Both earned and maximum, or an explicit gap.
- Expected finding — warning score_incomplete at the score group
- Recovery — Leave unknown values explicit and visible; never assign zero.
- Trigger and contrast — `score_group_without_earned_warned` / `score_group_with_earned_and_maximum_accepted`

## emenda.exam-record.score_mismatch

provider · scoreGroup · warning

A score group's declared earned or maximum differs from the sum of its member values or from the residual control total.

- Evidence — Member marks, shared mark counted once and recorded control total.
- Expected finding — warning score_mismatch at the score group
- Recovery — Keep the discrepancy visible; reconcile members or record a verified correction instead of rewriting the score.
- Trigger and contrast — `reconstructed_group_declared_value_mismatch_warned` / `reconstructed_group_matches_member_sum_accepted`

## emenda.exam-record.shared_mark_cardinality

provider · sharedMark · warning

A shared mark applies to a single response position and is a degenerate non-shared form.

- Evidence — Two or more response positions sharing one recorded mark.
- Expected finding — warning shared_mark_cardinality at the single-member shared mark
- Recovery — Record a shared mark over two or more positions or use an ordinary position mark.
- Trigger and contrast — `single_member_shared_mark_warned` / `shared_mark_across_two_blanks_accepted`

## emenda.exam-record.stale_annotation

provider · source.evidence.locator · error

A verified_crop regionId or cropDigest does not match the authorized extraction region.

- Evidence — Authorized extraction region identity and current crop digest.
- Expected finding — error stale_annotation at the verified crop digest
- Recovery — Re-read the authorized page and annotation source and resubmit the current verified crop.
- Trigger and contrast — `stale_annotation_crop_digest_rejected` / `current_annotation_crop_accepted`

## emenda.exam-record.stale_evidence

provider · source.evidence · error

A descriptor sourceDigest or sourceVersion differs from its declared page or the authorized evidence baseline.

- Evidence — Descriptor must match the authorized page digest and source version.
- Expected finding — error stale_evidence at the stale evidence field
- Recovery — Reload the authorized page baseline and resubmit evidence matching the current page digest and version.
- Trigger and contrast — `stale_evidence_digest_rejected` / `fresh_evidence_matches_page_accepted`

## emenda.exam-record.stale_lineage

provider · container.lineage · error

A split or merge lacks fresh verified-crop boundary evidence, has an invalid predecessor count or missing base predecessor, applies lineage to an existing container, or inherits marks without fresh evidence.

- Evidence — Fresh verified_crop evidence for the new boundaries and predecessor identities current in the base revision.
- Expected finding — error stale_lineage at the lineage container
- Recovery — Read the prior revision and submit verified boundaries with fresh evidence; never inherit marks or membership.
- Trigger and contrast — `split_with_reused_evidence_rejected` / `verified_split_with_fresh_crops_accepted`

## emenda.exam-record.uncertain_mark

provider · mark, sharedMark and scoreGroup · warning

A mark or score rests on an unverified or pending fact or an uncertain response reading.

- Evidence — A verified crop or authoritative record supporting the mark.
- Expected finding — warning uncertain_mark at the uncertain mark
- Recovery — Add a verified crop or authoritative record; keep the mark unverified otherwise.
- Trigger and contrast — `unverified_mark_value_warned` / `verified_mark_value_accepted`

## emenda.exam-record.unknown_activity_context

provider · source.recordContext and source.times · info

independence, performanceTime or a timing member is omitted and remains unknown.

- Evidence — Authoritative sitting record or paper evidence establishing the value.
- Expected finding — info unknown_activity_context at the omitted context member
- Recovery — Leave unknown or cite authoritative evidence; never infer independence or timing.
- Trigger and contrast — `omitted_independence_remains_unknown` / `known_activity_context_accepted`

## emenda.exam-record.unknown_answer

provider · responsePosition · info

response.state is answered while finalAnswer is omitted.

- Evidence — None; omission leaves the answer unknown and is never inferred.
- Expected finding — info unknown_answer at the response finalAnswer omission
- Recovery — Keep the final answer unknown or transcribe it with evidence; never infer it from work or a mark count.
- Trigger and contrast — `answered_without_final_answer_unknown` / `answered_with_final_answer_known`

## emenda.exam-record.unknown_help

provider · source.recordContext · info

help or attemptCount is omitted and remains unknown.

- Evidence — Authoritative record evidence to establish the value.
- Expected finding — info unknown_help at the omitted help or attemptCount
- Recovery — Leave unknown or cite authoritative evidence; never default help to none or attemptCount to 1.
- Trigger and contrast — `omitted_help_remains_unknown` / `explicit_help_and_attempt_count_accepted`

## emenda.exam-record.unknown_member_not_namespaced

schema · document · error

An authored object carries a member outside its closed shape.

- Evidence — None; only dotted lowercase namespaced keys under extensions are open.
- Expected finding — error unknown_member_not_namespaced at the unknown member
- Recovery — Remove the member or place foreign content under a dotted namespaced extensions key.
- Trigger and contrast — `top_level_custom_field_rejected` / `namespaced_extension_accepted`

## emenda.exam-record.unknown_stable_id

provider · change.stableId · error

A proposed change supplies a stableId that does not name an existing container of the base revision.

- Evidence — Read-base container identity.
- Expected finding — error unknown_stable_id at the supplied stableId
- Recovery — Read the base revision and omit stableId for new containers.
- Trigger and contrast — `unknown_stable_id_in_change_rejected` / `existing_base_stable_id_in_change_accepted`

## emenda.exam-record.unresolved_alignment_blocks_scope

provider · unresolvedAlignment scope · error

A change adds or changes marks, scores, scoring membership, verified status, split or merge on a scope carrying unresolvedAlignment, or removes an alignment without new evidence or an authorized correction.

- Evidence — New archived evidence leaving one candidate or an authorized correction naming the exact scope.
- Expected finding — error unresolved_alignment_blocks_scope at the blocked change
- Recovery — Resolve the alignment with new evidence or an authorized correction; only unverified readings, evidence, observations and notes may be added.
- Trigger and contrast — `mark_change_on_unresolved_scope_blocked` / `unverified_observation_on_unresolved_scope_allowed`

## emenda.exam-record.unsupported_format_version

schema · document.formatVersion · error

formatVersion is not 1.

- Evidence — None; an unknown format is never partially interpreted.
- Expected finding — error unsupported_format_version at /formatVersion
- Recovery — Submit a supported document format; never partially interpret or downgrade an unsupported snapshot.
- Trigger and contrast — `format_version_two_rejected` / `format_version_one_accepted`

## emenda.exam-record.unverified_external_link

provider · container.externalLinks · warning

An external link entry is not verified and therefore is not an association.

- Evidence — Service-authored verified link to an existing authorized target.
- Expected finding — warning unverified_external_link at the link fact
- Recovery — Verify the link through the trusted service path or treat the entry as a non-association.
- Trigger and contrast — `unverified_external_link_warned_as_non_association` / `verified_service_external_link_accepted`

## emenda.exam-record.whole_document_replacement

provider · proposed change · error

A proposed change carries full-document members instead of scoped additions and explicit corrections.

- Evidence — Scoped delta with recordContext, evidence and questions only.
- Expected finding — error whole_document_replacement at the change root
- Recovery — Submit only changed fields with supersedes paths; never replace the whole document.
- Trigger and contrast — `full_document_change_rejected` / `scoped_delta_change_accepted`

## emenda.exam-record.work_without_final_answer

provider · responsePosition · warning

response.state is no_final_answer with recorded process work.

- Evidence — Evidence for the process work and the absence of a final response.
- Expected finding — warning work_without_final_answer at the response state
- Recovery — Keep process and final answer separate; assess partial credit only on verified evidence.
- Trigger and contrast — `work_without_final_answer_warned` / `answered_with_final_answer_accepted`
