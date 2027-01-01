# Image normalization before admission

## Owner-published orientation

Enable only after deploying StructaDoc v2 on the private network. Set
`Orientation__Enabled=true`, `Orientation__Endpoint` (StructaDoc origin),
`Orientation__ApiKey` (dedicated image:orient grant) and
`Orientation__S3Origin` (same trusted path-style S3 origin as StructaDoc).
Supply credentials through protected configuration. Never log the grant or signed URLs.

The feature is off by default. Existing rows stay unqueued. Newly admitted originals
are processed from the current content digest with an independent operation and
attempt. Auto may return unchanged upright/uncertain JSON or verified normalized
and/or rotated JPEG/PNG bytes. Explicit clockwise corrections are bound to the
same source revision. Staged files are read back before a single guarded publication.
A stale lease or changed source cannot publish. A crash leaves the old file current
or the new file committed. Retired files remain eligible for delayed cleanup.

Defaults under Orientation are Concurrency 2, HttpSeconds 40, WriteSeconds 30,
LeaseSeconds 90 and SignatureSeconds 120. HTTP 429 honors Retry-After with jitter.
Transient attempts back off for 5, 15, 30, 60 and 300 seconds then 15 minutes.
Invalid media stops. Five consecutive service failures or an authorization error
pause the instance. A 30-second health probe permits a single real call before
recovering affected service retries. Monitor queue age (5/30 minutes), saturation
(over 20% in five minutes, minimum 20 calls), outages (2/10 minutes) and cleanup
overdue by 24 hours. Disable intake and drain before rolling back to old readers.
Retain the additive schema, current image objects and protected database backup.


Emenda accepts JPEG, PNG, WebP, BMP, HEIC/HEIF and AVIF up to 30 MiB per image
within each endpoint's aggregate limit. StructaDoc enforces decoded size (16,384 per
edge and 52 million pixels), single-frame and output limits (8,192 per edge, 16
million pixels, 15 MiB). Unchanged JPEG/PNG can retain display EXIF.

The original upload digest identifies replays. Worker input is isolated per owner
and digest in emenda/orientation/. Only verified bytes enter immutable worksheet,
extraction, supplement and replacement records. Shared sources use Studia's
revision and content digest. Existing marked material keeps its coordinate basis.
No background task is created solely by processing a page. Legacy synchronous
receipts require a completed file. Intake can wait up to 40 seconds per owned file
with no orientation transaction open. On 503 orientation_pending retry the same
submission. Persisted image work continues independently. Invalid files fail with
422. Abandoned initial writes and terminal staging records are collected after one
hour. Disable new uploads before draining and rolling back. Restore matching
database and objects when reverting to an older strict schema reader.
