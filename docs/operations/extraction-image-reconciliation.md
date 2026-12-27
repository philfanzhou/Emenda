# Extraction image reconciliation

The normal extraction cleanup queue owns registered objects. The daily reconciliation worker finds
physical objects that survived without a queue entry, for example after a failed restore or a test
fixture teardown. It never infers permission to delete from a missing job.

## Operation

Set `Emenda__ImageReconciliation__Mode` on the Host and restart.

- `Audit` is the default. It records observations in PostgreSQL without deleting storage objects.
- `Off` stops this new worker. Existing job deletion, image relocation and variant processing continue.
- `Automatic` enables conditional retirement of eligible objects. Earlier audit observations count
  toward the waiting period. Use only with exclusive ownership of both extraction namespaces, a
  matching database, a private bucket and a store that enforces conditional GET and DELETE with
  If-Match. Verify a mismatched ETag returns 412 on a disposable object before enabling it.
  Other consumers that keep independent references to these paths must use audit mode.

The first pass waits two minutes after startup. Subsequent passes run every 24 hours.
A PostgreSQL advisory lock excludes overlapping passes. Each pass has a ten minute budget and
lists current visible objects under `mistakes/extractions/` and `emenda/analysis-jobs/` in pages
of 500. Truncated listings without a valid continuation token, repeated keys or cursors, storage
failures and inventories above 100,000 keys abort the listing before any deletion. No bucket
lifecycle rule is installed. Non-current versions remain under the bucket owner's retention policy.

## Protection rules

1. Match generated job keys using the extraction path parser, including known display variants.
   Never follow redirects or delete a prefix or an entire family. Worksheet and exam pages,
   new mistake-image addresses, shared student uploads, homework and question-bank paths are
   outside both inventory roots. Malformed addresses are ignored.
2. Protect the whole job when referenced by active or archived tasks, the existing cleanup queue,
   retained mistakes, revisions, withdrawals, proposals, supplements, image mappings, variant
   generation, legacy data, exams or reports. Keep files without a matching deletion receipt,
   retained confirmed mistakes, unknown filenames, files written after the deletion and objects
   outside the size budget for review. No automatic retirement of historical unknown originals.
3. Require a second observation at least seven days after the first. A changed ETag, length,
   modification time, storage scope or eligibility starts a fresh window. Disappearance or a
   returning reference cancels the observation. A restored database needs a fresh audit before
   automatic mode is re-enabled.
4. Read the exact version, commit the recovery bytes and media type, then verify the persisted
   SHA-256 and length in PostgreSQL. Under the same per-job lock used by normal deletion, verify
   the receipt, identity and references again. Delete only that physical key with If-Match and
   check it is absent. Failures retain the backup and are retryable. The pass attempts at most
   40 objects or 32 MiB, with a 12 MiB per-object limit.

## Monitoring and recovery

Use the private database with a read-only account. Status counts contain no student identifiers.

```sql
SELECT status, count(*), sum(length) AS bytes, min(first_seen) AS oldest,
       max(last_seen) AS last_observation, sum(octet_length(backup)) AS stored_bytes
FROM image_reconciliation GROUP BY status;
```

`review` needs an ownership check. Investigate old manifests, external consumers, imports and
database restoration history. A missing reference alone never authorizes removal. `waiting`
tracks a candidate with a receipt. `removed` records a confirmed conditional delete.
`preserved` retains recovery data when the object changed or vanished, or protection returned.
A lost response may leave a backup even if the source was removed. Recheck storage and database
state before taking action. Watch repeated warnings, stale observations and backup growth.
Logs identify candidates by opaque ID. Never publish keys, recovery bytes or private manifests.

To recover, set the worker to `Off` and wait for any running pass to finish. Verify the deployment,
bucket and key, read the receipt by ID, and compare `encode(sha256(backup),'hex')` with `sha256`.
Restore the bytes with the recorded content type only if the key is still absent, using a conditional
create. Verify length and SHA-256 on readback. Reconcile any business reference before returning
to audit mode. Restore custom metadata from the operator's bucket backup if required.
The service never automatically expires recovery bytes. Restrict database and backup access and
include them in the operator's capacity, retention and privacy reviews.
