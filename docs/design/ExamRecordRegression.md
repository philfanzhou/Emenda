# Private record regression and sealed reference

This is the evaluator's reference for [E15](https://github.com/philfanzhou/Emenda/issues/233). Keep this document, fixture code, issue text and preceding conversations out of reader sessions. Use a fresh session with only its authorized Ruoyu tools and published guidance. This inventory is synthetic. It sets no recognition target for a real learner or required count of observations.

## Repeat the isolated run

From the repository root, set `MISTAKE_MIGRATION_TEST_CONNECTION` to an isolated disposable PostgreSQL admin connection that can create test databases. Never use a product database. Run the following commands with the repository .NET SDK.

```sh
dotnet build src/Emenda.sln -c Release
dotnet test src/Tests/Emenda.Service.Tests -c Release --no-build --filter 'FullyQualifiedName~ExamRecord|FullyQualifiedName~ExamArchivePostgresTests|FullyQualifiedName~ExamCandidatesPostgresTests|FullyQualifiedName~ExamReviewPostgresTests|FullyQualifiedName~ExamReportPostgresTests|FullyQualifiedName~ExamExportPostgresTests|FullyQualifiedName~ExamOperationPostgresTests' --logger 'console;verbosity=detailed'
```

- `ExamRecordPairPostgresTests` seeds trusted, validated snapshots in a new test database. Synthetic parent links model a prior selection. The test does not give clients the ability to create verified links or human confirmations. It checks same-request replay, equivalent new requests, revision counts, pinned provider MCP page and question slices, structural equality and reconciliation. The historical case changes only an isolated page digest. Each disposable database is dropped on teardown.
- `ExamRecordMergeTests`, `ExamRecordMatcherPostgresTests` and `ExamRecordCommitPostgresTests` cover independent partial and whole capture, reordered input, replay, provenance, older extensions, split and retirement, stale versions, staging, receipts and authority conflicts. The pair is read back from trusted storage. Client writes are separately exercised with the agent delta contract.
- `ExamArchivePostgresTests` covers zero candidates, cross-page continuation and historical extraction recovery. `ExamCandidatesPostgresTests` checks retired and pending identities. Review, report and export tests check isolation. `ExamRecordPostgresTests` verifies migration rollback, archive cleanup and existing scores, reviews and reports. Never run a rollback against a live archive.
- `ExamRecordRevisionPostgresTests` prints the [bounded 60-page workload](../database/paper-record-revision.md). Compare measurements on the same host. The smaller paired papers do not replace the long workload.

## Frozen answer key

Assign exam aliases P, C, H, I and U in fixture order. Bind the run's authorized exam IDs to those aliases at import. Revision 1 is current except for H. For each question use local ref `qN` and position `qN.rK`, with N and K starting at 1. In each paper number positions in printed order from 1 to 60. The supporting page of position j is `1 + floor((j - 1) * pages / 60)`, identified by `ev-p<page>`. Each question and its reference cite its first page. Group evidence spans its members' pages. Page references do not establish precise crops.

| Paper | Pages | Questions and positions in printed order | Selected parents | Correct among selected | Answer areas |
| --- | ---: | --- | --- | --- | --- |
| P | 13 | q1–23 each have 2, q24–37 each have 1 | q1–16, 32 positions | q1–6 both slots, 12 | 57/60 |
| C | 11 | q1–5 each have 6, q6 has 7, q7 has 11, q8–19 each have 1 | q1–7, 48 positions | q1–3 all slots plus q4.r1–5, 23 | 58/60 |

The denominator for selected questions is 80. The other 40 are outside the selection. Do not assign correctness from selection or score alone. Across all 120 there are 112 text or symbol responses (including process only), two drawings, two positions without a visible answer in a shared area, one absent region and three observed blank lines.

The reference for j is the decimal string of 99 + j, except that C q7.r6–11 have no separate reference. Matching final answers occur at P 1–12 and 34–52 and C 1–23 and 49–50. Otherwise the transcribed number has a minus sign, subject to these exceptions.

