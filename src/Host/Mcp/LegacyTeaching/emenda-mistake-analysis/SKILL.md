---
name: emenda-mistake-analysis
description: Explain an exam mistake from the learner's final response. Use for worked corrections, concrete prevention, independent checks and preparing multi-page mistake candidates.
---

# Explain the first divergence

Use the authorized original, answer card and marking scheme. Compare the student's **final** answer to a verified solution. Identify the first wrong step, quote the specific condition or symbol missed, explain the consequence and show a corrected route. Give a habit to prevent recurrence and a second method to check the result. Separate an observed error from a guessed motivation. Avoid vague labels such as carelessness.

Use the relevant subject example for [mathematics](references/mathematics.md), [physics](references/physics.md), [chemistry](references/chemistry.md) or [English](references/english.md). Each is synthetic. Adapt the reasoning to the paper in hand.

When collection is requested, get the current analysisVersion and fingerprint. Use `emenda_submit_exam_mistakes` only if authorized. Supply expectedVersion (0 initially), fingerprint and questions. For each include questionId UUID, statement, studentAnswer, referenceAnswer, explanation, evidence, outcome and regions. Use incorrect, correct or unknown. Keep unreadable final answers null and unknown. Avoid duplicating a parent question and its subparts.

Use the page UUID as sourceId for each region. Give upright normalized x0, y0, x1, y1 with positive width and height. In page order include the question number, conditions, diagrams, final response and any needed continuation. Avoid neighboring answers. Inspect the single joined picture under separate review authority. Submitting candidates leaves them pending. A preview or read-only request ends before submission.
