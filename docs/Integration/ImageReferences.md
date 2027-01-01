# Image identity and storage

Schema 57 registers the storage handles of existing receipts under UUIDs. The `image` record identifies the image and its current file. A full-size `image_file` owns the storage key. Display files have separate file UUIDs and point to the full-size file via `source_file_id`. Old receipt aliases can address the same physical object. Never authorize deletion by counting catalog rows alone.

The job source, supplement, revision, withdrawal, mistake region, content and retention JSON columns now carry structured references in the existing image slots. An Emenda reference carries provider and imageId. A Studia reference also retains the owner and source role needed after removal. The compatibility views project handles for older readers, API formatting and cleanup locks. The adapter keeps existing archive locations and outstanding cleanup receipts. It does not move Emenda objects.

Studia manages its own bucket. Send a stable source ID in `Idempotency-Key` during admission. Validate the returned descriptor without requiring an object key. Read bytes with a matching job hold and revision. Publish a correction with the expected revision and retain the pending output digest until the new description commits. After an interrupted publication, verify the exact next revision before resuming. Unrelated updates must fail closed. Releasing a job never deletes the original directly.

## Upgrade

Back up the database and object storage together with writers paused. Restore to an isolated database first. Run the candidate with `--upgrade-known-db --database NAME`. Compare ordered job, revision, supplement and mistake rows through their respective `_images` views with the pre-upgrade tables, including withdrawn and retained records. Validate the current-file join for every image, compare the object inventory and preserve pre-existing missing-object evidence. Run the upgrade a second time to verify the schema with no changes.

Roll out this reader before Studia stops returning storage keys. Do not mix version 56 writers with version 57 data. On failure stop writers and restore the matched snapshot and prior artifact. Preserve publication and assessment evidence.


For the offline file catalog, pass a private JSON inventory keyed by exact object key with hash (lowercase SHA-256), size (bytes) and mime (media type) from the verified object backup. Install psycopg 3 and set `EMENDA_PG_DSN`. Run `python3 script/verification/image-catalog.py manifest.json --database NAME` for a transaction that rolls back. Resolve every missing address against business references and retirement receipts. Repeat with `--apply` after review. This command records the physical inventory and parent relationships without creating access grants or deleting objects.
