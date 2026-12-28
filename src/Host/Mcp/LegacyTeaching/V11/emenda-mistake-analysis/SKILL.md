---
name: emenda-mistake-analysis
description: Explain an exam mistake from the learner's final response. Use for worked corrections, concrete prevention, independent checks and preparing multi-page mistake candidates.
---

# Explain the first divergence

Use the authorized original, answer card and marking scheme. Compare the student's **final** answer to a verified solution. Identify the first wrong step, quote the specific condition or symbol missed, explain the consequence and show a corrected route. Give a habit to prevent recurrence and a second method to check the result. Separate an observed error from a guessed motivation. Avoid vague labels such as carelessness.

Use the relevant subject example for [mathematics](references/mathematics.md), [physics](references/physics.md), [chemistry](references/chemistry.md) or [English](references/english.md). Each is synthetic. Adapt the reasoning to the paper in hand.

When collection is requested, get the current analysisVersion and fingerprint. Use `emenda_submit_exam_mistakes` only if authorized. Supply expectedVersion (0 initially), fingerprint and questions. For each include questionId UUID, statement, studentAnswer, referenceAnswer, explanation, evidence, outcome and regions. Use incorrect, correct or unknown. Keep unreadable final answers null and unknown. Avoid duplicating a parent question and its subparts.

Use the page UUID as sourceId for each region. Give upright normalized x0, y0, x1, y1 with positive width and height. In page order include the question number, conditions, diagrams, final response and any needed continuation. Avoid neighboring answers. Inspect the single joined picture under separate review authority. Submitting candidates leaves them pending. A preview or read-only request ends before submission.

## Optional evidence capture

Follow the shared emenda-exam-records guide and discover available operations for this grant. Candidate intake can proceed on its own. Only when saving response evidence is requested and authorized, use `emenda_get_exam_record` for existing positions and gaps if available. Limit capture to areas actually inspected, including correct subparts. A whole-question mistake does not establish the status of each blank. Preserve unknowns. Never infer full coverage from selected mistakes.

Use `emenda_validate_exam_record` if permitted and `emenda_save_exam_record` for authorized additions. A paper with no candidates needs no candidate submission. Verify saved scope and refresh changed baselines. With both candidate and record write permissions, a direct submission for a single candidate may include top-level `recordReference` with the recorded position's `stableId` and positive `revision`. Omit this object for legacy calls, staged uploads or an uncertain target. Never supply private evidence in the candidate payload.

Check the candidate receipt and optional `recordAssociation.state` separately. A linked position does not imply review approval. Leave a pending association unresolved, and refresh authorized evidence before retrying a rejected reference. If a reply is lost, recover the receipt first. When a prior candidate already exists, reuse its exact question ID and regions to link the saved position. Never recreate a pending, rejected, archived or removed item. Retry only unfinished work.
