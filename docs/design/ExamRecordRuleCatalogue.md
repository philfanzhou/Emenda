# Exam record rule catalogue, coverage and score reconciliation

**Implemented design for formatVersion 1.** This document defines the versioned deterministic rule catalogue, shared validation checks, coverage computation and score reconciliation delivered by [E05 (#223)](https://github.com/philfanzhou/Emenda/issues/223). It is the normative authority for rule identifiers, finding shape, enforcement layers, fixture names, coverage mapping and score arithmetic. [ExamRecords.md](ExamRecords.md) defines the record body and evidence rules, and [ExamRecordIdentity.md](ExamRecordIdentity.md) defines identity, alignment, precedence and authority. Report validation in `src/Host/Services/Reports/ReportChecks.cs` stays separate; this catalogue never overloads `validate_exam_analysis`.

Scope boundary: the checks are deterministic and read-only. There is no image reading, model call, MCP tool descriptor, skill package, merge, storage change or change to existing exam, score, annotation, mistake, review, report or PDF behavior. A finding describes what must change or what stays visible; it never removes or rewrites a recorded fact. Merge and what enters the next snapshot remain owned by [E07 (#225)](https://github.com/philfanzhou/Emenda/issues/225).

## Catalogue identity

The catalogue is published from `ExamRecordRuleCatalogue` in `src/Host/Services/Records/ExamRecordRules.cs`.

| Property | Value |
| --- | --- |
| Catalogue format version | `1` |
| Catalogue version | `2026-12-28` |
| Rule identifier prefix | `emenda.exam-record.` |
| Rule identifier | `emenda.exam-record.<code>` — lower-case, dotted, stable and never reissued for another meaning |
| Canonical published JSON | `ExamRecordRuleCatalogue.Json` |
| Digest | `ExamRecordRuleCatalogue.Digest` = lower-case SHA-256 of the canonical body |
| Canonical body | `formatVersion`, `version` and the ordered `rules` array, without the `digest` member |
| Current digest | `125f62873d40461e9230e7ea901afb357610dd8d4924cd772f1b67ffcfebfc82` |

The published JSON uses camelCase members: `formatVersion`, `version`, `digest` and `rules`; each rule carries `id`, `code`, `scope`, `layer`, `severity`, `trigger`, `evidenceRequirement`, `repair`, `positiveFixture`, `negativeFixture` and `expectedFinding`. Rules are ordered by `id`. Changing the meaning of a published rule requires a new catalogue version and digest; a rule code is never silently redefined or reused.

A document records the catalogue applied at its last reconciliation in `rules.version` and `rules.digest`.

## Finding shape and outcomes

Every finding uses the versioned wire diagnostic shape shared with the Ruoyu.Study record contract:

| Member | Meaning |
| --- | --- |
| `code` | Stable finding code from this catalogue (lower-case snake case). |
| `severity` | `error` rejects or blocks; `warning` is an acceptable gap or unresolved detail; `info` is optional detail or a retained unknown. |
| `ruleId` | `emenda.exam-record.<code>`. |
| `ruleVersion` | Applied catalogue version. |
| `pointer` | RFC 6901 JSON Pointer to the scoped fact or field; delta pointers begin `/delta`. |
| `location` | Optional scoped location: `pageId`, `evidenceId`, nearest `container` identity and relative `field`. |
| `repair` | Safe remediation action from the catalogue. |
| `details` | Optional structured reason and values; never a replacement for the pointer. |

Outcomes are deterministic from the findings: any `error` yields `rejected` (`accepted = false`); otherwise any `warning` yields `accepted_with_gaps`; otherwise `info` findings or no findings yield `accepted`. Identical `code` and `pointer` hits are reported once; findings are sorted by pointer and code.

## Check ownership layers

Each rule declares the enforcement layer that owns the check:

| Layer | Meaning | Rules |
| --- | --- | --- |
| `schema` | Constraint structurally stated by [ExamRecords.v1.schema.json](ExamRecords.v1.schema.json); the validator repeats it to return a field-level finding and pointer for preview and save before merge. | `forbidden_identity_member`, `null_not_allowed_for_field`, `unknown_member_not_namespaced`, `coarse_locator_not_a_crop`, `correction_requires_supersedes`, `fact_evidence_required`, `unsupported_format_version` |
| `provider` | Deterministic provider check over the authorized snapshot, proposed change and supplied context. | Every catalogue rule not listed as `schema` or `agent`. |
| `agent` | Requires an agent to inspect the paper; the provider records the declared gap, never infers the missing capture. | `agent_inspection_required` |

The provider check service lives in `src/Host/Services/Records/`:

- `ExamRecordRules.cs` — catalogue definitions, codes, layers, digest and published JSON.
- `ExamRecordFindings.cs` — severity, outcome, finding, location, pending item, coverage slices, page inspection state and validation context types.
- `ExamRecordValidator.cs` and `ExamRecordValidator.Containers.cs` — structural walk, evidence, authority, range, alignment, lineage, delta and coverage checks.
- `ExamRecordCoverage.cs` — declared-inventory coverage computation.
- `ExamRecordReconciliation.cs` — score reconciliation.
- `ExamRecordJson.cs` — deterministic JSON pointer and fact helpers.

## Validation entry points and authorized context

`ExamRecordValidator` exposes four deterministic entry points:

| Method | Purpose |
| --- | --- |
| `Validate(baseline, proposed, context)` | Validate a complete proposed snapshot against an optional baseline. Returns findings, outcome, applied catalogue version and digest, computed coverage, score reconciliation and pending items. |
| `ValidateChange(baseline, change, context)` | Validate a scoped delta against a baseline. Only `recordContext`, `evidence` and `questions` are accepted; any other top-level member is `whole_document_replacement` at `/delta`. No coverage or reconciliation is returned for a delta. |
| `ComputeCoverage(snapshot, context)` | Compute the four independent declared-inventory coverage slices for a snapshot. |
| `Reconcile(snapshot)` | Compute deterministic score reconciliation for a snapshot. |

Checks that depend on the authorized snapshot read `ExamRecordValidationContext`. Every member is optional; an absent member means the dependent check cannot be evaluated and is skipped rather than assumed:

| Context member | Used for |
| --- | --- |
| `PageStates` | Observed page inspection state (`Checked`, `CheckedBlank`, `Unreadable`, `Inaccessible`, or absent `Unchecked`), keyed by page UUID; overrides citation-derived coverage. |
| `AuthorizedPages` | Authorized page baseline (source version and digest) for `stale_evidence`. |
| `AuthorizedRegions` | Authorized verified extraction regions (page and crop digest) for `stale_annotation`. |
| `AuthorizedExternalTargets` | Authorized `kind:targetId` external link targets for `foreign_reference`. |
| `AuthorizedPaperId` | Authorized paper identity; a `paper` external link to another paper is `foreign_reference`. |
| `ExpiredReferences` | Local references known to be expired from an earlier base or submission, for `expired_reference` on a delta. |

The delta path does not merge: E07 owns merge and the next snapshot. Delta validation performs scoped checks over the change and the authorized baseline, rejecting whole-document replacement, unknown or retired `stableId` values, expired references, unresolved-alignment blocking changes, stale lineage, invalid evidence, ranges, group membership and authority claims. Complete-snapshot validation additionally checks duplicate and retired `stableId` values, lineage against the baseline, unresolved-alignment resolution and correction paths against the baseline.

A baseline `stableId` reused on a container of another kind is rejected on both paths with the rule scoped to that path: `retired_stable_id` on a snapshot (scope `stableId`), where the identifier is reissued for another container, and `unknown_stable_id` with reason `container_kind_mismatch` on a change (scope `change.stableId`), where the supplied stable identifier does not name an existing container of the base revision of that kind.

The delta path does not validate response content against the cross-member rules. Complete-snapshot validation runs `ValidateResponse` and emits `response_state_conflict`, `missing_region_without_missing_evidence`, `missing_evidence`, `work_without_final_answer`, `answer_outside_box`, `pending_review`, `unknown_answer` and `agent_inspection_required`; a delta carries only changed members, its response facts are still validated for structure, evidence, authority and ranges, and the merged response object is owned by E07. Comparing response members against baseline state or against each other belongs to complete-snapshot validation, so a delta that carries a conflicting response combination is not rejected by those response-content rules until the merged snapshot is validated.

## Rule catalogue

The full trigger, evidence requirement, repair, expected finding, positive fixture and negative fixture of every rule are published in `ExamRecordRuleCatalogue.Json`. Each fixture name is implemented once in `src/Tests/Emenda.Service.Tests/ExamRecordFixtures.cs`; every rule's positive fixture must emit the rule with its severity, identifier, version, repair and pointer, and its negative fixture must be accepted without that finding.

| Code | Layer | Severity | Scope | Positive fixture | Negative fixture |
| --- | --- | --- | --- | --- | --- |
| `forbidden_identity_member` | schema | error | document | `identity_key_in_fact_rejected` | `valid_document_without_identity_keys` |
| `null_not_allowed_for_field` | schema | error | document | `null_final_answer_rejected` | `explicit_guidance_null_allowed` |
| `unknown_member_not_namespaced` | schema | error | document | `top_level_custom_field_rejected` | `namespaced_extension_accepted` |
| `coarse_locator_not_a_crop` | schema | error | evidence.locator | `coarse_region_with_region_id_rejected` | `valid_coarse_region_accepted` |
| `correction_requires_supersedes` | schema | error | fact | `correction_without_supersedes_rejected` | `correction_with_supersedes_accepted` |
| `fact_evidence_required` | schema | error | fact | `transcription_without_evidence_rejected` | `derivation_with_empty_evidence_accepted` |
| `unsupported_format_version` | schema | error | document.formatVersion | `format_version_two_rejected` | `format_version_one_accepted` |
| `invalid_image_reference` | provider | error | response.images | `image_reference_data_url_rejected` | `opaque_image_reference_accepted` |
| `invalid_evidence` | provider | error | source.evidence | `evidence_missing_source_digest_rejected` | `complete_evidence_descriptor_accepted` |
| `dangling_evidence_reference` | provider | error | fact.evidence | `dangling_evidence_reference_rejected` | `resolved_evidence_reference_accepted` |
| `stale_evidence` | provider | error | source.evidence | `stale_evidence_digest_rejected` | `fresh_evidence_matches_page_accepted` |
| `stale_annotation` | provider | error | source.evidence.locator | `stale_annotation_crop_digest_rejected` | `current_annotation_crop_accepted` |
| `foreign_reference` | provider | error | references | `cross_paper_evidence_page_rejected` | `same_paper_evidence_page_accepted` |
| `invalid_range` | provider | error | evidence.region and score values | `region_outside_page_bounds_rejected` | `valid_region_and_score_ranges_accepted` |
| `invalid_alignment` | provider | error | container.unresolvedAlignment | `dangling_alignment_candidate_rejected` | `existing_alignment_candidates_accepted` |
| `false_confirmation` | provider | error | fact.origin and actor | `agent_human_confirmation_rejected` | `teacher_human_confirmation_accepted` |
| `false_certainty` | provider | error | response and fact.status | `verified_answer_while_ambiguous_rejected` | `verified_answer_with_clear_uncertainty_accepted` |
| `uncertain_mark` | provider | warning | mark, sharedMark and scoreGroup | `unverified_mark_value_warned` | `verified_mark_value_accepted` |
| `missing_region_without_missing_evidence` | provider | error | responsePosition | `missing_region_without_missing_evidence_rejected` | `missing_region_with_missing_evidence_accepted` |
| `response_state_conflict` | provider | error | responsePosition | `blank_answer_line_with_text_rejected` | `blank_answer_line_with_full_credit_accepted` |
| `missing_evidence` | provider | warning | responsePosition | `missing_region_gap_visible_warned` | `blank_answer_line_with_full_credit_no_gap` |
| `work_without_final_answer` | provider | warning | responsePosition | `work_without_final_answer_warned` | `answered_with_final_answer_accepted` |
| `answer_outside_box` | provider | warning | responsePosition | `answer_outside_box_warned` | `answered_in_box_accepted` |
| `pending_review` | provider | warning | fact and unresolvedAlignment | `pending_reading_warned` | `resolved_reading_accepted` |
| `unknown_answer` | provider | info | responsePosition | `answered_without_final_answer_unknown` | `answered_with_final_answer_known` |
| `unknown_help` | provider | info | source.recordContext | `omitted_help_remains_unknown` | `explicit_help_and_attempt_count_accepted` |
| `unknown_activity_context` | provider | info | source.recordContext and source.times | `omitted_independence_remains_unknown` | `known_activity_context_accepted` |
| `agent_inspection_required` | agent | info | declaredInventory | `declared_uncaptured_position_requires_inspection` | `captured_position_needs_no_inspection` |
| `dangling_group_member` | provider | error | sharedMark.appliesTo and scoreGroup.members | `dangling_score_group_member_rejected` | `resolvable_group_members_accepted` |
| `duplicate_member` | provider | error | sharedMark.appliesTo and scoreGroup.members | `duplicate_score_group_member_rejected` | `distinct_group_members_accepted` |
| `shared_mark_cardinality` | provider | warning | sharedMark | `single_member_shared_mark_warned` | `shared_mark_across_two_blanks_accepted` |
| `duplicate_group` | provider | error | scoreGroups | `repeated_scoring_within_same_basis_rejected` | `shared_mark_across_two_blanks_counted_once` |
| `control_score_reuse` | provider | error | scoreGroups | `control_total_reused_in_reconstructed_group_rejected` | `control_total_with_direct_and_one_residual_group_accepted` |
| `score_mismatch` | provider | warning | scoreGroup | `reconstructed_group_declared_value_mismatch_warned` | `reconstructed_group_matches_member_sum_accepted` |
| `score_basis_missing` | provider | warning | scoreGroup | `score_group_without_basis_warned` | `score_group_with_basis_accepted` |
| `score_incomplete` | provider | warning | scoreGroup | `score_group_without_earned_warned` | `score_group_with_earned_and_maximum_accepted` |
| `estimated_score` | provider | info | mark, sharedMark and scoreGroup | `estimated_score_kept_separate_info` | `recorded_score_no_estimate_info` |
| `duplicate_local_id` | provider | error | question local references | `duplicate_position_ref_rejected` | `unique_local_references_accepted` |
| `duplicate_stable_id` | provider | error | stableId | `duplicate_stable_id_rejected` | `distinct_stable_ids_accepted` |
| `retired_stable_id` | provider | error | stableId | `reissued_predecessor_stable_id_rejected` | `new_stable_id_with_lineage_accepted` |
| `unknown_stable_id` | provider | error | change.stableId | `unknown_stable_id_in_change_rejected` | `existing_base_stable_id_in_change_accepted` |
| `expired_reference` | provider | error | change.references | `expired_reference_in_change_rejected` | `current_reference_in_change_accepted` |
| `stale_lineage` | provider | error | container.lineage | `split_with_reused_evidence_rejected` | `verified_split_with_fresh_crops_accepted` |
| `unresolved_alignment_blocks_scope` | provider | error | unresolvedAlignment scope | `mark_change_on_unresolved_scope_blocked` | `unverified_observation_on_unresolved_scope_allowed` |
| `invalid_correction` | provider | error | correction fact | `correction_path_missing_in_base_rejected` | `correction_path_resolves_in_base_accepted` |
| `unverified_external_link` | provider | warning | container.externalLinks | `unverified_external_link_warned_as_non_association` | `verified_service_external_link_accepted` |
| `incomplete_coverage` | provider | warning | coverage | `partial_declared_inventory_incomplete_coverage_warned` | `complete_declared_inventory_accepted` |
| `coverage_total_mismatch` | provider | error | coverage | `coverage_total_exceeds_declared_containers_rejected` | `coverage_totals_equal_declared_containers_accepted` |
| `coverage_gap_mismatch` | provider | warning | coverage | `coverage_gap_summary_mismatch_warned` | `coverage_gap_summary_consistent_accepted` |
| `whole_document_replacement` | provider | error | proposed change | `full_document_change_rejected` | `scoped_delta_change_accepted` |

## Coverage computation

Coverage is computed only over the **declared inventory** of the body: `basis = "declared_inventory"`. Totals equal the declared containers, never a default, estimate or predecessor retained only in history. The four slices are independent and are never collapsed into one percentage.

| Slice | Denominator | Covered | Gaps |
| --- | --- | --- | --- |
| `pages` | Entries in `pages`. | Page state `Checked`. State comes from `context.PageStates` when supplied for that page UUID; otherwise `Checked` when a `source.evidence[]` descriptor cites the page; otherwise `Unchecked`. | `unchecked`, `unreadable`, `inaccessible`, `checked_blank`. |
| `questions` | Question containers in `questions`. | At least one captured fact on the question, its subparts or its positions: a present section, printed number/path, statement, reference answer or maximum score, non-empty marking, shared marks, score groups or observations, or a position with a non-empty `response` object or marking/observations. | `pending_review` when the question carries `unresolvedAlignment`; otherwise `unchecked`. |
| `answerAreas` | Response-position containers across questions and their subparts. | A present response with no gap condition; `blank_answer_line` is an observed state and is covered unless another gap condition applies. | `missing_region` (state `missing_answer_region` or missing `missing_region`), `unreadable`, `inaccessible` (missing `missing_page`), `pending_review` (state `pending`, missing `pending_review` or uncertainty `competing_readings`), `unchecked` (missing `unchecked`), or absent/empty response (`pending_review` with unresolved alignment, else `unchecked`). |
| `evaluation` | The same response-position containers. | A captured position with a mark, shared mark or score-group membership, or an `unscored` paper. | Captured position without evaluation: `missing_region` when the region/page is missing, otherwise `pending_review`; unresolved alignment, pending state/evidence or competing readings are `pending_review`; unreadable is `unreadable`; uncaptured positions are `pending_review` with unresolved alignment, else `unchecked`. |

An `unresolvedAlignment` on a question or subpart inherits to its descendant response positions for the `answerAreas` and `evaluation` slices: an uncaptured descendant reports `pending_review` rather than `unchecked`, and a captured descendant reports `pending_review` in `evaluation` rather than covered, consistent with the descendant blocking scope in [ExamRecordIdentity.md](ExamRecordIdentity.md).

Because the slices are separate, full page inspection can coexist with partial answer-area coverage: every page can be `Checked` while some response positions remain `missing_region` or `unchecked`.

Coverage findings compare the declared `coverage` summary with the computed slices:

- `coverage_total_mismatch` (error) when a slice total differs from the declared inventory total, or when `coverage` or a slice is missing.
- `coverage_gap_mismatch` (warning) when the declared `covered` or gap counts differ from the computed slice.
- `incomplete_coverage` (warning) for each slice with one or more gaps, keeping the gap visible without rejecting a partial capture.

Unchecked, checked blank, unreadable and inaccessible page states remain distinct gap kinds; none becomes a covered page except `Checked`. Undiscovered items remain unknown and are never inferred or counted.

## Score reconciliation

Reconciliation is computed per question, per section (`paperSection`) and overall, and section and overall totals are never conflated. `scoreGroups`, `sharedMarks` and position marks are read deterministically; a shared mark is counted once.

**Basis separation.** `recorded`, `direct`, `reconstructed` and `estimated` bases are reported separately in `ByBasis` and are never merged. Only `recorded`, `direct` and `reconstructed` groups can contribute to the official question total; `estimated` and unknown bases never become the official score, and an estimated score is reported as `info estimated_score`. Unscored papers and questions yield `null` earned and maximum values, never zero.

**Declared values of an explicit score group.** A score group that declares both `earned` and `maximum` is compared with the sum of its member marks. Its declared value is reported under the group's own basis in `ByBasis`, and the member marks are inputs to the computed sum. A score group that omits `earned` or `maximum` falls back only to member marks and shared marks of the group's own basis; a member of another basis is never absorbed, relabelled or counted as that group's value. Other-basis members are reported in their own `ByBasis` entry with the normal rules for their basis, and `score_mismatch` compares only a declared field that differs from the computed sum, never merely because a declared field is absent. The omitted declared value leaves the group incomplete on that basis and keeps `score_incomplete` visible.

When a group that omits `earned` or `maximum` has members spanning more than one basis, the group stays unresolved and incomplete, even when the other declared field is present: a declared value is never used as that group's value because it would absorb another basis. Each member mark is reported in its own basis in `ByBasis` and, for `recorded`, `direct` and `reconstructed` only, contributes once to the official total without relabelling or double-counting. The group's own-basis positions contribute under the group basis, while other-basis members appear in synthetic `(marks:<basis>)` groups; the synthetic contribution is incomplete because the declaration is unresolved. The official basis is `mixed` when more than one basis contributes and `complete` stays `false`; `score_incomplete` remains visible and no spurious `score_mismatch` is emitted.

**Ungrouped marks and shared marks.** Position marks and shared marks not owned by any explicit score group are contributions too: whether or not another explicit group exists, each is grouped by its declared `basis` into a synthetic `(marks:<basis>)` group (or `(marks)` when there is no explicit group and one basis) and keeps its value, maximum and scored positions. A shared mark is counted once regardless of how many positions `appliesTo` names. Only `recorded`, `direct` and `reconstructed` synthetic groups count toward the official total; estimated and unknown never do, and no contribution is dropped or counted twice. Marks owned by an explicit group are its inputs; a group that omits a declared value owns only its own-basis member marks, and any duplicate member is reported as `duplicate_member` and never counted twice.

**One count per shared mark.** A shared mark's `appliesTo` positions are its scored positions; its value and maximum are counted once for the shared mark, never once per member. Repeated scoring of one position within the same basis is rejected as `duplicate_group`; a group whose member must exist is checked as `dangling_group_member`; repeated members are `duplicate_member`.

**Recorded control total and derived residual.** A recorded control group (`basis = recorded`) reconciles the directly scored positions it contains against its declared control total:

1. Direct positions are those with `direct` marks or shared marks inside the control membership. Direct earned and maximum are summed once.
2. Positions in the control membership that are not directly scored form the residual group `<controlId>.residual` with basis `reconstructed`, declared/computed earned `control earned - direct earned` and declared/computed maximum `control maximum - direct maximum`.
3. The derived residual has `countsTowardQuestionTotal = false`, `derivedFromControlTotal = true` and `independentCorroboration = false`. The control total is counted once as `recorded` and is never added again; the residual does not claim independent corroboration of the control.
4. If the control membership has no direct positions, its declared value is compared with the ordinary member sum (`recorded_control_member_sum`); if the control has direct positions but no non-negative residual, a `score_mismatch` warning keeps the mismatch visible and the direct contribution stays reported in `ByBasis` (incomplete when its maximum is unknown). When every member is directly scored and matches the control total, the direct contribution is still reported as a synthetic `<controlId>.direct` group and a `direct` `ByBasis` entry; it is informational (`countsTowardQuestionTotal = false`) because the recorded control total is the official value.
5. Reusing a recorded control total as the value and membership of another group is rejected as `control_score_reuse`.

**Estimated and unknown members.** An `estimated` or `unknown` basis member mark inside any group — a fully declared score group, a recorded control or any other group — stays visible in `Groups` and in `ByBasis` under its own basis with `countsTowardQuestionTotal = false`. It never contributes to an official total, to a synthetic official-basis group or to a group's official value. The declared value of a fully declared group remains the official contribution under the group basis, and the `score_mismatch` comparison still uses all member marks, so a declared value that already accounts for estimated or unknown members is not spuriously flagged. A recorded control keeps its official-basis membership, including non-direct official-basis marks that remain computed-sum inputs of the control; its estimated and unknown members follow the visibility rule above.

**Cross-basis overlap on one scored position.** When groups of different bases cover the same scored position, official counting keeps the per-position precedence `recorded > direct > reconstructed` and counts the highest-precedence group once. Every contribution stays visible in `Groups` and `ByBasis`, and an overlapped lower-precedence group keeps `countsTowardQuestionTotal = false`. Overlap is a reconciliation fact and adds no rule code.

**Recorded control mismatch or negative residual.** When a recorded control has direct positions and its direct sum differs from the declared total, or the derived residual would be negative, the control's declared total remains the official value, `score_mismatch` stays visible, and the other contribution stays visible in `ByBasis` (incomplete when its maximum is unknown). When a recorded control has no direct positions, its declared value is compared with the ordinary member sum including every member mark.

**Unscored papers and questions.** An unscored paper or question that carries marks keeps every contribution visible in `Groups` and `ByBasis` with `countsTowardQuestionTotal = false`; synthetic `(marks:<basis>)` groups are still formed by declared basis, and official `earned` and `maximum` stay `null`, never zero.

**Acceptance case.** Five direct positions worth `1/5` inside a six-position membership under a `9/13` recorded control total derive one residual group for the remaining position:

- Direct contribution: `1/5` (counted once; the shared mark across the five positions is not multiplied by five).
- Residual: `9 - 1 = 8` earned and `13 - 5 = 8` maximum, basis `reconstructed`, `derivedFromControlTotal = true`, `independentCorroboration = false`.
- Official question total: `recorded` control `9/13` counted once, never `9 + 8`; separate basis totals are recorded `9/13`, direct `1/5` and reconstructed `8/8`.

**Other reconciliation checks.** A reconstructed group whose declared value differs from its member sum emits `score_mismatch` (warning). Missing basis emits `score_basis_missing` (warning); missing earned or maximum emits `score_incomplete` (warning); unverified marks, shared marks or score facts emit `uncertain_mark` (warning). A score is never inferred from a count of marks: four zero-valued marks of maximum one produce `0/4`, not `4/4`.

## Acceptance traceability (#223)

| Acceptance criterion | Rules and implementation | Focused tests |
| --- | --- | --- |
| Reject cross-paper references, fabricated authority, invalid ranges, dangling group members and repeated scoring within one basis; findings carry stable codes, severity, locations and remediation. | `foreign_reference`, `false_confirmation`, `invalid_range`, `dangling_group_member`, `duplicate_group`; finding shape in `ExamRecordFinding`. | Every rule positive/negative pair; `UnresolvedAlignmentBlocksDeltaMarkWithWireFindingShape` asserts the wire diagnostic fields. |
| Compute page, question, answer-area and evaluation coverage separately; distinguish unchecked, checked blank, unreadable and inaccessible pages; declare inventory basis. | `ExamRecordCoverageAnalyzer`; `coverage_total_mismatch`, `coverage_gap_mismatch`, `incomplete_coverage`. | `CleanDocumentProducesNoFindings`, `CoverageKeepsSlicesSeparateAndAllowsFullPagesWithPartialAnswerAreas`, `CoverageDistinguishesUncheckedCheckedBlankUnreadableAndInaccessiblePages`. |
| Count a shared mark once; separate recorded, direct, reconstructed and estimated; derive one `8/8` residual from a `9/13` control and five direct positions worth `1/5`; never add control again or claim corroboration. | `ExamRecordScoreAnalyzer`; `control_score_reuse`, `duplicate_group`, `score_mismatch`, `estimated_score`. | `AcceptanceCaseDerivesOneResidualGroupWithoutAddingControlAgain`, `EstimatedScoreStaysSeparateAndNeverBecomesTheOfficialTotal`, `ScoreIsNeverInferredFromMarkCount`. |
| Preserve missing evidence, pending judgments and score mismatches as visible gaps; reject unsupported certainty; verify unscored and partial papers and reconcile sections and overall separately. | `missing_evidence`, `pending_review`, `score_mismatch`, `false_certainty`, `uncertain_mark`; pending items and coverage gaps. | `UnscoredPaperIsValidAndDoesNotReportZeroScore`, `PartialPaperReconcilesSectionsAndOverallSeparately`, `CoverageKeepsSlicesSeparateAndAllowsFullPagesWithPartialAnswerAreas`. |
| Give each critical rule a stable ID, scope, evidence requirement, positive and negative fixture, severity and expected finding; include missing region versus blank line, work without final response, out-of-box writing, control reuse, one mark across two blanks. | Published catalogue JSON and the rule table above; fixture builder in `ExamRecordFixtures.cs`. | `CatalogueIsVersionedStableAndSelfDescribing`, `CatalogueRuleHasPositiveAndNegativeFixtures` for every rule code. |
| Demonstrate full page inspection coexisting with partial answer-area coverage; retain unknown independence, timing or answer; never promote an agent's unsupported human-confirmation claim or infer a score from mark count. | `unknown_help`, `unknown_activity_context`, `unknown_answer`, `false_confirmation`, `agent_inspection_required`; coverage slice separation. | `CoverageKeepsSlicesSeparateAndAllowsFullPagesWithPartialAnswerAreas`, `UnknownContextAndAnswerStayUnknownWithoutInference`, `ScoreIsNeverInferredFromMarkCount`. |

## Verification

Run the focused tests from the repository root:

```powershell
dotnet build src/Emenda.sln -c Release --nologo
dotnet test src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~ExamRecordValidationTests"
```

The tests cover every catalogue rule with a positive and a negative fixture and assert that the published digest is recomputable from the canonical body. Fixtures are synthetic only and contain no real student material, names, identifiers or private paths. No persistence is involved, so no PostgreSQL suite is added and `ci.yml` is unchanged.
