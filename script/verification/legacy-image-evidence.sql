-- psql -X -v ON_ERROR_STOP=1 -v image_path='...' -f legacy-image-evidence.sql
-- ProductIntakeService.StoreImagesAsync (28d9341) verified the input bytes, including pre-existing objects.
-- Schema v28 archived its completed responses. This is historical evidence, not ownership of today's object.
-- The count is only a snapshot of exact mistake-item references, not Student holds, aliases or other services.
-- Neither column authorizes a delete. No storage access or database writes.
WITH candidate AS (
    SELECT :'image_path'::text AS path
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
(
    SELECT count(*) FROM public.mistake_item m
    WHERE m.source_regions @> jsonb_build_array(jsonb_build_object('sourceImagePath', c.path))
) AS current_exact_mistake_items
FROM candidate c;
