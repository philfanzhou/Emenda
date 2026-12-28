# Normalizing scoring evidence in an exam record

The optional `delta.scoringRules` input describes a printed scoring instruction and the positions where the reader saw a mark or total. Both `validate_exam_record` and `save_exam_record` expand it in `ExamRecordMerge`. A request without this input uses the existing merge path. The [format 1 snapshot](ExamRecords.md) and [score reconciliation rules](ExamRecordRuleCatalogue.md) still apply. No archive grade, annotation or review state is changed.

## A heading that applies across pages

This synthetic delta uses a heading on one page and marks on two subsequent pages. The evidence IDs and response positions already exist in the pinned record. The first target covers all declared positions of question q1. The second covers only two positions in subpart s2.

```json
{
  "scoringRules": [
    {
      "id": "section-b",
      "evidence": ["header"],
      "each": 2,
      "instruction": "2 points each",
      "targets": [
        {
          "question": "q1",
          "checks": ["p1", "p2"],
          "evidence": ["marks-page-2"]
        },
        {
          "question": "q2",
          "subpart": "s2",
          "positions": ["p3", "p4"],
          "earned": 3,
          "maximum": 4,
          "evidence": ["marks-page-3"]
        }
      ]
    }
  ]
}
```

The two checked positions in q1 each receive a reconstructed 2/2. Other unchecked positions have no inferred award. In q2 the reader saw 3/4, but the paper does not identify which answer lost a point. The service keeps one direct 3/4 group covering both positions. If the same target instead specifies a check at p3, the service can derive 2/2 at p3 and 1/2 at p4. It retains the input 3/4 once as the supporting total in the rule history.

## Input and scope

| Member | Meaning |
| --- | --- |
| `id` | Required local identifier for this rule. Reuse the same id, evidence and unit to add further targets in later batches. |
| `evidence` | Required nonempty array of descriptor IDs supporting the rule. Supply the descriptors in the same delta or reference current descriptors in the pinned record. |
| `each` | Optional positive decimal points per position, backed by the cited instruction. Omit when unknown. |
| `targets` | Required nonempty array. Each entry is confined to one question. One rule can enumerate many questions. |
| `targets[].question` | Required question ref. The service resolves submitted aliases against the pinned record. |
| `subpart` | Optional subpart ref inside the selected question. |
| `positions` | Optional nonempty, distinct list of position refs within the selected question or subpart. Omission expands to the currently declared positions there, including nested positions. Use explicit refs for a partial range. |
| `checks` | Optional array of distinct position refs where a full-credit check was observed. An unchecked position has no implied zero. |
| `earned`, `maximum` | Optional nonnegative decimal values for this target as a whole. Zero is explicit. A maximum alone awards nothing. |
| Target `evidence` | Optional additional descriptor IDs for the checks or total, combined with the rule evidence. Cite the pages carrying the marks, including pages separate from the instruction. |
| `basis` | `direct` for observed awards by default. Use `estimated` for review estimates. The service determines which contributions require arithmetic reconstruction. |

A scope never follows page adjacency or a printed number alone. The combined declared inventory determines the expansion. A later batch cannot silently extend the earlier scope to newly added answers. Submit another target to cover them. Keep marks confined to resolved positions. Newly created boundaries remain subject to the same verified evidence requirements as explicitly submitted score groups.

## What the service can derive

The pure `ScoreAllocation` routine takes identifiers, checks, an optional unit, optional totals and already attributed credits. It uses decimal arithmetic without database, page or actor dependencies. The exam adapter resolves identity, checks the evidence and serializes the resulting contributions.

1. Existing position and shared awards, including explicit zeros, consume their own members once. A group already covering those awards consumes them as a unit. The service leaves that group intact. A target cannot take only part of an existing shared award.
2. A stated unit fixes the target capacity. Subtract each existing award and its maximum, then allocate a full unit to each remaining checked position. The service never infers a unit by averaging a total.
3. If only one position remains, a known residual belongs to it. With a known unit, a zero or full residual also determines every remaining value. Otherwise the residual stays in a single group. Without a unit, a known maximum and checks covering all remaining positions can establish one aggregate award. A lone check with no known maximum remains unpriced.
4. A direct total retained without subdivision keeps its basis. Calculated awards carry `reconstructed`. Estimated groups retain `estimated` and never contribute to official totals. A paper marked `unscored` has no official score, including when marking evidence is present. The operation does not infer correctness from an answer, a missing mark or a count of symbols.

For example, a three-position target worth two points each with a total of 4/6 and a prior direct zero of 0/2 leaves 4/4 for the two remaining positions. Each receives 2/2. With a total of 3/6 the remaining positions instead share one reconstructed 3/4. The direct zero remains in its original location in both cases.

## Validation and readback

The service first resolves the proposed inventory in memory. It then checks generated groups against the original pinned baseline through the regular validation, matching and merge path. Unknown references, unsupported fields, inconsistent capacities or totals, overlap within the same scoring layer, conflicting unit prices, stale evidence and unresolved boundaries can reject the entire proposal. A failed proposal has no partial effect. Estimates may overlap original awards. Ordinary evidence and correction authority still apply.

Preview exposes the current expansion in `normalizedChanges.scoringRules` and newly proposed groups in `normalizedChanges.questions`. The snapshot retains the resolved rule targets in `extensions["emenda.scoring-rules"]`, with sorted position and check lists and canonical descriptor IDs. Replay of the same resolved target adds no new award. The pinned questions view projects matching targets under `scoringRules`. Score groups contain the evidence and a note naming the rule. The rule history explains their provenance and is excluded from numerical reconciliation.

The synthetic tests in `ExamRecordScoringTests` cover partial credit, shared awards, existing controls, conflict rejection and unscored papers. `ExamRecordScoringPostgresTests` exercises preview, commit and pinned readback using the test database.

## Evidence controls since record guide 1.2.0

get_exam_annotations returns scoreSources with id, kind, text, earned, maximum and normalized anchor. Strict whole-label matches include half credit and explicitly labelled page and aggregate totals. Checks are unpriced. Treat estimates separately. Free prose containing a fraction is ignored.

Send delta.scoreSources entries such as {"markId":"m1","evidence":"mark-box","positions":["q1.a","q2.b"]}. Use current local position refs across questions, including every member of a shared mark. The descriptor must contain the mark anchor on its current source page. The provider rereads stored annotations under learner and subject scope, binds one page/mark identity once, and stores the normalized binding in emenda.scoring-rules alongside rules. Numeric awards require matching direct credits. For a page or aggregate subtotal supply the exact members including cross-page questions. A subtotal constrains each member once, never adds earned points. Only a closed complement supports residual derivation. Incomplete bounds remain constraints. A contradiction rejects the entire delta. Page adjacency cannot establish membership.

Each non-estimated rule containing each now requires a literal instruction and a bounded region in rule evidence. For example use "instruction":"2 points each". A numeric cap does not prove a unit. The provider checks the phrase, value, provenance and declared scope. It does not perform OCR or verify what the pixels say. Older snapshots remain readable. Send the missing citation before resubmitting a unit. Reprice by supplying refreshRules (existing IDs) with complete replacements in scoringRules. The provider replays recorded rules from direct observations and tracks generated groups. Only unverified derived groups created by the named rule can be discarded. Unaffected direct and shared credits remain. Refresh changes revision, never the original award or archive. Resolve stale annotation sources before reuse.
