---
name: emenda-mistake-analysis
description: Explain an exam mistake from the learner's final response. Use for worked corrections, concrete prevention, independent checks and preparing multi-page mistake candidates.
---

# Explain the first divergence

Use the authorized original, answer card and marking scheme. Compare the student's **final** answer to a verified solution. Identify the first wrong step, quote the specific condition or symbol missed, explain the consequence and show a corrected route. Give a habit to prevent recurrence and a second method to check the result. Separate an observed error from a guessed motivation. Avoid vague labels such as carelessness.

Use the relevant subject example for [mathematics](references/mathematics.md), [physics](references/physics.md), [chemistry](references/chemistry.md) or [English](references/english.md). Each is synthetic. Adapt the reasoning to the paper in hand.

When collection is requested, get the current analysisVersion and fingerprint. Use `emenda_submit_exam_mistakes` only if authorized. Supply expectedVersion (0 initially), fingerprint and questions. For each include questionId UUID, statement, studentAnswer, referenceAnswer, explanation, evidence, outcome and regions. Use incorrect, correct or unknown. Keep unreadable final answers null and unknown. Avoid duplicating a parent question and its subparts.

Use the page UUID as sourceId for each region. Give upright normalized x0, y0, x1, y1 with positive width and height. In page order include the question number, conditions, diagrams, final response and any needed continuation. Avoid neighboring answers. An incorrect outcome enters the mistake book immediately. Correct and unknown outcomes add no mistake. Check the collected count in the receipt. A preview or read-only request ends before submission.

## Optional evidence capture

Follow the shared emenda-exam-records guide and discover available operations for this grant. Candidate intake can proceed on its own. Only when saving response evidence is requested and authorized, use `emenda_get_exam_record` for existing positions and gaps if available. Limit capture to areas actually inspected, including correct subparts. A whole-question mistake does not establish the status of each blank. Preserve unknowns. Never infer full coverage from selected mistakes.

Use `emenda_validate_exam_record` if permitted and `emenda_save_exam_record` for authorized additions. A paper with no candidates needs no candidate submission. Verify saved scope and refresh changed baselines. With both candidate and record write permissions, submit one direct candidate per whole question. Keep a single questionId across its positions. A legacy single position can use recordReference with revision and stableId. For an inspected scope use the following top-level member.

```json
{"recordReference":{"revision":4,"questionStableId":"q1","positions":[{"stableId":"p1"},{"stableId":"p2"}]}}
```

Use stable IDs from the provider. Omit roles to obtain focus, context or undetermined. A focus identifies evidence to inspect. It never establishes an error or its cause. If an override is essential include a short reason. Use an empty array for question only. Missing, illegible and unfinished work have distinct meanings. Preserve original marks independently. Do not infer mastery from credit. Legacy roles error, partial, context and pending are supported for older clients. Omit the reference for candidate-only or staged requests. Never copy private evidence into the candidate payload.

Inspect recordAssociation.state separately from the candidate receipt. A link identifies the source evidence. Read back partial and pending scopes when authorized. Preserve conflicting text, inspect repeated answers by region and refresh rejected references. Recover lost receipts before resuming. Reuse an existing candidate's exact question ID and regions. Never recreate existing or withdrawn items.
