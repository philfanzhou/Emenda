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

## Material readiness (schema 59)

The archive page receipt binds the student and the original upload digest. Saving an
ordered set of pages does not wait for orientation. A pending page holds its source
in emenda/orientation/. Only the authorized display routes may show temporary bytes.
They send X-Image-Pending while the viewer should refresh. Consumers must use the
current content digest for extraction and the original digest for duplicate checks.

Concurrent retries of the same upload in one scope share an image identity and one
current file. A conflict on either the image ID or the handle requires checking both
identifiers on the committed row. A retry can resume an unfinished write without
creating a second image. Verify this with the concurrent enqueue PostgreSQL test.

The archive publisher resumes from worksheet_page.pending_image. It installs the verified
file metadata and binds archive copies before clearing the last pending page. The database
queues eligible exams and worksheets once, preserving the time when the trigger first
admitted the batch. Invalid or unfinished pages block the entire batch. An uncertain result
passes after publication. Old pages stay readable without new work.

Direct extraction and supplement receipts still wait up to 40 seconds per owned file.
On 503 orientation_pending retry with the same request identity. Invalid media returns
422. Shared inputs require the authorized Studia revision, digest and completed status.
Legacy receipts without an orientation field still require valid published dimensions.

Deploy the owner before updating consumers. Before rollback, stop intake and drain pending
pages. Retain the verified database and object backup together. A schema 58 binary cannot
read schema 59. Do not downgrade with pending pages.

## Terminal image failures

A failed receipt returns HTTP 422 invalid_image. On an archive save the response
includes one-based positions. Retry and in-flight states still allow immediate
submission and hold analysis. Exam and worksheet detail and list records include
imagesPending and an ordered failedPages array. A zero UUID marks a page without
a terminal error. For a failed page, upload one new image and PUT the existing
archive with replaceFailed set to the failed receipt UUID and pages containing
only the new receipt. The owner checks the archive, caller, old receipt, duplicate
rules and any exam annotation before moving the page claim. Other pages, scores,
archive time and ID stay unchanged. A stale request gets 409. Refresh the record
before another attempt. No extraction can start with an unpublished page.
The collector releases failed receipts older than one hour after all archive
references are gone. No schema or credential change is required.
