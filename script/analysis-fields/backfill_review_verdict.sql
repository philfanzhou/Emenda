-- Backfill mistake_item.review_verdict from source_detail.historicalAudit (schema 60).
-- Idempotent: only rows with review_verdict IS NULL are updated.
UPDATE mistake_item m
SET review_verdict = jsonb_strip_nulls(jsonb_build_object(
        'verdict', CASE h->>'classification'
            WHEN '误判' THEN 'misjudged'
            WHEN '证据不足' THEN 'insufficient'
            WHEN '未收录真错' THEN 'genuine_error'
            ELSE 'unknown' END,
        'expected', h->>'expected',
        'observed', h->>'observed',
        'reason', h->>'reason',
        'decided_by', 'auto',
        'source', 'historical_audit_v1',
        'note', nullif(concat_ws('; ',
            nullif(h->>'finding', ''),
            nullif('batch ' || (h->>'batch'), 'batch '),
            nullif('page ' || (h->>'page'), 'page ')), '')
    ))
FROM (
    SELECT id, source_detail->'historicalAudit' AS h
    FROM mistake_item
    WHERE review_verdict IS NULL AND source_detail ? 'historicalAudit'
) s
WHERE m.id = s.id
  AND m.review_verdict IS NULL
  AND s.h IS NOT NULL
  AND jsonb_typeof(s.h) = 'object'
  AND coalesce(s.h->>'classification', '') <> '';
