# Private exam records and evidence rules

**Target specification, not a released contract.** This document specifies formatVersion 1 of the private exam record body and its evidence rules. [Provider operations and skills](../Integration/ExamAnalysisProvider.md) describe agent access, the [exam analysis design](ExamAnalysis.md) defines the predecessor report workflow, and the [cross-repository tracker](https://gitee.com/philfanzhou/Ruoyu.Study/issues/IL6F9R) coordinates the phased implementation. No production route, migration, MCP descriptor or skill package is changed by this specification.

## Optional service projections

Format 1 permits the following service-owned extension members. Callers submit the corresponding delta using existing read, validate and save grants. Direct extension writes remain forbidden.

- `emenda.locations` maps a matched stable ID to purpose and sorted descriptor IDs. Submit `locations` as an array of local target, purpose and evidence IDs. Existing citations remain immutable. The same target and purpose accept one entry per delta. Response and prompt locations must stay inside the original fact evidence where present. An upright normalized region identifies a position for comparison. Only an authorized verified crop establishes crop identity.
- `emenda.scoring-rules` preserves resolved [unit and subtotal evidence](ScoreNormalization.md). Generated groups use the ordinary reconciliation path. The provenance index contributes no credit.
- `emenda.candidate-scopes` preserves the [question and position scope](CandidateRecordScopes.md) for a service-resolved business item. Links retain their lifecycle in the record. A scope alone cannot establish a current link.

Preview and summary include `locationReview` with levels, flagged count and up to 64 ordered tasks. Inspect the pinned questions view for scoped task details, locations, scoring rules and candidate scopes. Resolve source drift against the current baseline separately. Older snapshots remain unchanged. Use the [synthetic payload](../../src/Host/Mcp/Skills/emenda-exam-records/references/capture.md#locations-and-marks) for wire examples.

## Scope, authority and non-goals

One body is one complete, independently readable snapshot of one learner's archived exam and any partial capture of it. Learner and exam identity are not members of the body: they are the constrained archive scope of the storage row owned by [E03 (#221)](https://github.com/philfanzhou/Emenda/issues/221). Identity, verified references and authoritative state are supplied by the service only.

The body never contains learner, caller or actor identity supplied by a client. Keep it free of the identity keys that the gateway rejects in nested payloads: `actor`, `actorId`, `teacherId`, `reviewerId`, `accountId`, `student`, `studentId`, `learner`, `learnerId`, `grantId`, `caller`, `examId`, `subject`, `subjectId`, `operation`. Fact provenance records a service-supplied opaque actor reference in `recordedBy`; it is populated from the trusted request context and is never selected by a client.

**Authority boundaries.**

- [`ExamRecords.v1.schema.json`](ExamRecords.v1.schema.json) is the structural authority for the JSON body. This prose field dictionary is the semantic authority. Where the two differ, this document states the intended meaning and the schema must be corrected before release.
- [E02 (#220)](https://github.com/philfanzhou/Emenda/issues/220) owns stable question and response-position identity, temporary references, alignment, precedence, lineage and the field-level authority matrix. This document defines the container shape and the independence of those containers, and carries the optional, additive identity and lineage members under [Additive identity and lineage members](#additive-identity-and-lineage-members-220).
- [E05 (#223)](https://github.com/philfanzhou/Emenda/issues/223) owns the versioned rule catalog, validation findings, coverage computation and score reconciliation, defined in [ExamRecordRuleCatalogue.md](ExamRecordRuleCatalogue.md). This document records that findings reference a versioned catalog and that a document records the catalog version and digest applied at its last reconciliation.
- [E07 (#225)](https://github.com/philfanzhou/Emenda/issues/225) owns merge, lossless incremental edits and confirmation enforcement. [E08 (#226)](https://github.com/philfanzhou/Emenda/issues/226) owns revision-pinned reads. [E15 (#233)](https://github.com/philfanzhou/Emenda/issues/233) owns regression fixtures.

**Non-goals.** No AI Tutor, model service, model-specific behavior, per-item user confirmation form, diagnosis, recommendation or scheduling. No change to existing exam, score, annotation, mistake, review, report or PDF behavior. Examples are synthetic or irreversibly de-identified only; never real student material, names, identifiers or private paths. The planning dimensions used by E15 fixtures (for example 13 and 11 pages, 37 and 19 questions, 60 response positions per paper) are illustration only and never format limits or business rules.

## Document model and distinct concepts

Keep four concepts distinct. A business revision number is a storage column owned by E03 and must not be duplicated into the body.

| Concept | Where it lives | Meaning |
| --- | --- | --- |
| Document format | `formatVersion` in the body | Structure and meaning of the JSON body. Currently `1`. An incompatible meaning change requires a new `formatVersion`. |
| Rule catalog | `rules.version` and `rules.digest` in the body | Version and SHA-256 digest of the deterministic rule catalog applied at the last reconciliation. |
| Guidance package | optional `guidance` with `name`, `version` and `digest` | Skill or guidance package applied when the snapshot was authored. It never overrides the recorded facts. |
| Business revision | storage row column | Monotonic revision identity, request key and digest, actor, format and creation time outside the body, stored by [E03](../database/paper-record-revision.md). |

### Value semantics

Use five distinct states consistently. A missing value never silently becomes a default.

| State | Representation | Meaning and examples |
| --- | --- | --- |
| Required | Member is listed as required in the schema | Always present, such as `formatVersion`, `rules`, `source`, `coverage`, `pages`, `questions` and fact envelope members in `$defs.fact`. |
| Optional | Member may be omitted | Omission means unknown or not recorded. This is never a default: an omitted `attemptCount` is unknown, not `1`; an omitted `help` is unknown, not `none`. |
| Absent (unknown) | Member omitted | The value has not been established or recorded. An absent `finalAnswer` does not assert that no answer was written; use `response.state` for observed absence. |
| `null` | Explicit JSON null | Explicitly none, only where this dictionary allows it. In `formatVersion` 1 null is allowed only for top-level `guidance`, meaning no guidance package was applied. Nowhere else is null a substitute for absent or for an observed absence. |
| Explicit zero, empty or false | Present value `0`, `""`, `[]` or `false` | A real observation, such as a recorded zero mark, an empty list of missing evidence or a checked response containing no images. |

A recorded zero score is not missing data. A blank answer line is an explicit response state, not null. An empty `missingEvidence` array is a checked assertion that no evidence is missing; omitting the member leaves that assertion unrecorded.

A coverage denominator (`total`) is never a default or an estimate: it is derived from the declared containers in the body, and nothing is counted without a container.

## Top-level field dictionary

| Member | Required | Type | Meaning |
| --- | --- | --- | --- |
| `formatVersion` | yes | integer constant `1` | Document format version. |
| `rules` | yes | object | `version` (1–128 characters) and `digest` (lower-case SHA-256 hex) of the rule catalog applied at the last reconciliation. |
| `guidance` | no | object or `null` | When present as an object: `name`, `version` and `digest` of the guidance or skill package applied. Omitted means guidance provenance is unknown or not recorded; `null` means explicitly none was applied. |
| `source` | yes | object | Record context, optional separate times and the evidence descriptor list. |
| `coverage` | yes | object | Deterministic coverage summary over the declared inventory: the containers declared in this body. |
| `pages` | yes | array | Declared archive pages in archive order. At least one page. |
| `questions` | yes | array | Questions, subparts, response positions, marking, reference answers, observations and scoring containers. May be empty when no question has been captured yet. |
| `extensions` | no | object | Namespaced extension content; never interpreted by formatVersion 1 readers. Keys must be lowercase namespaced identifiers containing a dot, for example `vendor.example`. |

### source

`source` has required `recordContext` and `evidence`, and optional `times`.

#### source.recordContext

Every member is a fact envelope (see [Fact provenance envelope](#fact-provenance-envelope)) and every member is optional. An omitted member is unknown. Unknown help is distinct from explicit `help.value = "none"`. A missing `attemptCount` never defaults to one.

| Member | Fact value | Meaning |
| --- | --- | --- |
| `stage` | `formal_exam`, `mock_exam`, `practice`, `retake`, `other` | Activity setting recorded for the archived exam. |
| `independence` | `independent`, `assisted`, `supervised`, `other` | Whether the learner worked independently or with assistance or supervision. |
| `help` | `none`, `hint`, `partial_solution`, `full_solution`, `other` | Help available during the activity. Explicit `none` is a recorded absence of help; omission is unknown. |
| `attemptCount` | integer ≥ 1 | Number of evidenced learner attempts. Omitted is unknown and never defaults to `1`. |
| `performanceTime` | `{seconds: integer ≥ 0, precision: exact \| rounded \| approximate}` | Actual work time with its precision. This is the actual work time, kept separate from all other times. |
| `reviewOrigin` | `teacher`, `school`, `learner`, `agent`, `service`, `other` | Origin of the current review state. |
| `markOrigin` | `teacher`, `school`, `learner`, `agent`, `none`, `other` | Origin of marks on the paper. Explicit `none` is a recorded unmarked paper. |
| `scoreStatus` | `recorded`, `provisional`, `unscored`, `pending`, `other` | Status of the score for this snapshot. `unscored` means no score has been awarded, not zero. |
| `confirmationScope` | `none`, `selected_facts`, `full_record`, `other` | Scope of human confirmation recorded for this snapshot. Per-fact confirmation remains in each fact's provenance. |

#### source.times

Keep separate times distinct. All are service-recorded metadata, not substitutes for each other.

| Member | Type | Meaning |
| --- | --- | --- |
| `times.examDate` | date `YYYY-MM-DD` | Date the exam was taken. Never inferred from upload or persistence time. |
| `recordContext.performanceTime` | fact duration with precision | Actual work time. |
| `times.markingTime` | date-time | When the paper was marked. |
| `times.analysisTime` | date-time | When analysis or reconciliation was performed. |
| `times.persistenceTime` | date-time | When the snapshot was persisted. The snapshot assembler records this member in the body; the storage boundary stores the body verbatim without rewriting it and records the row creation time in `created_at` from the database clock. Making the assembled value agree with that row creation time is the assembler's obligation, which this boundary does not enforce. A client never supplies it. |

#### source.evidence

Evidence descriptors are referenced by facts through their `id`. They hold archived page identity, source version and digest, and a locator. See [Evidence and locators](#evidence-and-locators).

### coverage

`coverage` records four independent slices: `pages`, `questions`, `answerAreas` and `evaluation`. Each slice has `total`, `covered` and `gaps`. A gap has a `kind` from `unchecked`, `checked_blank`, `unreadable`, `inaccessible`, `missing_region`, `unavailable`, `pending_review` or `unsupported`, plus a positive `count` and optional `note`.

**Declared inventory.** The declared inventory is the set of containers in the body itself:

- `coverage.pages.total` equals the number of entries in `pages`.
- `coverage.questions.total` equals the number of question containers in `questions`.
- `coverage.answerAreas.total` equals the total number of response-position containers across questions and their subparts.
- `coverage.evaluation.total` equals the response-position containers of the declared inventory, is never invented and never exceeds the declared containers.

An item known to exist but not yet captured must still be declared as a container: a question container with no captured facts, or a response position whose `response` object carries no captured members. Nothing may be counted in a denominator without a container. A declared inventory is not a claim that no other item exists: undiscovered items stay unknown, are not counted and must not be inferred.

`total` is a denominator derived from the declared containers, never a default or an estimate. `basis` is `declared_inventory` in formatVersion 1: an independent inventory is not declared in formatVersion 1 and would require an additive change before it could be used as a denominator; every total equals its declared containers, and coverage describes the declared inventory only and never claims completeness beyond it. Coverage is computed under the applied rule catalog as defined in [ExamRecordRuleCatalogue.md](ExamRecordRuleCatalogue.md); which state maps to each slice and how coverage is reconciled are specified there. Full page inspection may coexist with partial answer-area coverage; the four slices are never collapsed into one percentage.

### pages

Each declared archive page has:

- `pageId`: archived page UUID supplied by the service.
- `order`: one-based archive order.
- `digest`: lower-case SHA-256 hex of the archived page source.
- optional `sourceVersion`: service-supplied version identifier of the page source.
- optional `role`: `question`, `answer_card`, `mixed` or `other`; absent means unknown.
- optional `width` and `height` in displayed pixels.

Archived page identity is not an extraction-region identity. A page identifier never identifies a crop or region.

### questions, subparts and response positions

`questions` is an array of question containers. Each question has a local `ref` (the schema pattern is structural; matching, renumbering and stable identity rules belong to E02) and may carry:

- `paperSection`, `printedNumber`, `statement`, `referenceAnswer` and `maximumScore` facts.
- `responsePositions`: response positions at question level.
- `subparts`: subpart containers, each with `ref`, optional `printedPath`, `statement`, `referenceAnswer`, `maximumScore`, its own `responsePositions`, `originalMarking`, `reviewMarking` and `observations`.
- question-level `originalMarking`, `reviewMarking`, `sharedMarks`, `scoreGroups` and `observations`.

A response position has `ref`, optional `printedLabel`, required `response`, and optional `originalMarking`, `reviewMarking` and `observations`. Reference answers, original marking, later review, observations, shared marks and score groups are independent of each other and of the response. None overwrites another.

#### Response content

The `response` object keeps each component independently. Every member is optional; omitted means unknown or not transcribed.

| Member | Fact value | Meaning |
| --- | --- | --- |
| `state` | `answered`, `blank_answer_line`, `no_final_answer`, `missing_answer_region`, `unreadable`, `answer_outside_box`, `pending`, `other` | Observed disposition of the response. Observed absence uses an explicit state and never relies on `null`. |
| `verbatimText` | string | Verbatim transcription, preserving signs, units, case and notation. |
| `normalizedText` | string | Deterministic normalized form derived from verbatim text; it never replaces the verbatim text. |
| `process` | string | Working or process shown on the page. Work may exist without a final answer (`state = "no_final_answer"`). |
| `finalAnswer` | string | Final answer text, kept separate from working. |
| `marginNote` | string | Note written in the margin by the learner or marker as transcribed, distinguished by provenance. |
| `images` | array of image references | References and digests only: `ref` (opaque private service handle), `digest`, `mediaType` (`image/jpeg` or `image/png`), optional `evidence` and `description`. No inline binary, data URL or remote URL. An empty array is an explicit checked observation of no images; omission is unrecorded. |
| `uncertainty` | `none`, `illegible`, `ambiguous`, `competing_readings`, `incomplete` | Uncertainty state for this response position. Explicit `none` is a checked clear reading. |
| `uncertaintyNote` | string | Short explanation of the uncertainty. |
| `missingEvidence` | array of fact envelopes with value `missing_page`, `missing_region`, `unreadable`, `unchecked`, `pending_review` or `other` | Gaps specific to this position, with provenance and optional note. |

A blank answer line with full original credit is represented by `state = "blank_answer_line"` together with the original mark; the two facts coexist. A missing answer region with zero credit is represented by `state = "missing_answer_region"`, a `missingEvidence` entry and an explicit `0` mark value; the zero is a recorded observation, not missing data.

#### Marking, shared marks and score groups

- `originalMarking` arrays hold marks awarded on the original paper.
- `reviewMarking` arrays hold later review marks independently of the original marking. A later review never deletes the original mark.
- A **mark** has required `id` and `value` (fact number; zero and negative deductions are recorded values, never defaults), and optional `maximum` (fact number), `basis` (`recorded`, `direct`, `reconstructed`, `estimated`) and `notation` (verbatim symbol or notation such as `✓` or `-1`).
- A **shared mark** has required `id`, `value` and `appliesTo`, and optional `maximum`, `basis` and `notation`, like a mark: `appliesTo` is one or more response position refs within the owning question that share the mark. One shared mark across two blanks is counted once according to the reconciliation rules in [ExamRecordRuleCatalogue.md](ExamRecordRuleCatalogue.md), not duplicated per member.
- A **score group** has `id`, `members` (response position or shared mark refs within the owning question) and optional `earned`, `maximum` and `basis`. Recorded, direct, reconstructed and estimated bases stay separate; a recorded control total reconciles its direct positions and derives at most one residual group as defined in [ExamRecordRuleCatalogue.md](ExamRecordRuleCatalogue.md).
- An **observation** has `id`, `text` (fact string) and optional `kind` (`strength`, `gap`, `error`, `note`, `other`). It is preserved independently of marks and response text.

#### Additive identity and lineage members (#220)

[E02 (#220)](https://github.com/philfanzhou/Emenda/issues/220) owns stable identity, alignment, precedence and lineage. Every authored container in formatVersion 1 is closed (`additionalProperties: false`) except the intentionally open namespaced `extensions` object. E02 adds optional, additive members for stable identity, predecessor and lineage links, unresolved alignment and verified external links to the question, subpart, response-position, shared-mark and score-group containers. Such additive optional members are compatible inside formatVersion 1 and require a schema update in the same change that introduces them; the members are in the schema and their normative rules are in [ExamRecordIdentity.md](ExamRecordIdentity.md). Omitting `stableId`, `lineage` or `unresolvedAlignment` leaves that identity, lineage or alignment unknown and never inferred. Omitting `externalLinks` means no link is recorded, not that links are unknown; no reader may infer an omitted member. Unknown members already present in a stored snapshot are still preserved verbatim, as [Compatibility and evolution](#compatibility-and-evolution) states.

## Fact provenance envelope

Every recorded fact is a JSON object carrying its value and provenance bound to the applicable position or field by containment and, for supersession, by an explicit path pointer. The envelope is not used for structural containers, version constants or service coverage summaries.

| Member | Required | Meaning |
| --- | --- | --- |
| `value` | yes | The typed value described in the field dictionary. `null` is not a fact value in formatVersion 1. |
| `origin` | yes | How the fact was produced, from the table below. |
| `status` | yes | Verification state, from the table below, independent of origin. |
| `evidence` | yes | Array of `source.evidence[].id` references. Must be non-empty for every origin except `derivation`, which may cite inputs or be empty. |
| `recordedBy` | yes | Service-supplied actor reference `{role, ref}`. `role` is `service`, `teacher`, `learner` or `agent`; `ref` is an opaque service-issued reference. Never accepted from a client payload. |
| `recordedAt` | yes | ISO 8601 date-time supplied by the service. |
| `note` | no | Short note up to 2,000 characters. Never replaces structured value or evidence. |
| `supersedes` | conditional | Required when `origin` is `correction`. Object with `path` (RFC 6901 JSON Pointer beginning with `/` to the superseded fact in the preceding stored snapshot), `evidence` (non-empty refs justifying the supersession), optional `previousValue` (never `null`) and optional `note`. |

### Origins kept distinct

| `origin` | Meaning | Typical example |
| --- | --- | --- |
| `original_evidence` | Fact supplied directly by archived evidence or an authoritative service-held source record without agent interpretation. | Recorded stage, review origin, mark origin and score status taken from the authoritative archive record; recorded mark basis. |
| `transcription` | Reading or transcription of page content by a human or agent. | Response text, printed number, handwritten notation read from an image. |
| `derivation` | Deterministic computation from other recorded facts under a rule catalog version. | Normalized text, reconstructed score-group earned and maximum values. |
| `review` | Judgment produced by a review workflow or review scope. | Later review mark or reviewed uncertainty. |
| `human_confirmation` | Explicit confirmation of a specific fact by an authorized human, bound to actor, time and evidence. | Teacher confirms an ambiguous handwritten answer reading. |
| `correction` | Explicit superseding fact that replaces an earlier fact through `supersedes`. | Authorized correction of a mistranscribed final answer. |

### Status

| `status` | Meaning |
| --- | --- |
| `unverified` | Recorded but not yet verified by an authorized check or human. |
| `pending` | Awaiting a review, reconciliation or confirmation decision; visible as a gap. |
| `verified` | Supported by the cited evidence and the applicable authority rule. |
| `superseded` | Replaced by a later fact. Preserved in collections so original and later records remain independently readable; scalar replacement retains the prior fact through immutable predecessor revisions and the `supersedes` pointer. |

Status is independent of origin: a transcription can be `unverified` or `verified`; a human confirmation can itself later be `superseded` by an authorized correction while remaining preserved. Precedence, reopening and required evidence for supersession belong to [E02 (#220)](https://github.com/philfanzhou/Emenda/issues/220) and [E07 (#225)](https://github.com/philfanzhou/Emenda/issues/225).

### What a human correction confirms

A human correction or confirmation applies only to the exact fact at the named position or field, within the actor's current authorization and the recorded `confirmationScope`, on the cited evidence. It confirms:

- that the human accepted the stated value for that exact fact or field at that time;
- the service-bound actor, time, target path or position, and the evidence cited by the fact or its `supersedes` object.

It does **not** confirm:

- other fields of the same response, such as the process, margin note or normalized text, unless each is separately confirmed;
- the learner's transcript for an unrelated position, the cause of an error, or the reference answer unless explicitly corrected;
- learner independence, help, attempt count, performance time or independence from assistance, unless that activity-context fact is itself the named target;
- an official archived score, another marking layer or a new learner attempt. Original marking stays in `originalMarking`; the official exam score row is an existing business record and is not rewritten by a record correction;
- any fact outside the actor's authority. An agent cannot promote its own reading to human confirmation, and absence of reliable evidence refuses confirmation.

## Evidence and locators

Each `source.evidence` descriptor has `id`, `pageId`, `sourceVersion`, `sourceDigest`, a `locator` and optional `note`. Facts cite descriptor `id` values, so large blocks are defined once.

| Locator `kind` | Additional members | Meaning |
| --- | --- | --- |
| `page` | none | Whole archived page. |
| `coarse_region` | `region: {x, y, width, height}` normalized to the upright page rectangle | Approximate page-relative area only. It is never presented as a verified crop and never carries an extraction-region identifier. Approximate offsets never imply a crop. |
| `verified_crop` | `region`, `regionId` (UUID), `cropDigest` (SHA-256) | Verified extraction region whose `regionId` and crop digest were validated by the service. The extraction-region identity is separate from the archived `pageId` on the descriptor. |

The schema rejects a `coarse_region` carrying `regionId` or other extra members, so a coarse locator cannot masquerade as a verified crop. Region coordinates lie within 0..1; bounds validation and alignment blocking are defined in [ExamRecordRuleCatalogue.md](ExamRecordRuleCatalogue.md). Image references inside responses likewise carry only opaque references and digests; inline binary is always forbidden.

## Rules, findings and reconciliation boundary

This format does not embed a numeric rule-ID registry. Deterministic findings produced by preview, save or read reference the versioned catalog identified by `rules.version` and `rules.digest`; each finding carries its stable code, severity, location and remediation as defined in [ExamRecordRuleCatalogue.md](ExamRecordRuleCatalogue.md). The document records which catalog version and digest were applied at the last reconciliation. When a change is proposed, E05 computes findings and reconciliation; E07 decides what enters the next snapshot.

## Size, transport and limits

The body is a complete snapshot, but no caller has to submit or receive a whole paper in one call. Capture and read happen in bounded question or page slices through the provider operations owned by [E08 (#226)](https://github.com/philfanzhou/Emenda/issues/226), [E09 (#227)](https://github.com/philfanzhou/Emenda/issues/227) and [E10 (#228)](https://github.com/philfanzhou/Emenda/issues/228).

This format sets no byte limit, chunk size or storage threshold. Concrete limits are measured and owned by [E03 (#221)](https://github.com/philfanzhou/Emenda/issues/221) and [E04 (#222)](https://github.com/philfanzhou/Emenda/issues/222) for storage and by the cross-repository wire contract for transport; the stored growth, review threshold and measurement procedure of the record table are recorded in [the private paper record revision report](../database/paper-record-revision.md). A limit that cannot be met must be reported as a bounded-scope requirement, never met by dropping facts.

Provenance is deliberately repeated per fact so that every fact stays independently readable. Evidence descriptors are shared through `source.evidence[].id` so page data is never duplicated. No compaction, projection, index or cache may drop, merge or rewrite provenance, evidence references, superseded facts or unknown extension content.

## Compatibility and evolution

Compatibility is defined over three independent version dimensions: document format version, rule-catalog version and guidance or skill version.

| Dimension / scenario | Reader and writer behavior | Required action |
| --- | --- | --- |
| Current reader, older stored `formatVersion` 1 document | Reads normally. Missing optional members stay unknown; no defaults are invented. | None. Never rewrite a stored snapshot merely because it was read. |
| Unknown or newer `formatVersion` | Reject the document with an explicit incompatible-format finding. Never partially interpret an unknown format. | Write requires a new snapshot in a supported format; no in-place downgrade. |
| Rule-catalog version or digest changes with a compatible meaning | Old documents remain readable under their recorded rule version. A new reconciliation records the new `rules.version` and `rules.digest`; verified facts are not silently rewritten. | Create a new revision through reconciliation. |
| Rule meaning changes incompatibly (for example a field's semantics or required invariant) | Cannot be expressed by a rule version alone. | Require a new `formatVersion`. |
| Guidance or skill package version changes | Readability is unchanged; facts stay authoritative. The recorded `guidance` identifies what was applied. Omitted guidance means unknown, `null` means explicitly none. | Optional new snapshot metadata; never rewrite old facts. |
| Unknown extension content under `extensions` | Preserved verbatim and never interpreted by formatVersion 1 readers, readers of other versions, or merges. Namespaced keys only. | Neither drop nor normalize extension content. |
| Unknown members already present in a stored snapshot | The service preserves unknown members verbatim through reads and lossless incremental edits (merge). This is a service preservation behavior, not a licence to author unknown keys: authored content uses `additionalProperties: false`. | Preserve; do not rewrite or reject solely for an already-stored unknown member. |
| Lossless incremental edits | Additions and explicit corrections preserve omitted facts, original notation, signs, units, case, subscripts, local provenance, unaffected confirmations and unknown extension content. | E07 owns merge semantics and forbids lossy replacement. |
| All activity context unknown | `source.recordContext` is `{}`. The document remains valid and usable; absent `help` is unknown, not `none`, and absent `attemptCount` never becomes `1`. | None; keep unknown visible. |

Reading a document never starts a write, migration or side effect. A document whose entire activity context is unknown remains usable.

## Security and privacy

The body is private learner material. It is stored only under the constrained learner/exam archive scope and retention rules of [E03](../database/paper-record-revision.md); authorization is rechecked on every read under E08. Examples and fixtures are synthetic or irreversibly de-identified, contain no real names, identifiers or private paths, and keep source images and private JSON outside the repository where E15 requires it. No inline binary, public bucket URL, model prompt or service credential belongs in the body.

## Examples

Worked synthetic examples, including full, partial, unscored and all-correct papers, the blank-line, missing-region, correction-with-supersession and all-unknown-context cases and invalid cases, are in [ExamRecordsExamples.md](ExamRecordsExamples.md). The structural schema is [ExamRecords.v1.schema.json](ExamRecords.v1.schema.json).

## Traceability to acceptance criteria

| Criterion (#219) | Satisfied by | Examples |
| --- | --- | --- |
| 1. Define formatVersion, source, coverage, pages and questions; distinguish required, optional, absent, null and explicit zero; keep format, rule version, guidance digest and business revision distinct. | [Document model and distinct concepts](#document-model-and-distinct-concepts), [Value semantics](#value-semantics), [Top-level field dictionary](#top-level-field-dictionary). | Full paper, partial capture, unscored paper; invalid case with null and invalid case with unsupported formatVersion. |
| 2. Illustrate response text, normalized text, process, final answer, margin note, image, uncertainty and missing evidence; preserve original marking, review, reference answer, observations, shared marks and score groups independently. | [Response content](#response-content), [Marking, shared marks and score groups](#marking-shared-marks-and-score-groups). | Full paper; blank answer line with full credit; missing answer region with zero credit. |
| 3. Specify provenance at document and local fact level; only the service supplies identity, verified references and authoritative state; explain what a human correction confirms. | [Fact provenance envelope](#fact-provenance-envelope), [What a human correction confirms](#what-a-human-correction-confirms), [Scope, authority and non-goals](#scope-authority-and-non-goals). | Full paper fact provenance; human-confirmed correction with supersession; invalid cases with forbidden identity member and correction without supersedes. |
| 4. Review full, partial, unscored and all-correct examples plus invalid cases; cover blank line with full credit and missing answer region with zero credit; document safe handling of older bodies and unknown extensions. | [Examples](#examples), [Compatibility and evolution](#compatibility-and-evolution). | All eight valid examples and all invalid cases in ExamRecordsExamples.md. |
| 5. Specify stage, independence, help, attempt count, performance time and precision, review and mark origin, score status and confirmation scope in source.recordContext or documented equivalents; separate exam date, actual work, marking, analysis and persistence times; unknown help distinct from no help; missing count never defaults to one. | [source.recordContext](#sourcerecordcontext), [source.times](#sourcetimes), [Value semantics](#value-semantics). | Full paper with record context; all-activity-context-unknown example. |
| 6. Document original evidence, transcription, deterministic derivation, review, human confirmation and correction separately; bind each to source and position or field; distinguish coarse page locator from verified crop; keep archived page identity separate from extraction-region identity. | [Origins kept distinct](#origins-kept-distinct), [Evidence and locators](#evidence-and-locators), [Fact provenance envelope](#fact-provenance-envelope). | Full paper, partial capture and human-confirmed correction examples; invalid coarse-region-as-crop case. |
| 7. Publish compatibility matrix for document format, rules and skill versions; older documents, optional extensions, unsupported meaning changes and lossless incremental edits; all-unknown activity context remains usable. | [Compatibility and evolution](#compatibility-and-evolution), [Value semantics](#value-semantics). | All-unknown activity context example; compatibility table rows. |

## Evidence corrections and review

The capture guide 1.2.0 keeps format 1. Bindings in emenda.locations are the active set. An omitted mode means add. To replace, submit target, purpose, mode replace, remove (nonempty list of previously active descriptor IDs), evidence (new IDs) and a short reason. For withdraw send empty evidence. Each edit applies to one purpose. Pins, verified facts, alignment, page versions and original fact bounds are checked during the atomic merge. A stale removal is rejected. Earlier snapshots and descriptors remain intact. The optional emenda.location-edits index records the latest removal per target and purpose with its predecessor revision. Use exact request replay after transport loss.

Read locationReview on a pinned revision. The first 200 position summaries report purpose, level, uniqueness, eligibility before crop checks, suggestedRole, roleBasis and judgment. Up to 64 tasks identify conflicting local refs and active evidence. Read narrower slices on truncation. Independent bounded handwriting remains locatable when unreadable. Working supports unfinished work. Shared space alone cannot certify a blank. All positive area intersections between competing current responses count regardless of text. Page-only repeated text also competes. A member needs one independent anchor. Inspect sourceDrift before using historical results.

See [score normalization](ScoreNormalization.md) and [candidate scopes](CandidateRecordScopes.md). Corrections cannot publish a report, change an archived grade or create an attempt.

## Visual reading policy visual-1

Use the existing positions, response facts, source descriptors and revisioned locations. No new attempt, schema or permission is introduced. Keep a separate bounded locator per physical fragment in upright coordinates. Resolve the position first. Distinguish these locations before considering a score.

| Observation | Location purpose | Handling |
|---|---|---|
| Common unpartitioned space or a question number alone | sharedArea, marker | Keep the shared area on the parent. A marker alone cannot establish work, an empty answer line or a link. |
| Main writing and a caret insertion | response, insertion | Transcribe the assembled answer only when the connection is clear. Bind both fragments to the same position. An insertion never identifies a position by itself. |
| Question in a margin beside an empty line | answerArea, marginNote | Keep the response blank and the marginalia separate, even at full credit. |
| Detached calculations without a conclusion | scratch, working | Bind every attributable piece to the same position. Record process, not finalAnswer. Uncertain attribution remains pending. |

When the response is entirely detached from its bounded answer area, inspect the connection before claiming an answer. Use answer_outside_box for a clearly attributable answer, marginNote for a comment or pending for doubt. A detached ordinary answer or an identical insertion claimed by two positions blocks automatic association.

Read locationReview.policy, positions[].reading and tasks on preview or readback. Reading is a conservative projection of the supplied facts, never a pixel verification. The service preserves source facts, prior revisions and mark attribution. Geometry, suggested role and learning judgment remain separate. Replace or withdraw stale regions before retrying a candidate. The gateway runs the paired VisualReading policy on other authorized returned images.
