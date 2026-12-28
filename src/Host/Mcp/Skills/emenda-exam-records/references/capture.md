# Private record protocol

## Read

Use the active Ruoyu connection. Calls carry an authorized `examId`, a UUID `requestId` and a string `payload` containing a JSON object. Keep identity and authority out of that object. Query `emenda_get_exam_record` with `{}`. Stop on revocation or `record_unavailable`. Ask only for the permitted range of evidence.

- For `recordState = empty`, start from the returned `evidenceBaseline` and use `expectedRevision = 0` for a first capture. A missing extraction, report or mistake is valid. A denied read is never an empty baseline.
- For `available`, pin the returned revision in every `pages` or `questions` view. Follow opaque cursors with that same revision and view. Compare `outstanding`, `sourceDrift` and the four independent coverage slices. The declared inventory can itself be incomplete.
- Check `versions.documentFormat`, `versions.ruleCatalog.current` and `versions.guidanceBundle`. Distinguish those from a snapshot's `appliedRules` and `recordedGuidance`. In `compatibility`, list only supported `documentFormatVersions` and `ruleCatalogVersions`. To pin this guide provide the verified `guidanceBundle` object with name, version and digest. Explicit null requires no offered guide. Omission accepts the offered release. On `incompatible_format`, `incompatible_rules` or `incompatible_guidance`, stop, reload supported releases and check the base before resuming. Never strip a pin to bypass a mismatch.

## Prepare one scoped delta

Inspect authorized originals with `emenda_get_exam_page` when available. Capture only inspected facts, plus known missing containers and precise reasons for gaps. Never require a guessed answer, fabricated time, per-question confirmation or guessed help. Separate an actual new attempt from a reanalysis. The schema describes the saved snapshot. Send only the following changes.

- `recordContext` belongs to trusted activity sources. Read those facts when permitted. Omit this block from agent submissions. An exam date supplies no duration. Absence of help evidence does not mean independent completion.
- `evidence` with local id, pageId, sourceVersion, sourceDigest, locator and optional note. Copy the authorized page version and digest. Distinguish a page or approximate coarse_region from a service-verified crop. Never supply inline images or arbitrary URLs.
- `questions` with local refs and optional subparts, responsePositions, marks, groups and observations. One position represents one required answer. Preserve case, signs, units, working and uncertainty. For existing positions use the pinned base identity. Never invent stable IDs or reuse retired ones.

A submitted fact has `value`, `origin`, `evidence` (descriptor IDs) and optional `note`. Use `transcription`, `derivation` or `review` as supported. A permitted `correction` also needs `supersedes` with exact prior JSON Pointer path and evidence. Corrections preserve unrelated facts. Never supply status, recordedBy, recordedAt, coverage, externalLinks or human confirmation. Leave disputed alignment pending. Do not change marks, score membership or lineage in the blocked scope. Use fresh verified evidence before proposing a split or merge.

## Example delta

This synthetic one-page example shows the `delta` alone. Replace the three placeholders with the same baseline page's `pageId`, `sourceVersion` and `digest`. The answer and identifiers below are examples, never defaults. For a new question identify the printed `paperSection` and `printedNumber`. Supply `printedPath` on each subpart and `printedLabel` on each position when observed. If anchors are missing or the match is disputed, do not invent them. Leave the affected scope pending and inspect the findings. Match returned containers by reference and stable identity. Question and subpart array order cannot identify a container.

```json
{
  "evidence": [{
    "id": "ev", "pageId": "<pageId>", "sourceVersion": "<sourceVersion>",
    "sourceDigest": "<digest>", "locator": { "kind": "page" }
  }],
  "questions": [{
    "ref": "q1",
    "paperSection": { "value": "A", "origin": "transcription", "evidence": ["ev"] },
    "printedNumber": { "value": "1", "origin": "transcription", "evidence": ["ev"] },
    "responsePositions": [{
      "ref": "p1",
      "printedLabel": { "value": "a", "origin": "transcription", "evidence": ["ev"] },
      "response": {
        "state": { "value": "answered", "origin": "transcription", "evidence": ["ev"] },
        "finalAnswer": { "value": "3 m", "origin": "transcription", "evidence": ["ev"] }
      }
    }]
  }]
}
```

## New boundaries and marking

Use fresh verified crops for marks or scoring membership on newly created boundaries. If the originals provide only page-level evidence, capture the observed positions first. Read back their exact identities and check that the boundaries are resolved. Only then propose clearly attributable marks against existing positions with evidence. Never invent a crop, transfer predecessor scores or replay a rejected mark without satisfying its evidence requirement. Leave any unmet requirement pending.

## Preview or save

Use `expectedRevision`, `formatVersion` 1, `baselineDigest` from the summary, `delta`, and optional `compatibility`. A validation request additionally requires private read access. It does not stage or commit. Split long previews into complete question ranges and report any missing comparisons. Report validation is a separate tool.

