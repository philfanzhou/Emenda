-- Backfill mistake_item.crop_recipe from the latest extraction revision regions (schema 60).
-- Parts use normalized [x0,y0,x1,y1] coordinates and the source imageId resolved from the job sources.
-- Idempotent: only rows with crop_recipe IS NULL are updated.
WITH latest AS (
    SELECT DISTINCT ON (job_id) job_id, version, snapshot_json
    FROM extraction_revision
    ORDER BY job_id, version DESC
),
candidates AS (
    SELECT m.id,
           l.version,
           jsonb_agg(jsonb_build_object(
               'order', r.ord,
               'label', 'extraction_region',
               'imageId', src.img,
               'rect', jsonb_build_array(r.reg->'x0', r.reg->'y0', r.reg->'x1', r.reg->'y1'),
               'rot', 0) ORDER BY r.ord) AS parts
    FROM mistake_item m
    JOIN latest l ON l.job_id = (m.source_detail->>'jobId')::uuid
    JOIN LATERAL (
        SELECT q->'question' AS question
        FROM jsonb_array_elements(coalesce(l.snapshot_json->'questions', '[]'::jsonb)) q
        WHERE q->'question'->>'id' = m.source_detail->>'questionId'
        LIMIT 1
    ) qq ON true
    CROSS JOIN LATERAL (
        SELECT reg, ord
        FROM jsonb_array_elements(coalesce(qq.question->'regions', '[]'::jsonb)) WITH ORDINALITY t(reg, ord)
    ) r
    LEFT JOIN LATERAL (
        SELECT s->'path'->>'imageId' AS img
        FROM jsonb_array_elements(coalesce((SELECT sources_json FROM extraction_job j WHERE j.id = l.job_id), '[]'::jsonb)) s
        WHERE s->>'id' = r.reg->>'sourceId'
        LIMIT 1
    ) src ON true
    WHERE m.crop_recipe IS NULL
      AND m.source_kind = 'extraction'
      AND m.source_detail ? 'jobId'
      AND m.source_detail ? 'questionId'
    GROUP BY m.id, l.version
    HAVING count(r.reg) > 0
)
UPDATE mistake_item m
SET crop_recipe = jsonb_build_object(
        'version', 1,
        'unit', 'norm',
        'parts', c.parts,
        'source', 'extraction_snapshot v' || c.version,
        'note', 'Extraction regions, not a final composite recipe')
FROM candidates c
WHERE m.id = c.id AND m.crop_recipe IS NULL;
