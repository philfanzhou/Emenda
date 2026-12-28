# Candidate links to exam questions and response positions

A single reviewed Mistake Item can cover a whole question or several independently recorded responses. The record keeps the original answer, work, marks, grouping, coverage and learner activity intact. A link identifies the source of an item. It never approves a judgment or changes a review.

## Submit a scope

Use the [direct submission protocol](../Integration/ExamAnalysisProvider.md#optional-record-association) with both candidate submission and record write authority. Use the current exam fingerprint, analysis version and private record revision. Submit exactly one candidate. Omit `recordReference` for a candidate-only request. The legacy `{"stableId":"p1","revision":4}` continues to require an exact, unambiguous answer on a current source. The alternative shape is illustrated below.

```json
{
  "recordReference": {
    "revision": 4,
    "questionStableId": "q17",
    "positions": [
      { "stableId": "p1", "role": "error" },
      { "stableId": "p2", "role": "partial" },
      { "stableId": "p3", "role": "context" },
      { "stableId": "p4", "role": "pending" }
    ]
  }
}
```

Use an empty `positions` array for a question-only link. It makes no claim about individual positions. A nonempty array names up to 200 distinct positions in that question, including positions under subparts. Supply only the two fields shown per entry. The roles express the submitted analysis.

| Role | Meaning |
| --- | --- |
| `error` | The candidate identifies a possible error here. |
| `partial` | The candidate concerns part of this response. No numerical credit follows from this role. |
| `context` | The response helps explain the item and can be correct. |
| `pending` | Keep this proposed position for inspection without a position link. |

The service resolves the IDs inside the authorized learner, subject, archive and pinned revision, then resolves the business item through the current extraction job. The client cannot provide a mistake UUID, link status, review decision or confirmation. Retired targets, cross-question membership, reused business identities, conflicting prior bindings and malformed requests get the same generic rejection. The existing extraction checks also reject a repeated region set under a new UUID. An existing single-position association can be expanded under the same business item when the original position is retained and supported. Previously attached members cannot be dropped or silently reassigned. A pending role can be resolved in a fresh submission.

## Evidence and independent readings

For the scoped form, a source descriptor must match the page identity, version and digest. A candidate region must contain the bounded record area it cites. A page alone cannot establish the scoped association. A crop covering a bounded anchor of another question or outside the selected scope fails the boundary check. The question needs a supported prompt or response anchor. A supported response on its own cannot grant a sibling position.

An individual response needs an independently distinguishable current area. The optional `emenda.locations` evidence for a response or drawing can narrow a cited fact on its own page. A blank can use its expected answer area, and unfinished work can use its working area. A supplementary citation cannot move a response to a new page or outside a cited region. An overlapping response, a repeated answer with only page-level support, an unresolved alignment or an explicit pending role can leave a member pending. Never upgrade an approximate region to a verified crop.

The service compares a single linked error or partial answer with the original candidate text. A difference yields `conflict` while preserving both readings and the identity link. An exact comparison yields `match`. Multi-position, supporting, uncertain and pending answers retain `unknown` because the candidate has one transcript for the whole question.

## Outcomes and private readback

The direct receipt contains only `recordAssociation.state` and the generic `record_reference_rejected` code on rejection. It provides no record read authority.

| State | Effect |
| --- | --- |
| `rejected` | No candidate or private change from this request. |
| `pending` | The submission can proceed without a verified record link. |
| `partial` | The question link is present. One or more named members remain pending. |
| `linked` | All requested identities are linked, including the question-only case. Text review may still be needed. |

The private questions view returns `candidateScopes` for the pinned slice. The stored format is a v1 `extensions["emenda.candidate-scopes"]` object keyed by business item UUID. Its values have this shape.

```json
{
  "questionStableId": "q17",
  "scope": "positions",
  "positions": [
    { "stableId": "p1", "role": "error", "state": "linked", "transcription": "unknown" },
    { "stableId": "p2", "role": "partial", "state": "linked", "transcription": "unknown" },
    { "stableId": "p3", "role": "context", "state": "linked", "transcription": "unknown" },
    { "stableId": "p4", "role": "pending", "state": "pending", "transcription": "unknown", "reason": "requested_pending" }
  ]
}
```

The question-only shape has `scope: "question"` and an empty array. Pending reasons are `requested_pending`, `unresolved_alignment` and `no_unique_region`. Use stable IDs to match members. Order carries no meaning. The extension records the analysis at association time. Only service-authored verified `externalLinks` on the corresponding containers establish a binding. Always check `linkDrift` before using a historical association as current.

## Retry and lifecycle

Retry a lost response with the identical direct request and request ID. A link-only update for an existing candidate in an open job must retain the extraction identity and content and use current sources and versions. Equivalent links and scope metadata do not add a revision. The business item, record changes and receipt commit in one transaction.

Read and review alone leave the pinned revision intact. The next authorized capture matching the linked question reconciles its links together through service corrections. Confirmation changes the kind to `mistake`. Withdrawal, rejection or disappearance supersedes the link. Prior values, the historical scope and untouched siblings remain available. Replaying the same capture reuses its receipt.

`CandidateScopeTests` covers repeated text, conflicting regions, role handling, old-link promotion and forged authority. `ExamCandidatesPostgresTests.ScopedCandidateHasOneReviewAndOneReplayableLifecycle` exercises the private readback and both confirmation and withdrawal against a synthetic archive in the [dedicated test database](../../CONTRIBUTING.md#build-and-test).

## Version 2 focus suggestions

Omit role on each entry to use version 2. The service can link a unique response irrespective of reading certainty. An individual loss suggests focus. Full credit with a completed response suggests context. Indeterminate or shared losses and full credit on an empty line suggest undetermined. A modern override requires reason when it differs. Legacy roles keep their meaning. Read state separately. A focused member can remain pending and a linked member can have an unknown judgment. Neither a score nor a role is a diagnosis. Material may support a secondary region only with a bounded question or response anchor.

Pass candidatePreview to validate_exam_record for an optional read-only crop check with reference (the pinned recordReference) and regions (the proposed candidate rectangles). This tests geometry against the proposed snapshot. On a retry the preview resolves the unique verified service binding on that question. Retired and competing bindings still fail. Submission independently resolves the actual extraction item. It does not reserve the business item or grant authority. Recheck revision, source, lifecycle and both grants at submission. A rejected scope cannot disclose other items.
