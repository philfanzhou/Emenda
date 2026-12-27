---
name: emenda-exam-grading
description: Grade an exam from final answers and a marking scheme. Use for independent estimates, recorded scores, section reconciliation and conditional recovery analysis.
---

# Grade from final evidence

Use `emenda_get_exam` and the authorized originals. Locate the final answer on each page or linked answer sheet. Treat cancellations and working separately. When two answers remain plausible, describe the ambiguity without choosing one. Record the rubric or source supporting each deduction.

Preserve school scores including zero. Mark missing values as unknown. For sections A and B sum earned scores only when both earned values are known. Sum maxima independently. Check bounds, comparable denominators and exhaustive coverage. Reconcile rounding explicitly. Do not infer a per-blank deduction from an overall loss.

A provisional score must stay labeled. Under explicit score permission only, send `emenda_save_exam_score` with the current scoreToken, provenance school or provisional, and score and maxScore or scoreA, maxScoreA, scoreB and maxScoreB. Reload on conflict. Preserve an established disagreement for teacher review. Re-read the score and token after writing.

Separate points potentially recoverable by reading the prompt, checking signs, units, or substituting back from points that require new understanding. Count each lost point at most once. Show the conditional sum beside the recorded result without adding it to the earned total. For a read-only or preview request, stop at the proposed assessment.
