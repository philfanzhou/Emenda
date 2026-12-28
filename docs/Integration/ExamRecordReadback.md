# Independent exam record readback

**Decision for [E16](https://github.com/philfanzhou/Emenda/issues/234)** — The five synthetic records support the tested evidence questions. All rows below matched, including the required unknowns. This measures record usability. It does not measure independent image recognition, authenticate a real paper or approve a private pilot.

## Method

The evaluator froze the [position and activity reference](../design/ExamRecordRegression.md) at `5344d7c` before reader access. The validated fixture tree `f00ce4a` is identical to the merged E15 tree `6a0e098`. The provider and gateway used the [approved release](https://gitee.com/philfanzhou/Ruoyu.Study/blob/8836cbc87/docs/integrations/exam-record/release-v1.json), document format 1, rule catalog 2026-12-28 and record guide 1.0.0. A coordinator imported five synthetic archives into a disposable local PostgreSQL database. The coordinator supplied only opaque exam handles and generic questions about evidence, scoring, conditions, selection and uncertainty.

A fresh agent without inherited history used the actual Ruoyu `/mcp` gateway and a read-only grant. The visible operations were `list_skills`, `get_skill`, `get_skill_reference` and `emenda_get_exam_record`. It had no access through that grant to originals, arbitrary writes, review tools or other exams. It used no source JSON, repository, answer key, prior notes, private APIs or database. It read summaries, pinned page and question views and both H revisions, including P's two question slices of 20 and 17. P, C, H, I and U are aliases for the five input handles in order.

## Sanitized findings

Every position below is identified by exam, revision, printed question and response slot. For compact ranges use the [frozen position-to-page mapping](../design/ExamRecordRegression.md#frozen-answer-key). Each position cites its corresponding `ev-pN`. H, I and U use page 1 and `ev-1` unless otherwise specified.

| Case | Observed answer and supporting locations | Comparison |
| --- | --- | --- |
| P v1 selection | 13/13 pages, 37 questions, 57/60 answer areas. Linked q1–16 cover 32 positions. All slots of q1–6 match, 12/32. | Match |
| C v1 selection | 11/11 pages, 19 questions, 58/60 answer areas. Linked q1–7 cover 48 positions. All slots of q1–3 and q4.r1–5 match, 23/48. | Match |
| Selection boundary | 35/80 across 23 parents. Outside the selection the reader compared 28 P and 12 C positions separately. P has 19 matches, eight mismatches and one disputed reading. C has two matches and ten mismatches. | Match |
| P v1 evidence | q7.r1–2 p3 has no visible answer in a shared region. q8.r1–2 p4 has image references only. q9.r1 p4 has work without a final answer. q9.r2 p4 has the out-of-box answer -117. | Match, drawing content unknown |
| P v1 authority | Only q1.r1 final answer 100 p1 was human-confirmed among the response fields. q17.r1 p7 remains pending between -132 and -137. q17.r2 p8 is a separate reading. | Match, no inferred confirmation |
| C v1 missing and empty | q6.r6 p7 is a missing region. q7.r1–2 p7 and r3 p8 are visible blanks. r3 retains direct 1/1 with disputed attribution. | Match, attribution unknown |
| C v1 shared credit | q7.r6–11 pp8–9 has one reconstructed 8/8. The reference on p7 ends at r5. | Match, six individual judgments unavailable |
| P v1 scores | A 77/100, B 7/20, total 84/120. 20 direct groups, 38 reconstructed singletons and one joint 6/6 at q23.r1–2 p10. | Match |
| C v1 scores | 69/100. 26 direct groups, 28 reconstructed singletons and one joint award. Neither paper has estimated groups. | Match |
| H v1 and v2 | q1.r1 on May 8, assisted correction with a hint, 90 seconds, one attempt. v2 adds a teacher review estimate 1/1 to the record without changing the direct 1/1. | Match, one activity |
| I v1 | q1.r1 on May 10, independent practice without help, 45 seconds, one attempt. Same verified catalog version as H on a separate exam. | Match, distinct activity |
| U v1 | q1.r1 unscored, estimated 1/1 pending. No date, performance time, independence, help, attempt count or item identity. Shared answer text establishes no link. | Match, all unsupported fields unknown |
| U v1 citations | 18/18 unavailable, with nine page citations and nine approximate regions, zero verified crops. Historical transcription only. V3 cannot establish extraction V1. | Match, old sources remain unavailable |
| P and C conditions | The exam date is recorded. No duration, independence, help or attempt count is established. | Match, no invented defaults |

## Separate audit and retest

After the reader returned, the coordinator repeated the pinned reads, checked all 120 position citations against the synthetic archive inventory and compared both score totals, group counts, selected matches and the supplemental contexts against the frozen reference. Selected checks covered P q1.r1, q9.r1–2 and q17.r1, C q6.r6, q7.r3 and the six members of g43, H's additional revision and all 18 retired descriptors on U. The checks agreed with the reader. The permitted originals here are the synthetic source facts and reference inventory. No historical scan was supplied. Page-level references alone cannot establish pixel-level accuracy.

The only retrieval issue was use of individual reference hashes where the tool protocol requires the manifest digest. The gateway rejected the mismatch. Reusing the published manifest digest retrieved the guidance successfully without changing scope or bypassing the pin. No unsupported answer, double-counted score, invented attempt or unresolved contract error remained. Preserve all deliberate unknowns for any future evaluation.
