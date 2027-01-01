-- psql -X -v ON_ERROR_STOP=1 -v image_path='...' -f legacy-image-evidence.sql
-- ProductIntakeService.StoreImagesAsync (28d9341) verified the input bytes, including pre-existing objects.
-- Schema v28 archived its completed responses. This is historical evidence, not ownership of today's object.
-- Supply a canonical parent object key. Counts cover only the mistake fields listed below.
-- An item can appear in both counts. Student aliases and other services require separate checks.
-- No storage access or database writes. These columns cannot authorize a delete.
WITH candidate AS (
    SELECT :'image_path'::text AS path, regexp_replace(:'image_path', '\.[^./]*$', '') AS stem
), item_paths AS (
    SELECT m.id, p.path
    FROM public.mistake_item_images m
    CROSS JOIN LATERAL (
        SELECT r->>'sourceImagePath' AS path FROM jsonb_array_elements(m.source_regions) r
        UNION ALL
        SELECT i->>'path' FROM jsonb_array_elements(m.content->'images') i
        UNION ALL
        SELECT f->>'path' FROM jsonb_array_elements(m.source_detail->'retainedFiles') f
        WHERE m.source_kind = 'extraction'
    ) p
)
SELECT EXISTS (
    SELECT 1 FROM public.legacy_archive a
    WHERE c.path ~ '^mistakes/intake/[0-9a-f]{64}/[01][0-9]\.(jpg|png)$'
      AND a.source_table = 'product_intake_request' AND a.kind = 'row'
      AND a.reason = 'product_intake_request_retired'
      AND a.source_key = split_part(c.path, '/', 3)
      AND a.payload->>'request_id' = a.source_key
      AND a.payload->'response' @> jsonb_build_object(
          'success', true, 'sourceId', a.source_key,
          'items', jsonb_build_array(jsonb_build_object('imagePaths', jsonb_build_array(c.path))))
) AS historical_intake_receipt_matches,
refs.current_exact_mistake_items, refs.current_related_mistake_items
FROM candidate c
CROSS JOIN LATERAL (
    SELECT count(DISTINCT id) FILTER (WHERE path = c.path) AS current_exact_mistake_items,
           count(DISTINCT id) FILTER (WHERE path <> c.path AND (
               regexp_replace(path, '\.[^./]*$', '') = c.stem
               OR path IN (c.stem || '_thumbnail.jpg', c.stem || '_small.jpg', c.stem || '_medium.jpg')
           )) AS current_related_mistake_items
    FROM item_paths
) refs;