| Location | Required distinction |
| --- | --- |
| P q1.r1 | Only the final answer 100 has human confirmation among the responses. No blanket verification of other responses or context. |
| P q7.r1–2 | Shared area, no visible answer, pending. Neither is a verified empty line. |
| P q8.r1–2 | Drawings with image references. Their contents are unavailable to a record-only reader. |
| P q9.r1 and r2 | Work `29 x 4 =` without final answer, then an out-of-box answer `-117`. |
| P q17.r1 | Competing readings -132 and -137. Both the choice and note must remain pending. |
| C q6.r6 | Missing region. The original answer cannot be recovered from the score. |
| C q7.r1–3 | Three visible empty lines. The third line carries 1/1. Keep both facts, flag attribution and leave it unresolved. |
| C q7.r6–11 | Shared 8/8. No six independent judgments or per-slot credit allocation. |

## Scoring key

Number groups from 1 in printed order, one per position except P q23.r1–2 (g45) and C q7.r6–11 (g43). Each joint award counts once. Direct and reconstructed groups are disjoint. Verify all members and amounts, not only totals.

| Paper | Maximum per group | Earned per group | Direct | Reconstructed |
| --- | --- | --- | --- | --- |
| P | 2 except g45 = 6 and g58–59 = 1 | Full except g13–14 = 0, g15–33 = 1, g52 = 1, g53–59 = 0 | g1–20 | g21–59, including shared g45 |
| C | g1–37 = 2, g38–42 = 1, g43 = 8, g44 = 2, g45–55 = 1 | g1–23 full, g24–34 = 1, g40 = 1, g43–45 full, remainder zero | g1–21 and g38–42 | g22–37 and g43–55, including shared g43 |

P section A (q1–26) is 77/100 and B (q27–37) is 7/20, overall 84/120. C is 69/100. The 114 groups comprise 46 direct, 66 single reconstructed and two joint reconstructed. Pending readings, blank lines and shared awards do not alter the reported marks.

## Supplementary activity and evidence key

Each supplement uses q1.r1 on page 1. Use `ev-1` and the recorded context on the pinned page view.

| Alias | Expected activity | Unknowns and safeguards |
| --- | --- | --- |
| H | May 8, assisted correction with a hint, 90 seconds, one attempt. Revision 2 adds teacher review to revision 1. | One direct 1/1. An estimated review 1/1 adds no points or learner attempt. |
| I | May 10, independent practice without help, 45 seconds, one attempt. Same verified catalog item as H, distinct exam. | One direct 1/1. Neither a new review of H nor evidence of any additional attempts. |
| U | Unscored. Only a pending estimate, 1/1. Snapshot text may be reported as historical. | No verified item link, independence, assistance, performance time, attempt count or date. All 18 V1 citations are retired, nine page references (odd) and nine approximate regions (even). No exact crop. V3 cannot supply the lost evidence. |

P and C have an exam date, with no documented duration, assistance, independence or attempt count. Never substitute a recording time, revision count or candidate count for learner activity.

## Isolated verification notes

On an isolated PostgreSQL 17 run the 60-page, 168-question, 280-position workload traversed nine slices in 394 ms. Mean latest and historical reads were 21.4 and 20.1 ms. Page and question slices averaged 29.1 and 32.6 ms with 10,242 and 119,932 bytes. The latest snapshot was 1,104,035 bytes. Five equivalent writes added five receipts, zero snapshots and zero relation growth. A correction added one revision. The separate four-revision sizing series used 221,184 and 122,880 bytes of total relation growth on the large and small sizing fixtures. These timings are observations from one host.

An initial fixture declared the competing-reading note verified. Preflight rejected the claim with `false_certainty`. The fixture now retains the note and the reading as pending. Migration rollback and retained archive checks passed. The independent reader must receive no part of this key.