Add a unique UUID `requestKey` for an authorized direct save. A save grant never implies read or validation. Where read access is absent, never fabricate a baseline or infer private progress from a receipt. A rejected batch changes nothing. Use findings to repair just the affected scope. For stale evidence or revision, read the current permitted material before preparing a new delta.

For a staged record save, serialize the complete delta once in UTF-8. Keep the same requestId and requestKey. Use record-specific stages with lowercase SHA-256 digests.

1. `begin` with expectedRevision, formatVersion, baselineDigest, length, whole delta sha256 and optional compatibility. Respect the session limits. For deltas over 4 MiB save complete ranges separately, refreshing revision and baseline between writes.
2. `part` with zero-based part index, unpadded Base64URL data and the part sha256. Use the negotiated part size up to 24,576 bytes.
3. `commit` with the whole delta sha256. Only a committed outcome counts. Check requestKey, requestDigest, revision, changed, savedScope, outcomes, reconciliation and remainingGaps. Compare the committed revision with the intended range.

After a lost reply, preserve the original outer `requestId` and inner `requestKey` for both receipt lookup and exact replay. Use `receipt` on that save tool with those identifiers and the staged whole digest if applicable, or retry the exact original request. Pending is not success. Never retry an ambiguous outcome under a different key. A new actor uses a fresh authorized read to find remaining work and a fresh key for that work. A record receipt covers only the submitted scope. Read the record again for full coverage.

Never submit an empty candidate batch. A candidate carrying a recordReference requires both candidate submission and record save grants. Linking never confirms a candidate or confers private read. Record evidence is separate from report publication and official scores.

## Locations and marks

Add these optional arrays inside the same delta. Each target names a current or submitted local ref. Each evidence ID names a descriptor on a pinned source. Use upright normalized x, y, width, height in record regions. Candidate regions use corner coordinates instead.

```json
{
  "locations": [
    {"target":"q1","purpose":"question","evidence":["prompt"]},
    {"target":"p1","purpose":"answerArea","evidence":["printedLine"]},
    {"target":"p1","purpose":"response","evidence":["writing"]},
    {"target":"p1","purpose":"marking","evidence":["tick"]}
  ],
  "scoringRules": [
    {"id":"unit1","evidence":["heading"],"each":2,"instruction":"2 points each","targets":[
      {"question":"q1","positions":["p1","p2"],"checks":["p1"],"earned":3,"maximum":4,"evidence":["tick","subtotal"]}
    ]}
  ]
}
```

- Use question, material and reference on questions or subparts. Use answerArea, response, drawing and working on individual positions. Use marking for grading evidence and sharedArea for undivided space. One binding per target and purpose can cite several regions. Keep original fact citations. Never convert shared space, a missing answer card or an unreadable answer to a blank.
- Review locationReview.tasks. Inspect the original when two answers on a page look identical. Bind separate tight regions only when observed. Leave unresolved evidence pending. No invented coordinates or guessed transcriptions.
- Cite the printed unit and actual checks. List only the checked positions and keep the inspected scope explicit. A check alone has no unit. Preserve a subtotal once. Here p1 earns 2 and p2 earns 1 by subtraction. Several unresolved positions share a residual unless the arithmetic fixes each one. Omit unknown amounts. Use target basis estimated only for estimates. Do not price unscored work.
- Read normalizedChanges and inferredGroups before saving. Never resubmit generated groups as new observations. On a size error validate smaller coherent ranges, then refresh the baseline between saves.

## Correct, price and inspect

1. Read locationReview.positions and tasks. When two different answers overlap, replace each stale area with a tight observed region. A locations entry can specify mode replace, remove as an array of current evidence IDs, evidence as new IDs, and reason as a short explanation. Use mode withdraw and an empty evidence array to retire a bad citation. Use add for a second area. Preserve confirmed work. Shared material can support an extra crop only alongside a dedicated question or response anchor.
2. Read scoreSources on get_exam_annotations. Bind original numeric awards to direct groups. Send delta.scoreSources entries with markId, evidence (one descriptor ID enclosing that mark) and positions (explicit local refs). Include every applicable subtotal and tick once. A shared check stays one source. Never assert an earned total computed by subtraction. Use a bounded heading citation and literal instruction for each. Without a printed price omit each. Use refreshRules with rule IDs for explicit repricing. Resolve conflicting totals before capture.
3. To check a proposed crop, supply top-level candidatePreview with reference (the pinned recordReference) and regions (sourceId,x0,y0,x1,y1) on validate_exam_record only. Recheck revision before submission. Absence of a unique region leaves a member pending. Omit role to request deterministic focus, context or undetermined. A role is never a learning verdict. Only submit a supported error claim after inspecting the work and the answer key. Keep missing explanations unknown.
