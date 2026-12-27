# Exam record identity and evidence decision examples

**Synthetic decision tables and expected matches for the target specification.** These examples illustrate [ExamRecordIdentity.md](ExamRecordIdentity.md), [ExamRecords.md](ExamRecords.md) and [ExamRecords.v1.schema.json](ExamRecords.v1.schema.json). Every identifier, name, page, answer and timestamp is synthetic. The planning dimensions used by E15 fixtures are illustration only and never format limits or business rules. All tables describe formatVersion 1 documents; stable identifiers written `sid-...` and document-local references written `q...` are synthetic labels for reading only, and in real use stable identifiers are opaque service-issued values and local references are temporary.

Each complete document in [Complete valid documents](#complete-valid-documents) validates against the extended formatVersion 1 schema and keeps its coverage totals equal to its declared containers.

## Synthetic papers

**Paper P1** (archived exam, four pages):

| Page | Order | Role | Printed content |
| --- | --- | --- | --- |
| p1 | 1 | `question` | Section A: printed item `5.` with one answer area. |
| p2 | 2 | `question` | Section B: printed item `5.` with printed subparts `(1)` to `(4)`; printed item `6.` with printed subparts `(1)` and `(2)`, where printed subpart `6(1)` prints two answer blanks. |
| p3 | 3 | `question` | Section B: continuation header `6.` continuing the statement of question 6; no new printed item. |
| p4 | 4 | `answer_card` | Section B answer card, distant from the question pages: five answer areas for question 5, namely `(1)`, `(2)`, the upper answer area under `(3)`, the lower answer area under `(3)`, and `(4)`; two answer areas for question 6, namely `(1)` and `(2)`, where the area under `(1)` is ruled into two separate boxes that share one printed instruction and one check mark. |

**Paper P2** (second archived exam of the same learner, two pages): Section B question `3` prints the same two expressions as P1 Section B `5(1)` and `5(2)`; its question carries a verified link to the same catalog item `cat-math-quad-0042`.

**Paper P3** (single archived answer-card page): used only by complete document I-2.

Expected containers for P1 once the answer card is inspected (before any correction that distinguishes the lower area under `(3)`):

| Container | Kind | Section and printed path | Source pages and evidence regions | Stable ID | Local reference |
| --- | --- | --- | --- | --- | --- |
| Section A `5.` | question | A, `5` | p1 upper region | `sid-a5` | `qa5` |
| Section A `5.` answer | response position | A, label `5` | p1 upper region | `sid-a5-r1` | `qa5.r1` |
| Section B `5.` | question | B, `5` | p2 upper half | `sid-b5` | `qb5` |
| `5(1)` | subpart | B, `5(1)` | p2 | `sid-b5-1` | `qb5.1` |
| `5(1)` answer | response position | B, `5(1)` | p4 verified crop `(1)` | `sid-b5-1-r1` | `qb5.1.r1` |
| `5(2)` | subpart | B, `5(2)` | p2 | `sid-b5-2` | `qb5.2` |
| `5(2)` answer | response position | B, `5(2)` | p4 verified crop `(2)` | `sid-b5-2-r1` | `qb5.2.r1` |
| `5(3)` | subpart | B, `5(3)` | p2 | `sid-b5-3` | `qb5.3` |
| `5(3)` answer | response position | B, printed label `(3)`, first answer line | p4 verified crop `(3)` upper | `sid-b5-3-r1` | `qb5.3.r1` |
| `5(4)` | subpart | B, `5(4)` | p2 | `sid-b5-4` | `qb5.4` |
| `5(4)` answer | response position | B, `5(4)` | p4 verified crop `(4)` | `sid-b5-4-r1` | `qb5.4.r1` |
| Section B `6.` | question | B, `6` | p2 and p3 (continuation) | `sid-b6` | `qb6` |
| `6(1)` | subpart | B, `6(1)` | p2 | `sid-b6-1` | `qb6.1` |
| `6(1)` answer | response position | B, `6(1)` | p4 coarse region `ev-coarse-p4-6-1` (the two ruled boxes under `(1)` are read as one area in the baseline) | `sid-b6-1-r1` | `qb6.1.r1` |
| `6(2)` | subpart | B, `6(2)` | p2 | `sid-b6-2` | `qb6.2` |
| `6(2)` answer | response position | B, `6(2)` | p4 verified crop `6(2)` | `sid-b6-2-r1` | `qb6.2.r1` |

The lower answer area under `5(3)` becomes the fifth response position of question 5 only after the verified evidence of example R-2a; until then the position `sid-b5-3-r1` carries an unresolved alignment. The two ruled boxes under `6(1)` likewise remain one response position `sid-b6-1-r1` until the verified crops of example R-3 establish two independent answer areas. The declared inventory counts response positions, not printed areas: once verified evidence establishes two answer areas under one printed area they count as two positions, exactly as the upper and lower boxes under `5(3)` do. The R and L families describe alternative timelines from the same baseline capture unless a row says otherwise; L-4 is the timeline in which a later verified change of granularity supersedes the split of R-3.

## D. Repeated numbering, continuations and distant answer cards

| Case | Evidence inspected | Expected decision and matches |
| --- | --- | --- |
| **D-1** Repeated printed number in two sections: a reading of printed `5.` on p1 and a reading of printed `5.` on p2, each with its own section fact | Section A + printed number `5` + p1 + upper region; Section B + printed number `5` + printed subparts `5(1)` to `5(4)` + p2 + upper half | Two questions, `sid-a5` and `sid-b5`. Never merged, never share a stable identifier; each reading maps by its own section, printed path, source page and region. |
| **D-1 negative** A reading whose only attribute is the printed number `5` and whose cited evidence is a whole-archive page list covering p1 and p2 | Printed number `5`; page-level evidence for both p1 and p2; no section, no printed path, no region | No unique match. No question is created or changed. `unresolvedAlignment` is recorded on both competing questions `sid-a5` and `sid-b5` with reason `repeated_number`, sources listing both page descriptors and candidates `qa5` and `qb5`. Scoring-membership, mark and score changes are blocked on both questions until a reading with section or region evidence arrives or an authorized correction resolves the scope. |
| **D-2** Continuation: the printed header `6.` on p3 continues question 6 from p2 | Section B + printed path `6` + p2 and p3 + continuation of the same statement; no new printed number and no new printed subpart | One question `sid-b6`, never a second question. The statement facts cite the p2 and p3 evidence descriptors. Subparts `6(1)` and `6(2)` and their positions are unchanged. |
| **D-2 negative** A reading of printed `6.` on p3 that omits the section and cites only a coarse page region | Printed number `6`, p3, coarse region | Not matched; unresolved alignment with reason `continuation` and sources listing the p3 coarse region, because the reading could be the continuation header or a new item. Nothing is created. |
| **D-3** Distant answer card: labelled answer areas on p4, the fourth page and two pages after p2 in archive order, role `answer_card` | Section B + printed labels `(1)`, `(2)`, `(3)` and `(4)` under question 5 and `(1)`, `(2)` under question 6 + p4 verified crops for the labelled areas of question 5 and of `6(2)`, and the coarse region `ev-coarse-p4-6-1` for `6(1)` | Positions bind to `sid-b5-1-r1` to `sid-b5-4-r1` and `sid-b6-1-r1`, `sid-b6-2-r1`. Page distance is not a matching attribute; p4 creates no question and no subpart. |
| **D-4** Unlabelled answer area on p4 with no visible printed label, section or verified crop | Coarse region on p4 only | Unresolved alignment with reason `distant_answer_card`, sources listing the coarse region and candidates listing the competing containers (`qb5.4.r1`, `qb6.2.r1`). No position is created; membership changes on the candidates are blocked. |

| Never a matching attribute | Why |
| --- | --- |
| Archive page order or page proximity | Continuations and distant answer cards break proximity. |
| List index inside `questions`, `subparts` or `responsePositions` | Order is not identity; reordering must not change identity. |
| Printed number or printed label alone | Repeated numbers across sections and repeated labels across subparts. |
| A local reference reused from another submission | Temporary references are scoped to one submission. |
| Statement wording similarity | Two papers may print the same item; catalog links never collapse activities. |
| Agent order, confidence or majority | Never settles an ambiguous match or reading. |

## R. Temporary references, stable identifiers and alignment

### R-1 Five-position reading versus four-position reading

Two agents submit readings of P1 Section B question `5`:

- **Reading R5** (agent `agent:reader-05`): submits five candidate positions with local references `r1`, `r2`, `r3u`, `r3l`, `r4`. Its only evidence for the whole question is one coarse region `ev-coarse-p4-q5` over the answer column of p4; it attaches no verified crop and no printed label for `r3l`.
- **Reading R4** (agent `agent:reader-04`): submits four positions with local references `a`, `b`, `c`, `d`, one per printed subpart `(1)` to `(4)`, citing the verified crops of p4 for `(1)`, `(2)`, the upper area of `(3)` and `(4)`.

Expected outcome in **either processing order** (R5 then R4, or R4 then R5):

| Submitted reference | Evidence | Match candidates | Expected outcome and stable identity |
| --- | --- | --- | --- |
| R5 `r1`, R4 `a` | p4 verified crop for `(1)` or the coarse column region | `sid-b5-1-r1` (Section B, path `5(1)`, label `(1)`) | `matched`. Facts attach to `sid-b5-1-r1`; when the reading arrives first the position is created once and the later reference maps to the same stable identifier. |
| R5 `r2`, R4 `b` | p4 verified crop for `(2)` | `sid-b5-2-r1` | `matched`; one position under subpart `5(2)`. |
| R5 `r3u`, R4 `c` | p4 verified crop for the upper area under `(3)` | `sid-b5-3-r1` (path `5(3)`, label `(3)`) | `matched`; one position under subpart `5(3)`. |
| R5 `r4`, R4 `d` | p4 verified crop for `(4)` | `sid-b5-4-r1` | `matched`; one position under subpart `5(4)`. |
| R5 `r3l` | Coarse region `ev-coarse-p4-q5` over the lower band under `(3)`; no printed label and no verified crop | No container can be separated from `sid-b5-3-r1`; no evidence establishes a second answer area | `unresolved`. The reference is not created and not matched. `unresolvedAlignment` is recorded on `sid-b5-3-r1` with reason `competing_boundaries`, sources `["ev-coarse-p4-q5", "ev-crop-p4-q5-3"]` and a note that a coarse region never establishes an answer area. No fifth position is counted in the declared inventory; `coverage.answerAreas.total` is four for Section B question 5. Scoring-membership, mark and score changes on `sid-b5-3-r1` are blocked until the alignment is resolved. |

Resulting containers: question `sid-b5` with subparts `sid-b5-1` to `sid-b5-4` and four response positions `sid-b5-1-r1`, `sid-b5-2-r1`, `sid-b5-3-r1`, `sid-b5-4-r1`; the question, subpart and position identities are identical in both orders; no second question is created for the repeated number; no duplicate scoring member is added for `r3l`.

### R-2 A later single-part correction

**R-2a The correction establishes a second answer area under subpart `(3)` only.** A teacher performs an authorized correction with fresh evidence: verified crop `ev-crop-p4-q5-3-lower` of the lower ruled answer area under `(3)` (own region identifier and crop digest). Expected new revision:

| Item | Before correction | After the correction |
| --- | --- | --- |
| `sid-b5-3-r1` | Position with `unresolvedAlignment` | Retired from the snapshot and preserved in the prior revision; retired identifier is never reissued. |
| Descendants | Do not exist | New positions `sid-b5-3-r1a` and `sid-b5-3-r1b`, each with `lineage.predecessors: [{ kind: "split", stableId: "sid-b5-3-r1", evidence: [...] }]`. |
| Alignment | Present | Removed in the new revision. |
| Prior marks and membership of `sid-b5-3-r1` | Any recorded marking or scoring membership | Not inherited by either descendant. Fresh evidence is required for a mark, score, score-group membership, shared-mark membership or verified judgment on each descendant; the two verified crops are that fresh evidence. |
| Other positions `sid-b5-1-r1`, `sid-b5-2-r1`, `sid-b5-4-r1` | Unchanged | Stable identifiers, marks, membership and confirmations preserved. |
| Question, subparts, activity | One question, four subparts, existing Exam Archive identity | Unchanged. No new question, no new learner activity, no additional attempt. |
| Coverage | `answerAreas.total` four | `answerAreas.total` five, equal to the five declared response-position containers of the question. |

If the later reading R5 was never submitted, the same correction is still the only way the fifth position is established: the service never creates it from a coarse region or from a later agent reading.

**R-2b The correction confirms the lower band is working space, not an answer area.** The teacher records an authorized correction with a verified crop of the same band showing no answer line and the printed instruction area. Expected: no split and no lineage; `sid-b5-3-r1` keeps its stable identifier and facts; the `unresolvedAlignment` is removed in the new revision; R5's `r3l` remains not a position; `answerAreas.total` stays four; the prior revision keeps the marker.

**R-2c A single-subpart fact correction on unchanged boundaries.** A later submission corrects only the `finalAnswer` of position `sid-b5-4-r1` and uses a fresh local reference `x1` for it. The receipt maps `x1` to `sid-b5-4-r1` (`matched`); the fact carries `origin = correction`, `status = verified`, `supersedes.path` to that field in the preceding snapshot, `previousValue` and justifying evidence. The other three positions, all subparts, the question, original marking of unaffected positions and prior confirmations are preserved; no container is created, split or merged; no new attempt is created. If instead the submission used a reference that does not resolve in the base revision, it is rejected as foreign or expired (R-4) and nothing changes.

### R-3 Shared check over two independent blanks

P1 Section B question `6`, subpart `6(1)`, prints two answer blanks. The answer card shows two separate ruled boxes with one check mark shared across them. Whether those two boxes are two independent answer areas or the working box and the answer box of one answer area is decided by evidence, not by the printed layout.

| Step | Submission | Expected outcome |
| --- | --- | --- |
| 1 | An agent first reads the two blanks as one area with the coarse region `ev-coarse-p4-6-1` | One declared position `sid-b6-1-r1` with captured response and no mark. |
| 2 | A teacher correction with verified crops `ev-crop-p4-6-1a` and `ev-crop-p4-6-1b` of the two blanks and the shared check mark, establishing that they are two independent answer areas | Real split: `sid-b6-1-r1` is retired to history; two descendants `sid-b6-1-r1a` and `sid-b6-1-r1b` each carry `lineage.predecessors: [{ kind: "split", stableId: "sid-b6-1-r1", evidence: [...] }]`. A shared mark `sid-b6-1-sm1` is recorded with `appliesTo` referencing both descendant positions, counted once by [E05 (#223)](https://github.com/philfanzhou/Emenda/issues/223). No prior mark or membership is inherited; fresh evidence is cited for the new boundaries and for the shared mark. |
| 3 | A later submission proposes recording the shared mark as one position instead of two | Refused: a shared mark never merges positions. The declared inventory counts the two response positions separately; the shared mark counts once. |
| 4 | A later submission tries to add the same position twice to a score group, or to add `sid-b6-1-r1` | Refused; duplicate scoring members and retired identifiers are rejected (examples L-3, L-4). |

### R-4 Foreign, expired and replayed references

| Submission | Base | Expected outcome |
| --- | --- | --- |
| A reference `q17.r1` copied from the record of another paper or learner | P1 revision | `rejected` as foreign. No container created, changed or removed; receipt reports the rejection. |
| A local reference returned by an earlier receipt from another base revision, no longer present in the current document after a split or re-keying | Current P1 revision | `rejected` as expired. The caller re-reads the current revision and uses the stable identifiers or current local references. |
| An agent-supplied `stableId` that is unknown, invented or retired, or supplied on a new container | Current P1 revision | `rejected`. A client never invents a stable identifier. |
| The same submission replayed with the same local references | Same base | Same mapping and same stable identifiers; no new container, no new mark, no duplicate membership and no spurious revision. |
| Another agent resubmits the same facts with different local references `p1` to `p4` and the same evidence | Current P1 revision | Every reference maps to the same existing containers (`matched`, with their stable identifiers); equivalent effective membership. |
| References submitted in a different list order | Current P1 revision | Same matches keyed by reference; no identity change. |

## P. Precedence of competing facts

| Case | Sequence | Expected stored facts and status |
| --- | --- | --- |
| **P-1** Competing readings of one final answer, the later agent and the majority | Agent A records `finalAnswer = "8"` for P1 Section B `6(1)` (unverified transcription). Agent B later records `finalAnswer = "9"` from the same region. Then agents C, D and E each record `finalAnswer = "8"`. | Competing readings (rank 5). The current snapshot keeps the latest reading with `status = pending` and `uncertainty.value = competing_readings`; A's and B's and the later readings remain attributable in the immutable revisions with their own actors and evidence. The majority does not settle the field; no reading is promoted to `verified`. |
| **P-1 resolution** Authorized correction | A teacher submits an authorized correction `finalAnswer = "9"`, `origin = correction`, `status = verified`, `supersedes` pointing to the field in the preceding snapshot, `previousValue` and the verified crop. | The verified correction (rank 1) supersedes the competing readings; `finalAnswer = "9"` is verified; `uncertainty` becomes `none` by human confirmation. The earlier readings stay in prior revisions; the correction confirms only that field. |
| **P-2** Verified transcription versus a later agent reading | A teacher-verified transcription `finalAnswer = "4"` exists. A later agent submits `finalAnswer = "9"` with no correction origin, no human authority. | The verified transcription (rank 3) stands; the later unverified reading (rank 5) does not replace it and is not stored as the field value; it may be recorded only as a non-authoritative reading or observation; no supersession, no silently settled ambiguity. |
| **P-3** Verified correction supersedes a verified transcription | A verified transcription `finalAnswer = "4"` exists; a teacher correction with a clearer verified crop and `supersedes` supplies `"9"`. | New verified fact `"9"` with `origin = correction` and `supersedes.previousValue = "4"`; the prior transcription stays in the preceding revision; the correction is scoped to that field only. A second later correction can supersede this one only by the same authority, evidence and `supersedes` rules (reopening). |
| **P-4** Original mark versus an agent's answer reading | `originalMarking` for P1 Section B `6(1)` is a recorded `0` from the original paper. An agent transcribes `finalAnswer = "9"`; the reference answer is `"9"`. | The original mark (rank 2) governs the original grade and is preserved; no mark is derived from the transcribed answer and the mark is never recalculated by a deduction. The transcription is recorded as a transcript; any discrepancy is a visible gap for [E05 (#223)](https://github.com/philfanzhou/Emenda/issues/223), never an overwrite. |
| **P-5** Deduction below its inputs | `verbatimText = "2x + 3 = 11"` is recorded; `normalizedText = "2x+3=11"` is a derivation with empty evidence. A later correction supersedes the verbatim text to `"2x + 3 = 11, x = 4"`. | The normalized text is recomputed from the corrected verbatim text under the applied rule catalog; it never replaces or outranks the verbatim text and is never verified while its inputs are pending or competing. |
| **P-6** Blank answer line with full original credit | `response.state = blank_answer_line` and `originalMarking` value `2` exist on the same position. | Coexist; the facts are in different fields and never compete. The blank line is not a zero mark and the full credit is not a missing mark. |

## O. Merged facts for both processing orders, duplicates and corrections

Let submission W be a whole-question capture of P1 Section B question `5` by `agent:reader-06` (question statement, number, maximum score, four subparts, one position per subpart, with coarse region evidence and local references `w0`, `w1`, `w2`, `w3`, `w4`). Let submission D be the detailed capture of the same four subparts by `agent:reader-07` with verified crops and local references `d1` to `d4`.

**O-1 Both processing orders.**

| Aspect | Order 1: W then D | Order 2: D then W |
| --- | --- | --- |
| Question | `sid-b5` created by W; D matches it by Section B, printed number `5`, printed path and p2 region | `sid-b5` created by D; W matches it by the same signature |
| Subparts | `sid-b5-1` to `sid-b5-4` created by W; D's four references map `matched` to them | `sid-b5-1` to `sid-b5-4` created by D; W matches them |
| Response positions | Four positions created by W; D's references map `matched`; no second position, no split | Four positions created by D; W maps to them; no second position, no split |
| Second submission receipt | Each supplied reference reported `matched` with its stable identifier | Same |
| Effective facts | Same value per field; each fact keeps its own origin, evidence, actor and time; a field with two values follows precedence P-1 to P-6 | Same |
| Scoring membership | Members that D references resolve to the same stable identifiers; effective membership equal | Same |
| Learner activity and attempts | One learner activity (the existing Exam Archive identity of P1); capture is not an attempt; `attemptCount` unchanged | Same |
| Coverage totals | Equal to the declared containers in the body | Same |
| Stable identifier values | Opaque; across independent records produced in the two orders the correspondence is by signature and the literal values need not be equal | As stated |

**O-2 Duplicate submissions.**

| Submission | Expected outcome |
| --- | --- |
| W replayed with the same references and facts | Same mapping and same stable identifiers; no new container, position, mark or membership entry; no new revision when nothing effective changes. |
| W resubmitted by another agent with different references and the same evidence | Every reference maps `matched` to the existing containers; effective facts and membership unchanged. |
| W resubmitted with identical facts but in a different reference order | Keyed by reference; same outcome. |
| W resubmitted after D added a verified crop | The new evidence is added, the coarse-region facts remain; no duplicate position, no duplicate score and no attempt increment. |

**O-3 Corrections.**

| Correction | Expected outcome |
| --- | --- |
| A single field of one position (R-2c) | `supersedes` names that exact field; the previous value stays in the prior revision; every other fact, position, mark and confirmation is preserved; the recorded `confirmationScope` is unchanged and the new value is not implicitly confirmed; no container or activity is created. |
| A printed number corrected (L-1) | `stableId` persists; the printed-number fact is superseded; no lineage and no reassessment. |
| A boundary change (R-2a, L-3, L-4) | Real split or merge with lineage; fresh evidence for marks, scores, membership and verified judgments; prior identities preserved in history. |

**O-4 Confirmed scope and another review.**

| Step | Expected outcome |
| --- | --- |
| A teacher confirms `finalAnswer = "7"` on `sid-b5-4-r1` (`human_confirmation`, verified, `confirmationScope = selected_facts`). | Only that fact is confirmed; its actor, time, target path and evidence are bound. |
| A later agent submission adds `process`, `normalizedText` and a differing unverified `finalAnswer = "1"` for the same position. | The verified `"7"` is preserved; the differing unverified reading does not replace it (P-2); the new `process` and `normalizedText` are unverified additions; the recorded `confirmationScope` is not widened; the confirmed fact's provenance is untouched. |
| A teacher performs a second review of the same position with a different mark. | The review is recorded in `reviewMarking` on the same position; `originalMarking` is preserved; this is another review of the same learner activity, not a new learner activity and not an attempt; `attemptCount` is unchanged. |

## A. Learner activity and attempt classification

| Case | New learner activity? | Activity identity and record effect |
| --- | --- | --- |
| **A-1** First submission of the P1 record | No new identity: the activity is the archived exam P1. | The record reuses the Exam Archive identity of P1. The capture is not an attempt; `attemptCount` remains as evidenced, or unknown and omitted when the archive does not establish the number of independent sittings. |
| **A-2** Assisted correction on P1 (a fact corrected after a hint, or a correction recorded as made with assistance) | No. | Same activity and same record; facts are corrected inside existing containers. `help` or `independence` change only if that activity-context fact is itself corrected with evidence; they describe the activity and do not add an attempt. |
| **A-3** Verified independent retry on the same item | Yes, only when the retry is separate, evidenced learner work with verified independence and is archived as its own paper or sitting. | The retry's own Exam Archive identity is a new learner activity; its positions belong to the retry's record. P1's record is untouched. Without verified independence evidence it is not a new activity. |
| **A-4** Second exam P2 containing the same item | Yes: another archived paper is another learner activity. | P2's Exam Archive identity is a different learner activity even though the same expressions and the same catalog item `cat-math-quad-0042` appear. Each activity has its own positions, its own marks and its own `attemptCount`. |
| **A-5** New agent reading of P1 Section B question `5` | No. | Same activity; readings attach to existing containers by alignment or create containers on evidence; competing readings stay pending; no attempt increment. |
| **A-6** Teacher regrade of P1 Section B question `5` | No. | Same activity; a new `reviewMarking` layer on the same positions; `originalMarking` preserved; no attempt increment. |
| **Unknown attempts** | Cannot be decided. | When the archive gives no evidence of how many independent sittings occurred, `attemptCount` is omitted and unknown; revisions, reviews, agent readings and corrections never establish it. |

## L. Renumbering, reordering, splits, merges and owner changes

| Case | Change and evidence | Expected identity, lineage and reassessment |
| --- | --- | --- |
| **L-1** Renumbering | The printed number of P1 Section B question `5` was transcribed as `15` from a smudged digit; a teacher correction with a verified crop and `supersedes` supplies `5`. | Same `stableId` `sid-b5`; `lineage` is absent; the printed-number fact is superseded with `previousValue = "15"`; all subparts, positions, marks, membership and confirmations are unchanged; no reassessment. |
| **L-2** Reordering | A later revision lists Section B question `6` before question `5`, and another agent submits the four subpart references in a different order. | Same stable identifiers; order is not identity; membership references inside the snapshot are kept and re-pointed to the same stable identifiers; `lineage` is absent; no reassessment. |
| **L-3** Real split | Example R-2a: verified crops establish a second answer area under `5(3)`. | `sid-b5-3-r1` retired to history; `sid-b5-3-r1a` and `sid-b5-3-r1b` with `split` predecessors and fresh evidence; nothing inherited; other positions preserved; `answerAreas.total` becomes five. |
| **L-4** Real merge (a later verified change of granularity that supersedes the R-3 split) | After the R-3 split, a later teacher correction with a verified crop of the whole area of P1 Section B `6(1)` together with the printed instruction establishes that the two separately captured boxes are the working box and the answer box of one answer area, so the earlier split conclusion is superseded: predecessors `sid-b6-1-r1a` and `sid-b6-1-r1b`. | Merged container `sid-b6-1-r1m` with `lineage.predecessors: [{ kind: "merge", stableId: "sid-b6-1-r1a", evidence: [...] }, { kind: "merge", stableId: "sid-b6-1-r1b", evidence: [...] }]`; predecessors preserved in history; their prior marks and membership are not inherited, including the shared mark `sid-b6-1-sm1` recorded in R-3, whose `appliesTo` referenced both retired positions and which is therefore retired with them and not carried to the merged container; fresh evidence is required for any mark, score, membership or verified judgment on the merged container; `answerAreas.total` decreases by one and equals the declared containers. |
| **L-5** Disputed split | R5's fifth reference `r3l` under `5(3)` (R-1) before any verified crop or correction. | Containers unchanged; `sid-b5-3-r1` carries `unresolvedAlignment` with source pointers and `reason = competing_boundaries`; scoring-membership changes, the new duplicate member attempt, mark changes and verified promotions are refused; no split and no lineage occur; only new evidence or an authorized correction resolves it. |
| **L-6** Change of owner | Verified teacher correction establishes that a position captured under `6(1)` belongs to `6(2)`; its own answer area is unchanged. | Same `stableId`; no `lineage`; the position keeps its own facts and its own `originalMarking`; membership in a shared mark or score group of `6(1)` is not carried to `6(2)`, and any membership or verified judgment tied to `6(2)` needs fresh evidence. If the owner is ambiguous, an unresolved alignment is recorded and no move occurs. |

## Field-level authority examples

| Case | Decision and expected outcome |
| --- | --- |
| **AU-1** A verified correction supersedes a review while preserving the original grade | On `sid-b5-4-r1`, `originalMarking` records a `recorded` value of `1/2` from the original paper; a later `reviewMarking` records `2/2` (`review`, teacher, verified). A teacher finds the answer wrong and submits a correction of the review-marking value to `0`, `origin = correction`, `status = verified`, with justifying evidence and `supersedes` pointing to that exact review-marking field of the preceding snapshot. Expected: the review value is superseded (prior revision keeps the review; `supersedes.previousValue = 2`), while `originalMarking` stays `1/2` and is not rewritten; the official exam score row outside the record is not rewritten; every unrelated field is preserved. Confirming the correction does not confirm the reference answer or any other field. |
| **AU-2** Confirming a reference answer cannot confirm the learner transcript or its cause | On P1 Section B `6(1)` the `referenceAnswer` is confirmed by a teacher as `"9"` (`human_confirmation`, verified, evidence). The response `finalAnswer` has two competing readings `"8"` and `"9"` (pending) and an error observation names a cause. Expected: `referenceAnswer` becomes verified; `finalAnswer` keeps its prior `pending` status with `competing_readings`; the uncertainty note and the cause observation are unchanged. Confirming the reference answer confirms only the reference answer; the transcript and the cause need their own confirmation with their own evidence and authority. |
| **AU-3** Evidence and authority required for supersession and reopening | (a) An agent submits a replacement value for a verified transcription: refused, because an agent cannot produce a verified correction; its reading is recorded unverified and does not replace the verified fact. (b) A teacher requests a correction with no evidence beyond what was already stored: refused, because reliable evidence is absent. (c) A teacher reopens a verified fact with a new verified crop, an authorized actor, a `supersedes` path to the exact field of the preceding snapshot and `previousValue`: accepted as a verified correction; the earlier value stays readable; no other field changes. (d) A later correction tries to reopen the same scope without authority: refused. |
| **AU-4** Supersession scope | A correction to the `referenceAnswer` of subpart `5(4)` does not alter the `finalAnswer`, marking or uncertainty of position `sid-b5-4-r1`, does not alter subpart `5(3)`, and does not alter `source.recordContext`. A `supersedes` path that names a different field of the snapshot, or a path in another revision, is rejected. |
| **AU-5** Service-only members | Scenario: an agent or a teacher attempts to author `stableId`, `lineage`, `unresolvedAlignment` or `externalLinks`. Expected: refused. Only the service sets them from the trusted context; a client-supplied `stableId` only references an existing container of the base revision, and a verified external link is created only by the service. |
| **AU-6** Cause and reference-answer independence | A teacher confirms the reference answer of P1 Section B `5(1)` as `12`. An agent observation stating a cause for the learner's wrong answer stays unverified; the learner transcript keeps its own status. Expected: no field is promoted by another field's confirmation. |

## X. Verified external links

| Case | Sequence and evidence | Expected outcome |
| --- | --- | --- |
| **X-1** Candidate link, then confirmed mistake | Service verifies that the work on `sid-b5-3-r1` was submitted as mistake candidate `cand-5b71`; the link fact `{ kind: candidate, targetId: cand-5b71 }` is recorded with `status = verified`. Later the candidate is confirmed as mistake item `mist-0d42`, revision `3`. | The candidate link is recorded on the response position only by the service; after confirmation the service records the verified link `{ kind: mistake, targetId: mist-0d42, targetVersion: "3" }`. The earlier link is not deleted; a retired target is superseded through a correction and preserved. No new learner activity, no new position, no attempt increment. |
| **X-2** Catalog link on two activities | P1 Section B question `5` and P2 Section B question `3` each carry a verified link `{ kind: catalog, targetId: cat-math-quad-0042, targetVersion: "2026-05-01" }`. | Two learner activities, two questions, two sets of positions, two independent links. The shared catalog identity never merges activities, positions or marks; neither record's answers or confirmations are rewritten. |
| **X-3** No catalog link required | A school-specific question has no catalog item; its `externalLinks` is omitted (or absent on that container). | The record is complete and valid; all facts, marks, membership and coverage are unaffected. Absence of a catalog link is never an association problem. |
| **X-4** Rejected links | A link to a non-existent target, to a target in another learner's scope, to another paper's mistake, inferred from identifier text, or authored by an agent or teacher; an entry whose `status` is not `verified`. | Rejected or treated as a non-association respectively; no association is created; the container's identity and facts are unaffected. |

## Complete valid documents

Both documents below are complete formatVersion 1 bodies that include the optional members added by E02 and validate against [ExamRecords.v1.schema.json](ExamRecords.v1.schema.json). Each keeps its coverage totals equal to its declared containers.

### I-1 Five-position question with stable identity, shared mark, score group and verified links

Two pages, one question (`sid-q17`), four subparts, five response positions (subpart `(3)` holds two), a shared mark over `(1)` and `(2)`, one reconstructed score group summing the shared mark and three direct marks, stable identifiers on all identity-bearing containers, verified links (paper and catalog on the question, candidate on the first position of `(3)`, mistake on the second), and known `stage`, and `confirmationScope = selected_facts` backed by exactly one per-fact human confirmation: the authorized teacher `teacher:demo-02` confirmed the response `finalAnswer` of `(4)` as `7` (`origin = human_confirmation`, `status = verified`, evidence `ev-17-4`). Coverage: pages `2/2`, questions `1/1`, answer areas `5/5` (five response-position containers), evaluation `5/5`. The document illustrates the convergence that both processing orders described in O-1 reach: the same question, subparts, response positions, effective facts, scoring membership and coverage totals whichever order the readings arrive in. Here the two subparts `(1)` and `(2)` share one recorded check and the two answer lines under `(3)` are evidenced by separate verified crops.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "confirmationScope": {
        "value": "selected_facts",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      }
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a101",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-p2",
        "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a102",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-17-3a",
        "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a102",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "verified_crop",
          "region": {
            "x": 0.12,
            "y": 0.58,
            "width": 0.2,
            "height": 0.06
          },
          "regionId": "b2b2b2b2-b2b2-4b2b-8b2b-b2b2b2b2b201",
          "cropDigest": "c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1"
        }
      },
      {
        "id": "ev-17-3b",
        "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a102",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "verified_crop",
          "region": {
            "x": 0.12,
            "y": 0.66,
            "width": 0.2,
            "height": 0.06
          },
          "regionId": "b2b2b2b2-b2b2-4b2b-8b2b-b2b2b2b2b202",
          "cropDigest": "c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2"
        }
      },
      {
        "id": "ev-17-4",
        "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a102",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "verified_crop",
          "region": {
            "x": 0.12,
            "y": 0.74,
            "width": 0.2,
            "height": 0.06
          },
          "regionId": "b2b2b2b2-b2b2-4b2b-8b2b-b2b2b2b2b203",
          "cropDigest": "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 2,
      "covered": 2,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 5,
      "covered": 5,
      "gaps": []
    },
    "evaluation": {
      "total": 5,
      "covered": 5,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a101",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "question",
      "width": 1200,
      "height": 1700
    },
    {
      "pageId": "a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a102",
      "order": 2,
      "digest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "role": "answer_card",
      "width": 1200,
      "height": 1700
    }
  ],
  "questions": [
    {
      "ref": "q17",
      "stableId": "sid-q17",
      "paperSection": {
        "value": "B",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "printedNumber": {
        "value": "17",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "statement": {
        "value": "Evaluate the expressions in (1) and (2), then solve the equations in (3) and (4).",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "referenceAnswer": {
        "value": "(1) 12; (2) 18; (3) x = 3 and x = -1; (4) 7",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "maximumScore": {
        "value": 8,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "externalLinks": [
        {
          "value": {
            "kind": "paper",
            "targetId": "exam-7f3a2c91"
          },
          "origin": "original_evidence",
          "status": "verified",
          "evidence": [
            "ev-p1"
          ],
          "recordedBy": {
            "role": "service",
            "ref": "service:emenda-archive"
          },
          "recordedAt": "2026-06-12T09:40:00Z"
        },
        {
          "value": {
            "kind": "catalog",
            "targetId": "cat-math-quad-0042",
            "targetVersion": "2026-05-01"
          },
          "origin": "original_evidence",
          "status": "verified",
          "evidence": [
            "ev-p1"
          ],
          "recordedBy": {
            "role": "service",
            "ref": "service:emenda-archive"
          },
          "recordedAt": "2026-06-12T09:40:00Z"
        }
      ],
      "subparts": [
        {
          "ref": "q17.1",
          "stableId": "sid-q17-1",
          "printedPath": {
            "value": "17(1)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "responsePositions": [
            {
              "ref": "q17.1.r1",
              "stableId": "sid-q17-1-r1",
              "printedLabel": {
                "value": "(1)",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-02"
                },
                "recordedAt": "2026-06-12T09:40:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "verbatimText": {
                  "value": "3 x 4 = 12",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "12",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              }
            }
          ]
        },
        {
          "ref": "q17.2",
          "stableId": "sid-q17-2",
          "printedPath": {
            "value": "17(2)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "responsePositions": [
            {
              "ref": "q17.2.r1",
              "stableId": "sid-q17-2-r1",
              "printedLabel": {
                "value": "(2)",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-02"
                },
                "recordedAt": "2026-06-12T09:40:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "verbatimText": {
                  "value": "6 x 3 = 18",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "18",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-p2"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              }
            }
          ]
        },
        {
          "ref": "q17.3",
          "stableId": "sid-q17-3",
          "printedPath": {
            "value": "17(3)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "responsePositions": [
            {
              "ref": "q17.3.r1",
              "stableId": "sid-q17-3-r1",
              "printedLabel": {
                "value": "(3) first answer line",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-17-3a"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-02"
                },
                "recordedAt": "2026-06-12T09:40:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3a"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "x = 3",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3a"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3a"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              },
              "originalMarking": [
                {
                  "id": "q17.m1",
                  "value": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3a"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "maximum": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3a"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "basis": {
                    "value": "recorded",
                    "origin": "original_evidence",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3a"
                    ],
                    "recordedBy": {
                      "role": "service",
                      "ref": "service:emenda-archive"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "notation": {
                    "value": "2",
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3a"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  }
                }
              ],
              "externalLinks": [
                {
                  "value": {
                    "kind": "candidate",
                    "targetId": "cand-5b71"
                  },
                  "origin": "original_evidence",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3a"
                  ],
                  "recordedBy": {
                    "role": "service",
                    "ref": "service:emenda-archive"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              ]
            },
            {
              "ref": "q17.3.r2",
              "stableId": "sid-q17-3-r2",
              "printedLabel": {
                "value": "(3) second answer line",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-17-3b"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-02"
                },
                "recordedAt": "2026-06-12T09:40:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3b"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "x = -1",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3b"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3b"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              },
              "originalMarking": [
                {
                  "id": "q17.m2",
                  "value": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3b"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "maximum": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3b"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "basis": {
                    "value": "recorded",
                    "origin": "original_evidence",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3b"
                    ],
                    "recordedBy": {
                      "role": "service",
                      "ref": "service:emenda-archive"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "notation": {
                    "value": "2",
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-3b"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  }
                }
              ],
              "externalLinks": [
                {
                  "value": {
                    "kind": "mistake",
                    "targetId": "mist-0d42",
                    "targetVersion": "3"
                  },
                  "origin": "original_evidence",
                  "status": "verified",
                  "evidence": [
                    "ev-17-3b"
                  ],
                  "recordedBy": {
                    "role": "service",
                    "ref": "service:emenda-archive"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              ]
            }
          ]
        },
        {
          "ref": "q17.4",
          "stableId": "sid-q17-4",
          "printedPath": {
            "value": "17(4)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "responsePositions": [
            {
              "ref": "q17.4.r1",
              "stableId": "sid-q17-4-r1",
              "printedLabel": {
                "value": "(4)",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-17-4"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-02"
                },
                "recordedAt": "2026-06-12T09:40:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-4"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "7",
                  "origin": "human_confirmation",
                  "status": "verified",
                  "evidence": [
                    "ev-17-4"
                  ],
                  "recordedBy": {
                    "role": "teacher",
                    "ref": "teacher:demo-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-17-4"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              },
              "originalMarking": [
                {
                  "id": "q17.m3",
                  "value": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-4"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "maximum": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-4"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "basis": {
                    "value": "recorded",
                    "origin": "original_evidence",
                    "status": "verified",
                    "evidence": [
                      "ev-17-4"
                    ],
                    "recordedBy": {
                      "role": "service",
                      "ref": "service:emenda-archive"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "notation": {
                    "value": "2",
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-17-4"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  }
                }
              ]
            }
          ]
        }
      ],
      "sharedMarks": [
        {
          "id": "q17.sm1",
          "stableId": "sid-q17-sm1",
          "value": {
            "value": 2,
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "maximum": {
            "value": 2,
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "basis": {
            "value": "recorded",
            "origin": "original_evidence",
            "status": "verified",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "notation": {
            "value": "2/2 shared by (1) and (2)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "appliesTo": [
            "q17.1.r1",
            "q17.2.r1"
          ]
        }
      ],
      "scoreGroups": [
        {
          "id": "q17.sg1",
          "stableId": "sid-q17-sg1",
          "members": [
            "q17.sm1",
            "q17.3.r1",
            "q17.3.r2",
            "q17.4.r1"
          ],
          "earned": {
            "value": 8,
            "origin": "derivation",
            "status": "verified",
            "evidence": [],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "maximum": {
            "value": 8,
            "origin": "derivation",
            "status": "verified",
            "evidence": [],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "basis": {
            "value": "reconstructed",
            "origin": "derivation",
            "status": "verified",
            "evidence": [],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          }
        }
      ]
    }
  ]
}
```

### I-2 Split with lineage and a disputed boundary

One answer-card page, one question (`sid-q19`), one subpart, three declared response positions. `sid-q19-1a` and `sid-q19-1b` are descendants of a verified split from the retired `sid-q19-solo`, each with a `split` predecessor link and fresh evidence, each with a fresh recorded mark. The third position `sid-q19-1c` is declared but uncaptured (`response: {}`) and carries an `unresolvedAlignment` with reason `competing_boundaries` and a source pointer to the coarse region; it has no marks and does not belong to any score group. Coverage: pages `1/1`, questions `1/1`, answer areas `3` with `2` covered and one `pending_review` gap, evaluation `3` with `2` covered and one `pending_review` gap; every total equals the declared containers.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-19-page",
        "pageId": "a3a3a3a3-a3a3-4a3a-8a3a-a3a3a3a3a303",
        "sourceVersion": "page-v1",
        "sourceDigest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-19-a",
        "pageId": "a3a3a3a3-a3a3-4a3a-8a3a-a3a3a3a3a303",
        "sourceVersion": "page-v1",
        "sourceDigest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        "locator": {
          "kind": "verified_crop",
          "region": {
            "x": 0.14,
            "y": 0.3,
            "width": 0.7,
            "height": 0.06
          },
          "regionId": "b3b3b3b3-b3b3-4b3b-8b3b-b3b3b3b3b301",
          "cropDigest": "d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1"
        }
      },
      {
        "id": "ev-19-b",
        "pageId": "a3a3a3a3-a3a3-4a3a-8a3a-a3a3a3a3a303",
        "sourceVersion": "page-v1",
        "sourceDigest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        "locator": {
          "kind": "verified_crop",
          "region": {
            "x": 0.14,
            "y": 0.38,
            "width": 0.7,
            "height": 0.06
          },
          "regionId": "b3b3b3b3-b3b3-4b3b-8b3b-b3b3b3b3b302",
          "cropDigest": "d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2"
        }
      },
      {
        "id": "ev-19-amb",
        "pageId": "a3a3a3a3-a3a3-4a3a-8a3a-a3a3a3a3a303",
        "sourceVersion": "page-v1",
        "sourceDigest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        "locator": {
          "kind": "coarse_region",
          "region": {
            "x": 0.14,
            "y": 0.46,
            "width": 0.7,
            "height": 0.1
          }
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 3,
      "covered": 2,
      "gaps": [
        {
          "kind": "pending_review",
          "count": 1,
          "note": "Boundary of the declared third position is disputed and uncaptured."
        }
      ]
    },
    "evaluation": {
      "total": 3,
      "covered": 2,
      "gaps": [
        {
          "kind": "pending_review",
          "count": 1,
          "note": "Evaluation is blocked while the alignment is unresolved."
        }
      ]
    }
  },
  "pages": [
    {
      "pageId": "a3a3a3a3-a3a3-4a3a-8a3a-a3a3a3a3a303",
      "order": 1,
      "digest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
      "role": "answer_card",
      "width": 1200,
      "height": 1700
    }
  ],
  "questions": [
    {
      "ref": "q19",
      "stableId": "sid-q19",
      "paperSection": {
        "value": "B",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-19-page"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "printedNumber": {
        "value": "19",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-19-page"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "maximumScore": {
        "value": 4,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-19-page"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-02"
        },
        "recordedAt": "2026-06-12T09:40:00Z"
      },
      "subparts": [
        {
          "ref": "q19.1",
          "stableId": "sid-q19-1",
          "printedPath": {
            "value": "19(1)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-19-page"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-02"
            },
            "recordedAt": "2026-06-12T09:40:00Z"
          },
          "responsePositions": [
            {
              "ref": "q19.1.r1",
              "stableId": "sid-q19-1a",
              "lineage": {
                "predecessors": [
                  {
                    "kind": "split",
                    "stableId": "sid-q19-solo",
                    "evidence": [
                      "ev-19-a"
                    ]
                  }
                ]
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-19-a"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "6",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-19-a"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-19-a"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              },
              "originalMarking": [
                {
                  "id": "q19.m1",
                  "value": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-19-a"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "maximum": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-19-a"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "basis": {
                    "value": "recorded",
                    "origin": "original_evidence",
                    "status": "verified",
                    "evidence": [
                      "ev-19-a"
                    ],
                    "recordedBy": {
                      "role": "service",
                      "ref": "service:emenda-archive"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "notation": {
                    "value": "2",
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-19-a"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  }
                }
              ]
            },
            {
              "ref": "q19.1.r2",
              "stableId": "sid-q19-1b",
              "lineage": {
                "predecessors": [
                  {
                    "kind": "split",
                    "stableId": "sid-q19-solo",
                    "evidence": [
                      "ev-19-b"
                    ]
                  }
                ]
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-19-b"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "finalAnswer": {
                  "value": "12",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-19-b"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-19-b"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-02"
                  },
                  "recordedAt": "2026-06-12T09:40:00Z"
                }
              },
              "originalMarking": [
                {
                  "id": "q19.m2",
                  "value": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-19-b"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "maximum": {
                    "value": 2,
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-19-b"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "basis": {
                    "value": "recorded",
                    "origin": "original_evidence",
                    "status": "verified",
                    "evidence": [
                      "ev-19-b"
                    ],
                    "recordedBy": {
                      "role": "service",
                      "ref": "service:emenda-archive"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  },
                  "notation": {
                    "value": "2",
                    "origin": "transcription",
                    "status": "verified",
                    "evidence": [
                      "ev-19-b"
                    ],
                    "recordedBy": {
                      "role": "agent",
                      "ref": "agent:reader-02"
                    },
                    "recordedAt": "2026-06-12T09:40:00Z"
                  }
                }
              ]
            },
            {
              "ref": "q19.1.r3",
              "stableId": "sid-q19-1c",
              "unresolvedAlignment": {
                "reason": "competing_boundaries",
                "sources": [
                  "ev-19-amb"
                ],
                "note": "One reading treats the lower ruled band as a second answer area of 19(1); another treats it as working space. The evidence cannot establish a unique boundary, so marks, scores, verified judgments and scoring membership of this position are blocked."
              },
              "response": {}
            }
          ]
        }
      ]
    }
  ]
}
```

## Traceability of examples to acceptance criteria

| Criterion (#220) | Principal examples |
| --- | --- |
| 1. Define question, subpart, response position, shared mark and scoring group; distinguish repeated numbering, continuations and answer cards. | D-1 to D-4, R-3, L-1, L-2, I-1. |
| 2. Temporary references and service-issued identifiers; five-position versus four-position reading; later single-part correction; explicit unresolved alignment. | R-1, R-2a to R-2c, R-4, L-5, I-1, I-2. |
| 3. Precedence for verified corrections, original marks, transcripts, deductions and competing readings; no settlement by later agent or majority. | P-1 to P-6. |
| 4. Expected merged facts for both orders, duplicate submissions and corrections; confirmed scope; another review versus a new attempt. | O-1 to O-4, A-5, A-6. |
| 5. Activity classification for first submission, assisted correction, verified independent retry, second exam, new agent reading and teacher regrade; reuse identities; evidencing; unknown counts. | A-1 to A-6, X-2. |
| 6. Renumbering, reordering, real splits and merges; prior identities in history; predecessor links; reassessment; no inheritance by proximity. | L-1 to L-6, R-2a, I-1, I-2. |
| 7. Field-level authority matrix and examples; verified correction superseding a review while preserving the original grade; reference-answer confirmation not confirming transcript or cause; evidence for supersession and reopening. | AU-1 to AU-6, X-1 to X-4, I-1. |
