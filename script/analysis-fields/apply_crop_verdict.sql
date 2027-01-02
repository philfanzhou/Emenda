-- Apply crop quality verdicts prepared by an analysis run (schema 60).
-- The caller creates a session-local input table and fills it from the analysis output, for example:
--   CREATE TEMP TABLE crop_verdict_import(item_id uuid PRIMARY KEY, verdict jsonb NOT NULL);
--   \copy crop_verdict_import FROM 'crop_verdict_import.csv' WITH (FORMAT csv, HEADER true)
--   \i script/analysis-fields/apply_crop_verdict.sql
-- Idempotent: only NULL rows are filled and only JSON objects are accepted.
UPDATE mistake_item m
SET crop_verdict = i.verdict
FROM crop_verdict_import i
WHERE m.id = i.item_id
  AND m.crop_verdict IS NULL
  AND jsonb_typeof(i.verdict) = 'object';
