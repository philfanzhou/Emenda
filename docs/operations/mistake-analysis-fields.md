# Mistake analysis fields (schema 60)

`20270102030000_MistakeAnalysisFields` adds three nullable JSONB columns to `mistake_item`. Every column is
NULL until analysis fills it; the columns never change read behaviour and require no backfill to deploy.
Each column carries a JSON-object check constraint.

## review_verdict

Analysis verdict for one mistake record.

```json
{"verdict":"misjudged","expected":"D","observed":"D","reason":"学生括号写 D，答题表 Q5=D",
 "decision":"withdrawn","decided_at":"2027-01-02T09:07:35+08:00","decided_by":"user",
 "source":"user_feedback_20270102","note":""}
```

`verdict`: `genuine_error` | `misjudged` | `insufficient` | `pending` | `unknown`.
`decision`: `keep` | `withdrawn`.

`script/analysis-fields/backfill_review_verdict.sql` copies existing
`source_detail.historicalAudit` records into this column (误判 → `misjudged`, 证据不足 → `insufficient`,
未收录真错 → `genuine_error`). It only fills NULL rows and is safe to run repeatedly. Review-specific
decisions (for example a user-approved withdrawal) can be added by updating the same object.

## crop_verdict

Quality verdict for the stored mistake image.

```json
{"ok":false,"issues":["missing_answer","wrong_region"],"note":"只裁到 Q8 选项区",
 "needs_recrop":true,"checked_by":"audit_v1","checked_at":"2027-01-01T00:00:00+08:00"}
```

Use `script/analysis-fields/apply_crop_verdict.sql` with a session-local
`crop_verdict_import(item_id uuid primary key, verdict jsonb not null)` table loaded from the analysis
output. It only fills NULL rows.

## crop_recipe

How the stored mistake image was composed.

```json
{"version":1,"unit":"norm","parts":[
  {"order":1,"label":"extraction_region","imageId":"2a27ac1b-…","rect":[0.236,0.243,0.809,0.296],"rot":0}
],"source":"extraction_snapshot v3","note":"Extraction regions, not a final composite recipe"}
```

`script/analysis-fields/backfill_crop_recipe.sql` derives one part per normalized extraction region from
the latest revision snapshot. Legacy rows without an extraction job stay NULL.

## Rollback

`Down` drops the three columns and their constraints; the contents are lost. Prefer keeping the columns —
they are nullable and ignored by older readers.
