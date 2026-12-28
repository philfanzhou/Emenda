# Private paper record revisions (schema 50)

Storage and sizing report for `paper_record_revision`, added by migration `20261228000000_PaperRecordRevisions` for [E03 (#221)](https://github.com/philfanzhou/Emenda/issues/221). The body format is specified in [the private exam record specification](../design/ExamRecords.md); the cross-repository wire contract `ruoyu.study/exam-record/v1` defines revisions, request keys, digests and receipts.

## Table definition

`paper_record_revision` holds complete, independently readable snapshots of one learner's archived exam. Searchable identity, revision, request metadata and audit columns live outside the versioned body; activity context, position lineage and fact provenance stay inside the `jsonb` body.

| Column | Type | Null | Meaning |
| --- | --- | --- | --- |
| `student_id` | `text` | not null | Archived-exam owner; first half of the constrained scope. |
| `exam_id` | `uuid` | not null | Archived exam; second half of the constrained scope. |
| `revision` | `integer` | not null | Monotonic business revision within the scope, starting at 1. |
| `format_version` | `smallint` | not null | Format of the stored body, at least 1; matches the body's `formatVersion`. Currently `1`. |
| `request_key` | `uuid` | not null | Idempotency key of the logical write that produced this revision. |
| `request_digest` | `text` | not null | Lower-case SHA-256 hex bound to the logical write that produced this revision: the whole-body digest of a staged save or the delegated payload digest of a direct save, as the wire contract defines the receipt `requestDigest`. It is not the digest of the stored snapshot body, which the write path reports separately as the receipt `digest` (lower-case SHA-256 of the stored snapshot body text). The E03 storage protocol test writes the serialized body digest here; the E04 write path stores the logical write's request digest and computes the receipt `digest` separately. |
| `actor` | `text` | not null | Service-supplied actor reference of the writer. Never taken from a client payload. |
| `created_at` | `timestamptz` | not null | Service-supplied creation time of the revision, taken from the database clock by the E04 store. The snapshot body's `source.times.persistenceTime` is recorded in the body by the service snapshot assembler and stored verbatim; the store never rewrites a member of a normalized body, and making `source.times.persistenceTime` agree with this row creation time is the assembler's obligation, which this boundary does not enforce. |
| `body` | `jsonb` | not null | Complete formatVersion 1 snapshot. Must be a JSON object. |

| Name | Kind | Definition |
| --- | --- | --- |
| `paper_record_revision_pkey` | primary key | `(student_id, exam_id, revision)` |
| `paper_record_revision_exam_fk` | foreign key | `(student_id, exam_id)` references `student_exam(student_id, id)` `ON DELETE CASCADE` |
| `paper_record_revision_revision_check` | check | `revision >= 1` |
| `paper_record_revision_format_check` | check | `format_version >= 1` |
| `paper_record_revision_digest_check` | check | `request_digest ~ '^[a-f0-9]{64}$'` |
| `paper_record_revision_actor_check` | check | `length(actor) > 0` |
| `paper_record_revision_body_check` | check | `jsonb_typeof(body) = 'object'` |
| `paper_record_revision_request_idx` | unique index | `(student_id, exam_id, request_key)` |

The table has no surrogate `id`, no GIN index and no per-question or per-position table: the only searchable identity is the scope and revision columns. A revision is addressed by `(student_id, exam_id, revision)`; the latest revision is the maximum `revision` of one scope on the primary key; idempotent lookup is `(student_id, exam_id, request_key)` on the unique index. The body never duplicates the revision number, request key, digest, actor or creation time.

## Scope, identity, idempotency and receipts

The archived exam is the only owner. `student_exam` is the existing identity record; the composite foreign key makes every revision belong to exactly one archived exam, and a revision cannot exist without it. The existing operation staging and receipt mechanism (`exam_operation` and `exam_operation_part`, schema 48) is reused unchanged: this table adds no second staging or receipt table, no MCP descriptor, no skill package and no extraction or model change. Staged write chunks never become a record row; only a committed save produces a revision. The E04 write path records a minimal scoped receipt in `exam_operation` and uses `exam_operation_part` for staged chunks (see [Revision reads, writes and measurement](#revision-reads-writes-and-measurement)); cleaning up pending staging sessions or deleting an operation receipt never deletes or rewrites a stored revision, and a revision is never created without its receipt in the same transaction.

Revisions are monotonic and immutable per scope:

- the writer allocates the next revision of one scope under the archived-exam row lock (`SELECT ... FROM student_exam ... FOR UPDATE`), which serializes concurrent first writes; the primary key rejects a duplicate revision number;
- a stored revision is never updated or deleted individually; a correction is a new revision. E03 adds no update or delete path, the E04 store only inserts, and later provider operations only insert. Raw SQL with write privileges can still modify rows here as on every other table of this schema; no trigger enforces immutability;
- `(student_id, exam_id, request_key)` is unique per scope, so the same request key on another paper does not conflict. The writer returns the original revision for an identical request key and digest, rejects changed content under a reused key, and adds no revision for unchanged content under a fresh key. A request key already committed in the same learner and exam scope is covered whether the committed write stored a revision row or only an operation receipt (`changed: false`); another caller reusing it with different content returns `request_conflict` (409) with no side effects.

## Deletion, retention and independence

- **Retention.** A revision lives exactly as long as its archived exam. Deleting the `student_exam` row removes every revision of that exam by cascade and leaves no detached private copy; the table itself and other papers' revisions remain. There is no soft-delete, export or copy of revision rows.
- **Corrections keep history.** Each correction adds a complete snapshot; earlier revisions stay readable until the whole archive is deleted. Deleting one revision on its own is never part of retention.
- **Independence from linked objects.** Removing a mistake link (`mistake_item.source_exam_id`), a pending or confirmed mistake candidate (a `mistake_item` row), a catalog link (`mistake_item.question_id`), an operation receipt (`exam_operation`) or a permitted source (a `worksheet_page` row, or a page removed from `student_exam.pages`) never deletes, rewrites or orphans a revision. No such row is referenced by `paper_record_revision`, and the body keeps its declared page descriptors and digests; a read reports unavailable evidence without rewriting the body.
- **Deletion order.** The existing `mistake_item_source_exam_fk` (NO ACTION) still blocks deleting an archived exam while a mistake links to it. Once the link is removed or the mistake deleted, deleting the archive cascades to every revision.
- **Authorization.** Permission is not stored in this table. Reads and writes are authorized by the provider operations of E08, E09 and E10, which always address one scope; the table has no unscoped lookup. The E04 persistence boundary rechecks the learner, exam and subject scope of the archived exam on every read and under the archive row lock on every write, and returns `record_unavailable` for an out-of-scope or missing exam; gateway grant and revocation checks are enforced by E08, E09 and E10 before and at the boundary, and their tests cover provider-level permission withdrawal.

The body is private learner material, so every database backup contains it. Backups of an installation with revisions are handled as private data under the same access rules as the archive.

## Migration order, backup, restore and rollback

`20261228000000_PaperRecordRevisions` is schema 50, immediately after `20261227040000_ExamExports` (schema 49), and closes the fixed chain in `DatabaseInitializer.MigrationChain`. The initializer expects `paper_record_revision` with the columns, indexes and constraints above only from schema 50 on. Earlier binaries verify an exact chain and refuse a schema-50 database, so keep a schema-50 binary available for recovery.

- **Upgrade.** Additive: it creates the empty table and its unique index and backfills nothing. Existing exams keep no revisions until the first save; existing scores, marks, annotations, mistake references and published reports are unchanged and readable. Run the normal schema upgrade with a verified database backup.
- **Backup.** Back up the database (and the archived page images). Private record bodies are inside the database backup; there is no second store to back up. Check that the backup contains `paper_record_revision` and the migration history row for schema 50.
- **Restore.** Restore into an isolated database, verify that the migration history ends at schema 50 and that `DatabaseInitializer` reports the target schema without writing, then verify revisions, scores, mistake references and published reports. `BackupRestorePostgresTests.PrivatePaperRecordRevisionsRestoreWithScoresMistakeLinksAndPublishedReports` rehearses `pg_dump`/`pg_restore` with a scored exam, a mistake link, a published report and two revisions. Disable record saves and reconcile committed request keys before resuming writes after a restore.
- **Safe rollback.** The down migration raises `Retain private paper revisions during recovery` while any revision exists and leaves the database unchanged. On an empty table it drops the table. `ExamRecordPostgresTests.MigrationOrderRollbackAndPreviousScoresMistakesReportsSurvive` rehearses schema 49 to 50 upgrade, the no-op restart, a refused rollback with stored revisions and a successful rollback of an empty table, confirming in each case that the score, the mistake link and the published report survive. Never delete stored revisions merely to downgrade; restore a consistent backup with the schema-50 binary instead.

Operational verification on an isolated PostgreSQL 15 database: run `ExamRecordPostgresTests` (PR PostgreSQL filter step) and the backup drill (`BackupRestorePostgresTests`, CI backup and restore step).

## Storage sizing

### What is measured and how

The measurement is the test `ExamRecordPostgresTests.StorageSizingStaysWithinTheReviewThresholdAcrossCaptureNoOpsAndCorrections`, run on an isolated PostgreSQL 15 database. Its bodies come from the deterministic synthetic builder `PaperRecordDocuments`; `PaperRecordDocumentTests` checks their internal consistency and prints their serialized sizes without a database. Fixtures use the E15 planning dimensions:

| Fixture | Pages | Questions | Response positions |
| --- | --- | --- | --- |
| typical-large | 13 | 37 | 60 |
| typical-small | 11 | 19 | 60 |
| long-60-page | 60 | 168 | 280 |

The planning dimensions give only the page count for the 60-page paper; 168 questions and 280 response positions scale the pair's density (about 4.7 positions per page) to 60 pages.

For each paper the test owns a fresh archived exam and applies the storage protocol E04 specifies, with direct inserts inside a transaction holding the archived-exam row lock:

1. first capture: insert revision 1;
2. five repeated no-op runs: three replays of the same request key and digest and two fresh request keys with unchanged content, each returning the existing revision and adding nothing;
3. three successive factual corrections: each supersedes the final answer of the last captured response position in the preceding snapshot, under a fresh request key, producing revisions 2, 3 and 4.

The test records per paper: the UTF-8 bytes of the serialized body of each revision ("serialized bytes"), `pg_column_size(body)` per stored revision, the deltas of `pg_table_size`, `pg_indexes_size` and `pg_total_relation_size` for `paper_record_revision`, the revision count and the bytes per response position. After the five repeated no-op runs it asserts that the revision count is still 1 and that the table, index and total sizes are unchanged; it prints no no-op growth figure. PostgreSQL storage figures include TOAST and any compression applied to `jsonb`.

The numbers are printed as `sizing paper=...` report lines through `ITestOutputHelper`. The pull-request PostgreSQL step runs the new suite after migration 50 is applied and therefore also proves the stored round trip, but that step invokes `dotnet test` at default verbosity, which does not emit the output of a passing test into the run log. To read the report from a run, execute:

```bash
dotnet test src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj --configuration Release \
  --filter "FullyQualifiedName~ExamRecordPostgresTests" --logger "console;verbosity=detailed"
```

with `MISTAKE_MIGRATION_TEST_CONNECTION` pointing at an isolated PostgreSQL 15 server, then read the `Standard Output Messages` block of the sizing test (the same output is kept in the test result file). A breach of any threshold below fails the same check and prints the measured values in the failure message.

### Expected growth

Each stored revision is a complete snapshot of the paper, so growth is one full body per revision, plus one primary-key and one request-index entry. The serialized sizes of the fixtures (computed without a database by `PaperRecordDocumentTests`) are:

| Fixture | Serialized bytes per revision | Bytes per response position |
| --- | --- | --- |
| typical-small (11x19x60) | 194,078 | 3,234 |
| typical-large (13x37x60) | 222,220 | 3,703 |
| long-60-page (60x168x280) | 1,023,983 | 3,657 |

A measured series of one first capture plus three corrections stores four bodies, about 0.74 MiB for the 11-page paper, about 0.85 MiB for the 13-page paper and about 3.9 MiB for the 60-page paper of serialized material, before PostgreSQL page allocation, TOAST and compression. The five repeated no-op runs are expected to add zero revisions and zero bytes, and each correction is expected to add exactly one revision. Growth is therefore linear in the number of stored revisions; provenance and evidence references are deliberately repeated per revision and are never compacted or dropped to reduce it.

### Measured database growth

The pull-request check of this branch at the time of writing is green CI run [`52204678005`](https://github.com/philfanzhou/Emenda/actions/runs/52204678005) on commit `37913a9a8405f9f6fa64f35bdca231a4010ff371` (28 December 2026, run created `2026-12-28T01:47:06Z`), job `161434316408` ("Backend build and tests"). Its dedicated step, "Paper record storage sizing measurements", executes:

```bash
dotnet test src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj --configuration Release --no-build \
  --filter FullyQualifiedName~StorageSizingStaysWithinTheReviewThresholdAcrossCaptureNoOpsAndCorrections \
  --logger "console;verbosity=detailed"
```

with `MISTAKE_MIGRATION_TEST_CONNECTION` pointing at the job's PostgreSQL 15 service. The step reported `Test Run Successful.`, `Total tests: 1` and `Passed: 1`, and printed the `sizing paper=...` lines transcribed below.

#### First capture (revision 1)

| Paper | Pages | Questions | Response positions | Serialized bytes | `pg_column_size(body)` | Bytes per response position | `pg_table_size` | `pg_indexes_size` | `pg_total_relation_size` |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| typical-large | 13 | 37 | 60 | 222220 | 39436 | 3703 | 81920 | 16384 | 98304 |
| typical-small | 11 | 19 | 60 | 194078 | 28380 | 3234 | 32768 | 0 | 32768 |
| long-60-page | 60 | 168 | 280 | 1023983 | 187098 | 3657 | 196608 | 0 | 196608 |

#### Successive corrections (revisions 2, 3 and 4)

| Paper | Correction | Revision | Serialized bytes | `pg_column_size(body)` | `pg_table_size` delta | `pg_indexes_size` delta | `pg_total_relation_size` delta |
| --- | --- | --- | --- | --- | --- | --- | --- |
| typical-large | 1 | 2 | 222478 | 39606 | 40960 | 0 | 40960 |
| typical-large | 2 | 3 | 222485 | 39611 | 40960 | 0 | 40960 |
| typical-large | 3 | 4 | 222485 | 39611 | 40960 | 0 | 40960 |
| typical-small | 1 | 2 | 194336 | 28612 | 32768 | 0 | 32768 |
| typical-small | 2 | 3 | 194343 | 28615 | 24576 | 0 | 24576 |
| typical-small | 3 | 4 | 194343 | 28616 | 32768 | 0 | 32768 |
| long-60-page | 1 | 2 | 1024243 | 187260 | 188416 | 0 | 188416 |
| long-60-page | 2 | 3 | 1024249 | 187260 | 212992 | 0 | 212992 |
| long-60-page | 3 | 4 | 1024249 | 187261 | 188416 | 0 | 188416 |

#### Series totals (first capture plus three corrections)

| Paper | Revisions | Rows | First serialized bytes | Corrections serialized bytes | Stored columns total | `pg_table_size` growth | `pg_indexes_size` growth | `pg_total_relation_size` growth |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| typical-large | 4 | 4 | 222220 | 667448 | 158264 | 204800 | 16384 | 221184 |
| typical-small | 4 | 4 | 194078 | 583022 | 114223 | 122880 | 0 | 122880 |
| long-60-page | 4 | 4 | 1023983 | 3072741 | 748879 | 786432 | 0 | 786432 |

The five repeated no-op runs print no separate figure in the log: the test prints no no-op growth figure and asserts that the revision count is still 1 and that the table, index and total sizes are unchanged after them. The logged series totals show `revisions=4` and `rows=4` after the first capture plus three corrections, consistent with no revision added by the no-op runs.

No measured value breaches an agreed review threshold: the largest single serialized revision is 1024249 bytes, the highest average is 3703 bytes per response position, and the largest table and index growth of one measured series is 786432 bytes (`tableGrowth=786432`, `indexGrowth=0` for long-60-page), against review thresholds of 2 MiB, 8 KiB and 8 MiB respectively.

### Agreed review threshold before rollout

The review thresholds are asserted by the sizing test, so a breach fails the check instead of passing silently; the wire-contract reference row is informational only:

| Threshold | Value |
| --- | --- |
| Serialized body of one revision triggering storage review | 2 MiB |
| Reference size of one staged delta whole body in the wire contract (not a snapshot-size ceiling; this table enforces no size check) | 4 MiB |
| Average serialized bytes per response position triggering review | 8 KiB |
| Table and index growth of one paper's measured series triggering review | 8 MiB |

The synthetic fixtures sit at roughly half of the growth thresholds. If a real corpus exceeds a threshold, the size is reviewed before rollout; a size never met is reported as a bounded-scope requirement, never resolved by dropping facts, provenance or evidence references. Read latency, payload slicing and the 60-page revision read/write series are measured under [Revision reads, writes and measurement](#revision-reads-writes-and-measurement) below.

## Revision reads, writes and measurement

Provider-side persistence boundary for [E04 (#222)](https://github.com/philfanzhou/Emenda/issues/222): immutable revision reads, revision-pinned container slices, atomic compare-and-save writes, idempotency, scoped receipts and bounded staging over `paper_record_revision` and the existing `exam_operation` tables. It adds no MCP tool, descriptor, skill package, migration or table change and no merge or validation rules (E05 and E07 own those).

The contracts are public types in `Emenda.Service.Records` (`ExamRecordAccess`, `ExamRecordWrite`, `ExamRecordReceipt`, `ExamRecordSnapshot`, `ExamRecordSlice`, `ExamRecordStagingBegin`, `ExamRecordStagingSession`, `ExamRecordPart`, `ExamRecordPartReceived`, `ExamRecordReceiptLookup`, `ExamRecordLimits` and `ExamRecordException`). The implementation is the internal `Emenda.Host.Services.Records.ExamRecordStore` over `MistakeDbContext`.

### Revision-pinned reads

Every read takes an `ExamRecordAccess` (caller, learner, exam, subject, actor, grant and operation). The store checks the archived exam belongs to the learner and subject on every read; an out-of-scope or deleted exam returns `record_unavailable` (403) with no existence indicator. Inside that authorization a missing record is distinct: an authorized exam with no revision returns an empty result (`null` snapshot or slice), while a named unknown revision returns `revision_not_found` (404). A non-positive revision returns `invalid_request` (400).

- `ReadAsync(access, revision?)` returns the current revision when `revision` is omitted or the named immutable revision when supplied, with its format version, body text and SHA-256 body digest. It executes one scoped query joined to `student_exam` and never writes, stages or creates a receipt.
- `ReadSliceAsync(access, view, revision?, cursor?)` returns up to 50 page descriptors for the `Pages` view or up to 20 question containers for the `Questions` view, splitting only at container boundaries and never truncating a container. The cursor is opaque and bound to caller, learner, exam, subject, actor, grant, operation, view and pinned revision (through a scope hash) and to the offset. A cursor requires an explicit revision; a cursor without one returns `invalid_request`, and a malformed, foreign, tampered or revision-mismatched cursor returns `invalid_cursor` (400) without data. An absent `nextCursor` marks the end.
- Every page of one read stays on the pinned revision even when a newer revision is committed concurrently, because revisions are immutable and the cursor pins the revision number; nothing is cached or rewritten. A read never reinterprets the body.
- Structural slicing requires the stored body's `pages` or `questions` member to be an array; a stored body without it returns `invalid_record`.

### Compare-and-save writes and idempotency

`SaveAsync(access, ExamRecordWrite)` persists one normalized formatVersion 1 snapshot. It validates only the persistence minimum before the transaction: non-empty scope and actor, non-empty request key, `expectedRevision >= 0`, `formatVersion == 1`, a 64-character lower-case SHA-256 `requestDigest`, a UTF-8 JSON object body whose integer `formatVersion` is 1 and matches, and a body of at most 4,194,304 bytes. Unsupported format versions return `incompatible_format` (422); an oversized body returns `record_too_large` (413). Schema, evidence, merge and rule validation belong to E05, E07 and E10; no model, extraction or remote call runs inside the transaction.

The transaction locks the archived exam row (`SELECT ... FROM student_exam ... FOR UPDATE`) and then performs compare-and-save under that lock:

1. The request key is scoped to learner and exam (unique on `(student_id, exam_id, request_key)`); the same key on another paper is a separate write. The existing operation row is looked up by caller and a deterministic operation id derived from learner, exam and request key, so per-paper request keys do not collide on the `(caller, request_id)` primary key.
2. A committed receipt for the same scope, request key and request digest returns the original receipt unchanged, provided the submitted normalized body still equals the stored revision body. Changed content under a reused key, a different actor, grant or operation, or a pending staged session under the same key returns `request_conflict` (409) and changes nothing; the cross-caller check covers a key already committed in the learner and exam scope whether the committed write stored a revision row or only an operation receipt, including `changed: false`; a changed subject fails earlier with `record_unavailable` (403) because the archived exam is locked within the learner, exam and subject scope.
3. `expectedRevision` is compared with the current maximum revision of the scope; 0 means an empty baseline. A mismatch returns `revision_conflict` (409) with the current revision in `ExamRecordException.CurrentRevision` and inserts nothing. Simultaneous first writes serialize on the archive row lock: exactly one wins revision 1 and the other returns `revision_conflict` naming revision 1.
4. A new key whose normalized body is `jsonb`-equal to the latest revision adds no revision: the receipt has `changed: false`, the current revision, its stored body digest and the new request key and digest, and a minimal receipt row is recorded. Formatting, whitespace and key-order differences are equivalent content; the stored body is never rewritten.
5. Otherwise the next revision `current + 1` is inserted with `format_version`, `request_key`, `request_digest`, `actor`, database creation time and the `jsonb` body, and the receipt has `changed: true`. The receipt `digest` is the lower-case SHA-256 of the stored snapshot body text (`body::text`), distinct from `requestDigest`.

The revision insert and the receipt are written in one transaction. A failed transaction leaves neither a new snapshot nor a successful receipt: an injected failure while recording a staged or direct receipt rolls back both and the same key and payload succeed on retry. Every error message is the stable code only and carries no snapshot text; the store writes no operational log row. A stored revision is never updated or deleted by this path, so source archive changes, page removal, score changes, later corrections or a new revision never rewrite an earlier snapshot.

### Scoped receipts, staging and cleanup

Receipts use `exam_operation` with `expires_at = clock_timestamp() + 30 minutes` (30 minutes for staged sessions; committed receipt rows are retained regardless of expiry). `scope_hash` binds caller, learner, exam, subject, actor, grant, operation, request key, expected revision and format, and request digest, and `exam_operation`'s `(caller, request_id)` key plus learner/exam columns scope every lookup. The returned receipt is minimal: `requestKey`, `operation`, `revision`, `formatVersion`, `digest`, `requestDigest`, `changed` and `completedAt`; it never contains snapshot text, learner identity, actor, grant, credentials or private paths.

- `BeginAsync(access, ExamRecordStagingBegin)` allocates a session bound to operation, learner, exam, actor, grant, expected revision, format, size, expiry and whole-body digest, admits at most eight active sessions per paper (`session_limit_reached`, 429), and returns `state: "pending"`, the request key, expiry, `maxBodyBytes` (4,194,304) and `maxPartBytes` (24,576). Repeating the identical begin returns the same session; a changed parameter returns `request_conflict`. A request key already committed for the learner and exam by another caller returns `request_conflict` (409) without staging a session; committed covers both a stored revision row and a committed operation receipt, including a `changed: false` write that stored no revision row. A pending staged session of another caller is not committed and does not block staging the same fresh key.
- `PutPartAsync(access, ExamRecordPart)` accepts parts in any order, standard or Base64URL, at most 24,576 raw bytes with the part's SHA-256; identical replay succeeds and conflicting content for one index returns `part_conflict` (409). A part after commit returns `already_committed`. A part for an unknown, swept or other-caller session returns `operation_missing` (404).
- `CommitAsync(access, requestKey, requestDigest)` rechecks scope, expiry, expected revision, complete length and whole-body digest, validates the assembled body and runs the same compare-and-save and receipt write in the same transaction, then deletes the staged parts. Missing parts return `parts_missing`, a digest mismatch returns `digest_mismatch`, and a stale expected revision returns `revision_conflict`. A commit for an unknown, swept or other-caller session returns `operation_missing` (404). A retry after a lost reply with the same request key, operation id and exact payload returns the original receipt. A staged commit whose request key was already committed for the learner and exam by another caller returns `request_conflict` (409); committed covers both a stored revision row and a committed operation receipt, including a `changed: false` write that stored no revision row.
- An expired session returns `session_expired` (410) and never commits. Partial chunks never become a revision. The existing `ExamTransport.CleanupAsync` sweep removes only `receipt IS NULL` rows whose expiry has passed (and cascades their parts); committed receipt rows are kept, so idempotent replay and receipt lookup still work after cleanup. `ReceiptAsync(access, requestKey, requestDigest?)` returns `NotFound`, `Pending` or `Committed` plus the receipt: another actor, grant, subject, operation, caller or learner gets `NotFound` and never replays another receipt. A cleaned-up pending key may be used again; equivalent content still adds no revision.
- Revision identity, operation receipt and learner activity stay separate concepts: a revision number is durable snapshot identity, a receipt records one logical write for its scope, and no write path creates or increments a learner attempt. A regrade or correction adds at most one revision with the same recorded `attemptCount`.

### Read and write measurement on a 60-page series

The measurement is `ExamRecordRevisionPostgresTests.SixtyPageRevisionSeriesMeetsReadWriteAndPayloadReviewLimits`, run in the PR PostgreSQL filter step and reproducible with detailed output:

```bash
dotnet test src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj --configuration Release --no-build \
  --filter "FullyQualifiedName~ExamRecordRevisionPostgresTests" --logger "console;verbosity=detailed"
```

with `MISTAKE_MIGRATION_TEST_CONNECTION` pointing at an isolated test database. The recorded run below used PostgreSQL 18.7 on the shared test instance through the local SSH tunnel (`127.0.0.1:15432`), .NET 10 Release build, one sequential test process, one warm-up read per kind followed by five timed iterations, and synthetic `PaperRecordDocuments` fixtures only. Latency figures vary slightly between runs; the asserted review limits below leave a wide margin.

| Workload item | Value |
| --- | --- |
| Fixture | long-60-page: 60 pages, 168 questions, 280 response positions (compact serialized body 1,023,983 bytes) |
| Revision series | first capture (revision 1) plus three successive corrections (revisions 2, 3 and 4) under fresh request keys |
| Repeated equivalent writes | five fresh request keys submitting the identical normalized revision 4 body with `expectedRevision: 4`; all `changed: false` |
| Real scoped correction | one further correction (variant 4) with `expectedRevision: 4`; `changed: true`, revision 5 |
| Snapshot body size | 1,104,035 UTF-8 bytes for the latest revision body text and 1,103,758 for revision 1 |

| Read kind (pinned revision) | Iterations | Average ms | Max ms | Payload bytes |
| --- | --- | --- | --- | --- |
| Latest full snapshot (revision 4) | 5 | 15.2 | 16.2 | 1,104,035 |
| Historical full snapshot (revision 1) | 5 | 16.8 | 20.0 | 1,103,758 |
| Page slice, 50 descriptors (revision 4) | 5 | 54.1 | 55.8 | 10,242 |
| Question slice, 20 containers (revision 4) | 5 | 51.8 | 54.4 | 119,932 |
| Complete question range traversal, 9 slices / 168 containers (revision 4) | 1 | 506 total | 506 total | 886,702 |

Payload bytes are UTF-8 bytes of the body text returned by a full read or of the compact serialized slice items array (not the final wire projection). The write measurement reported `series=4 repeats=5 repeatsAdded=0 receiptsAdded=5 correctionAdded=1 revisions=5 tableDelta=0 indexDelta=0 totalDelta=0`: the five equivalent writes added zero revisions and zero table, index or total relation growth while recording five minimal operation receipts in `exam_operation`, and the one real correction added exactly one revision (final revision count 5).

Agreed review limits before rollout, asserted by the same test so a breach fails the check with the measured values in the message:

| Limit | Value |
| --- | --- |
| Latest or historical full snapshot read average latency (60-page series) triggering read review | 1,000 ms |
| Page or question slice read average latency triggering review | 500 ms |
| Complete question range traversal (9 slices of the 60-page revision) triggering review | 5,000 ms |
| One page slice payload (up to 50 descriptors) triggering review | 64 KiB |
| One question slice payload (up to 20 containers) triggering review | 192 KiB |
| Snapshot body size accepted by the write path (hard limit) | 4,194,304 bytes |
| Snapshot body size triggering storage review (from E03) | 2 MiB |
| Repeated equivalent writes adding snapshots or revision relation growth | 0 revisions and 0 bytes |
| One real scoped correction adding snapshots | exactly 1 revision |
| Staged part size / whole-body size / active sessions per paper / session expiry | 24,576 bytes / 4,194,304 bytes / 8 / 30 minutes |
| Page slice / question slice container counts | 50 / 20 |

A breach of a read or payload limit is reviewed before rollout and is never met by dropping facts, provenance or evidence references. The synthetic 60-page series stays well below the latency, payload and growth limits on the recorded run.

## Traceability to acceptance criteria (#222)

| Criterion | Satisfied by | Runs in |
| --- | --- | --- |
| 1. Read current or specific authorized revisions; pagination stays on the requested snapshot across a concurrent change; a missing record is distinct from an inaccessible one. | Revision-pinned reads section; `ExamRecordRevisionPostgresTests.ReadsStayRevisionPinnedAndDistinguishMissingFromInaccessible`: latest and historical reads, missing versus `record_unavailable`, empty state, cursor binding and tampering, revision 1 slices pinned after revision 2 commits, and no write started by a read. | PR PostgreSQL filter step |
| 2. Simultaneous first writes and stale revisions produce one consistent winner and an actionable conflict; a failed transaction leaves neither a new snapshot nor a successful receipt. | Compare-and-save section; `SimultaneousFirstWritesAndStaleRevisionsYieldOneWinnerAndConflict` (two concurrent first writes, one winner, `revision_conflict` with current revision 1, no loser receipt, concurrent retries) and the injected receipt-failure rollback in `DirectWritesAreIdempotentAndEquivalentContentAddsNoRevision` and `StagedWritesNeverCommitPartialChunksAndCleanupSeparatesReceipts`. | PR PostgreSQL filter step |
| 3. Same scoped key and digest return the original result; changed content under a reused key fails; equivalent normalized content with a fresh key adds no revision; holds after expired staging cleanup. | Idempotency rules and `DirectWritesAreIdempotentAndEquivalentContentAddsNoRevision` plus cleanup retention in `StagedWritesNeverCommitPartialChunksAndCleanupSeparatesReceipts`: replay, `request_conflict`, equivalent jsonb no-op, per-scope request keys across papers, cleanup keeping committed receipts; cross-caller receipt-only key guard in `ReceiptOnlyChangedFalseKeysAreCoveredByTheCrossCallerGuard`. | PR PostgreSQL filter step |
| 4. Exercise source changes, revoked permissions, deletion and recovery; verify operational logs and minimal receipts omit learner text and sensitive tokens. | `ScopedReceiptsSourceChangesDeletionAndRecoveryStayBounded` (foreign actor/grant/scope receipt denial, other-actor session rejection, agent resuming under another grant, archive page change leaving snapshots unchanged, archive deletion cascading revisions/parts/receipts, fresh scope recovery) and the privacy assertions in `DirectWritesAreIdempotentAndEquivalentContentAddsNoRevision` (no `process_log` row, receipts omit snapshot text, identities and tokens, code-only exceptions). Gateway grant revocation is enforced by E08-E10. | PR PostgreSQL filter step |
| 5. Measure latest, historical and range reads on a 60-page revision series under a documented workload; record latency, payload size, revision count and agreed limits; repeated equivalent writes add zero snapshots and a real scoped correction adds one. | Read and write measurement section; `SixtyPageRevisionSeriesMeetsReadWriteAndPayloadReviewLimits` printing `record-read` and `record-write` lines and asserting the review limits, zero no-op growth and exactly one added revision. | PR PostgreSQL filter step (measurement assertions); detailed logger locally |
| 6. Test an interrupted upload, aborted commit, successful retry, no-op retry and a later agent resuming from a different grant; distinguish incomplete staging cleanup from committed receipts; never replay another actor's receipt or manufacture a learner attempt. | Staging and receipts section; `StagedWritesNeverCommitPartialChunksAndCleanupSeparatesReceipts` (interrupted parts, missing parts, injected aborted commit, successful and lost-reply retries, pending versus committed lookup, expiry, cleanup, session limit, no-op retry) and `ScopedReceiptsSourceChangesDeletionAndRecoveryStayBounded` plus the attempt-count and receipt assertions in `DirectWritesAreIdempotentAndEquivalentContentAddsNoRevision`. | PR PostgreSQL filter step |

## Traceability to acceptance criteria (#221)

| Criterion | Satisfied by | Runs in |
| --- | --- | --- |
| 1. One new business table holds complete snapshots with constrained archive scope, monotonic revision identity, request key and digest, format, actor and creation time; existing identity and receipt infrastructure reused. | Table definition above, `DatabaseInitializer` schema 50 expectations, `ExamRecordPostgresTests.SnapshotsRoundTripWithinScopeAndUniquenessRejectsConflicts`; `RevisionsSurviveMistakeCandidateAndSourceRemovalAndFollowTheArchive` shows `exam_operation` receipts stay separate. | PR PostgreSQL filter step |
| 2. Prove scope isolation, uniqueness and valid JSONB round trips with full and partial papers; existing exams with no records remain readable. | `ExamRecordPostgresTests.SnapshotsRoundTripWithinScopeAndUniquenessRejectsConflicts`: full and partial round trips, PK, request-index, check and foreign-key rejections, per-scope uniqueness, scoped reads that return nothing for another scope, and an exam with no revision that stays readable. | PR PostgreSQL filter step |
| 3. Verify permission withdrawal blocks reads and archive cleanup handles every revision under retention policy; no detached answer payload remains after required deletion. | Storage side: `ArchiveCleanupRemovesEveryRevisionAndLeavesNoDetachedPayload` (no revision without its scope, cascade removes every revision, no body text remains in the table). Provider-level permission withdrawal denials belong to the E08, E09 and E10 provider operations and their tests, which E03 does not implement. | Storage evidence: PR PostgreSQL filter step. Withdrawal denial: E08/E09/E10 pull-request checks |
| 4. Document indexes, migration order, backup, restore and safe rollback; rehearse on disposable data and verify previous scores, mistake references and published reports survive. | This document and [migration history](./migrations.md); `ExamRecordPostgresTests.MigrationOrderRollbackAndPreviousScoresMistakesReportsSurvive`; `BackupRestorePostgresTests.PrivatePaperRecordRevisionsRestoreWithScoresMistakeLinksAndPublishedReports`. | Rollback rehearsal: PR PostgreSQL filter step. Dump and restore rehearsal: CI "PostgreSQL 15 backup and restore drills" step |
| 5. Compare the typical pair and a 60-page paper across first capture, repeated no-op runs and successive factual corrections; report serialized bytes, table and index growth, revision counts and setup; document expected growth and the review threshold. | Storage sizing section; `ExamRecordPostgresTests.StorageSizingStaysWithinTheReviewThresholdAcrossCaptureNoOpsAndCorrections`; fixture sizes from `PaperRecordDocumentTests`. | Fixture sizes: local and CI without a database. Database growth report: PR PostgreSQL filter step |
| 6. Prove an archived exam owns its records independently of linked mistake and catalog objects; exercise removal of a link, a permitted source and full archive deletion. | `ExamRecordPostgresTests.RevisionsSurviveMistakeCandidateAndSourceRemovalAndFollowTheArchive`. | PR PostgreSQL filter step |

No production data, no production migration run and no live backfill are involved; every rehearsal runs on disposable isolated databases.
