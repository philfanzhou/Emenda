# Synthetic decisions during one reading

Each case is independent. The codes below are suffixes of `emenda.exam-record.`. Look up the full ID in the [rule index](rules.md). Warnings and information may describe a valid, incomplete capture. The examples show the relevant check, not every finding in a response.

## One mark, two answers

A physics problem asks for speed and distance in two spaces. A single annotated 2/2 spans both. Record two response positions with separate observed writing and one shared mark whose `appliesTo` contains both refs. With one member expect `shared_mark_cardinality`. Fix the membership or use an ordinary position mark if the evidence covers just one space. A check with no known numerical value is evidence, not an invented 2/2.

## Shared credit and a control

A chemistry problem has three locations, a recorded total of 5/7 and a direct 1/2 for the first location. Keep a single residual 4/5 covering the other two together when the scope supports that deduction. Do not split it into two invented values. Reusing the entire 5/7 as the derived group triggers `control_score_reuse`. Count the control once and identify the derivation as dependent on that control. Two overlapping same-basis groups cause `duplicate_group`. Remove the duplicate membership.

## Reading, solution and review

A graph label could read B or D. Keep the reading pending with `uncertainty` set to `competing_readings`, identify both readings in the note, and cite the page. Expect `pending_review`. An answer key of D belongs in `referenceAnswer`. It proves nothing about the letter the learner wrote. Do not choose D by majority vote or assert verified status. Self-asserted authority can yield `false_confirmation`. Reopen the original region or leave the alternatives pending.

A visible original deduction of −1 remains in `originalMarking`. A reviewer who suggests an alternative score uses `reviewMarking` and marks an estimate as `estimated`. Expect `estimated_score`. Keep the estimate out of official totals. A documented human correction applies only to the exact field it confirms. Preserve both the original deduction and its correction. A confirmed key does not confirm the transcript.

## Missing or misplaced writing

- Algebra. The learner writes “3x = 9” but leaves the result unfinished. Keep this in `process`, record `no_final_answer`, omit `finalAnswer`, and expect `work_without_final_answer`. Do not supply 3 from the solution.
- English. The answer is legible below the intended box. Preserve the verbatim answer, its true location and `answer_outside_box`. Retain the same-named warning. Do not move the answer into the box or count the question twice.
- Biology. A missing answer region has a recorded 0/3. Preserve zero and `missing_answer_region`. Missing the corresponding `missingEvidence` entry causes `missing_region_without_missing_evidence`. Cite the observed gap using `missing_region` or `missing_page` as supported. A known missing page has no invented archive identifier.
- Chemistry. An inspected blank line has a margin question “Which reagent?” and a direct 1/1. Preserve `blank_answer_line`, the separate `marginNote` and the awarded score. Transcribing the question into `finalAnswer` causes `response_state_conflict`. Remove that invented answer and leave the disputed evaluation pending.

## Partial evidence over time

Read both pages of a paper. One printed position has no inspected answer yet. Declare the response container with an empty response. Expect `agent_inspection_required` and incomplete coverage. Report inspected pages separately from covered answers. When later evidence proves that one position comprised two independent spaces, reference the predecessor in the prior revision and obtain fresh verified boundaries. Unsupported lineage triggers `stale_lineage`. Preserve the old record and withhold inherited scores and confirmations.

There is no evidence of help on this paper. Leave help, independence, attempts and duration unknown. Expect `unknown_help` for omitted assistance or count. A signed-off note on a separate practice activity says “one hint given”. Record assistance only on that evidenced activity. It does not establish independent performance on this exam. A later review changes evidence, never the number of learner attempts.
