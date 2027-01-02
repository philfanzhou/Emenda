# Deployment

Emenda serves trusted backend callers with a dedicated PostgreSQL database and a private
S3-compatible bucket, configured through appsettings/environment configuration only. The
optional admin console uses standard OIDC with SignaCore or another configured issuer. The image
runs in the default `Production` ASP.NET Core environment and imports the legacy caller registry once from
`/app/data/emenda-callers.json`.

The runtime image includes the Tesseract CLI and its `osd` language data for worksheet orientation. For a non-container installation, install both on the host and make `tesseract` available on the service process's PATH. PostgreSQL advisory locks limit simultaneous page checks and rotations to two across Emenda processes using the same database. See [Automatic extraction](../modules/AutomaticExtraction.md) for the fallback and image format rules.

## Configuration

| Purpose | `start.sh` environment | Host configuration |
|---|---|---|
| Dedicated PostgreSQL connection | `EMENDA_DB_CONNECTION` (required) | `ConnectionStrings:Emenda` |
| Static caller credential | `EMENDA_API_KEY` (required) | `Emenda:Security:Callers:0:ApiKey` |
| Stable caller name | `EMENDA_CALLER_NAME` (default `platform`) | `Emenda:Security:Callers:0:Name` |
| First import mount | `EMENDA_DATA_DIR` (default named volume `emenda-data`) | file `/app/data/emenda-callers.json` |
| Private bucket for managed legacy images | `OSS_LEGACY_IMAGE_BUCKET` (optional) | `Oss:LegacyImageBucket` |
| Internal S3 origin | `OSS_INTERNAL_ENDPOINT` (required, `http://` or `https://` with host and optional port) | `Oss:InternalEndpoint` |
| S3 credentials | `OSS_ACCESS_KEY`, `OSS_SECRET_KEY` (required) | `Oss:AccessKey`, `Oss:SecretKey` |
| Private bucket | `OSS_BUCKET_NAME` (default `emenda`) | `Oss:BucketName` |
| Public pre-signed URL base | `OSS_PUBLIC_BASE_URL` (required) | `Oss:PublicBaseUrl` |
| Host port | `EMENDA_HTTP_PORT` (default `5007`) | published container port `5007` |
| Image | `EMENDA_IMAGE` (default local `emenda:latest`) | container image |
| Extra host ports | `EMENDA_EXTRA_HTTP_PORTS` (space separated) | more published ports for container port `5007` |
| Reverse proxy headers | `EMENDA_FORWARDED_HEADERS` | `ASPNETCORE_FORWARDEDHEADERS_ENABLED` |
| Worksheet extraction | `EMENDA_TUTOR_BASE_URL`, `EMENDA_TUTOR_API_KEY` | `Emenda:Extraction:TutorBaseUrl`, `TutorApiKey` |
| Layout detection | `EMENDA_LAYOUT_BASE_URL`, `EMENDA_LAYOUT_API_KEY`, optional `EMENDA_LAYOUT_PER_IMAGE_BUDGET_SECONDS` | `Mistake:Layout:BaseUrl`, `ApiKey`, `PerImageBudgetSeconds` |
| Portal student assertions | `EMENDA_STUDENT_ASSERTION_ISSUER`; then `EMENDA_STUDENT_ASSERTION_AUDIENCE`, `EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE` (a PEM file; required), `EMENDA_STUDENT_ASSERTION_CALLER` (default the caller name) | `Emenda:Security:PortalStudentAssertions:0:*` ([Integration](../Integration/README.md)) |

## Remote agents

The integrated [MCP endpoint](../Integration/MCP.md) uses the existing HTTP listener and
caller registry. For internet access, terminate TLS at the public ingress and forward only
the exact paths `GET /setup` (public instructions) and `/mcp` (Bearer authentication)
on the same dedicated hostname. The client derives the service URL from the guide URL.
Do not redirect either path to another origin. Keep the admin console and product API
on their existing private routes. No MCP process, port, startup flag or global token is needed.

## Upgrading configuration

Remove obsolete keys from the environment and appsettings before deploying. Review explicit overrides first.

- Upgrade the image, launch script and internal S3 URL together. Prefix the existing host and port in
  `OSS_INTERNAL_ENDPOINT` (`Oss:InternalEndpoint`) with `https://` if `OSS_INTERNAL_SECURE`
  (`Oss:InternalSecure`) was true, or `http://` if false or unset. Remove the old TLS flag.
  For example, `seaweedfs:8333` becomes `http://seaweedfs:8333` and a TLS endpoint
  `Store.example.org:443` becomes `https://Store.example.org:443`. Preserve host spelling and
  explicit ports exactly because managed legacy images use the stored origin and bucket as their identity.
  Preflight rejects bare host names, credentials, paths, queries and fragments. A trailing slash is optional.
  Keep `OSS_PUBLIC_BASE_URL` unchanged for pre-signed links.
- Remove `EMENDA_LOG_MAX_SIZE` and `EMENDA_LOG_MAX_FILE`. On container creation, `start.sh`
  now sets Docker log rotation to `max-size=20m` and `max-file=3` even for previously customized deployments.

| Removed Host fields | Replacement |
|---|---|
| `Emenda:Extraction:Enabled` and `Mistake:Layout:Enabled` | Set both base URLs and both API keys together. For a deployment without analysis, remove all four values and the optional layout budget. Queries and storage cleanup remain available. |
| `Emenda:SharedOriginals:Issuer`, `Audience` and `Subject` | Align Student's `Student:Integration:Mistake` trust settings with the [fixed token claims](#optional-student-managed-originals) before upgrading. |
| `Emenda:Extraction:CleanupLegacyObjects` | Cleanup skips rows marked `legacy=true`. Explicit job deletion, revisions and orientation repairs can still retire specific objects after reference checks. |
| `Emenda:SharedOriginals:Enabled` | Only explicitly listed students enroll. Remove the list to stop new enrollment, retaining credentials for existing jobs. |
| `Emenda:Security:AllowAnonymous` | Use a caller key even in local development. Health, root and contract endpoints remain public. |
| `Emenda:Admin:Oidc:Provider` | Remove `EMENDA_ADMIN_OIDC_PROVIDER` from launch environments. Emenda ignores the former `Standard` and `SignaCore` values. Deployments that relied on `Standard` to enforce HTTPS should verify both `Authority` and `RedirectUri` use `https://`. Existing LAN HTTP URLs can stay unchanged. See [admin console configuration](AdminConsole.md). |
| `Emenda:Admin:Oidc:PostLogoutRedirectUri` | Register `/admin/auth/oidc/logout/return` on the same origin as the login callback with the identity provider. Emenda derives the URL. |
| `Emenda:Extraction:AutoOrientPages` | Automatic orientation checks run for extractions, supplements and revisions. Check Tesseract availability and image retention before upgrading from an explicit opt-out. |
| `Emenda:ImageVariants:Enabled` and `BatchSize` | The worker runs in batches of eight. Check the backlog and storage capacity if it was paused. |
| `Mistake:Layout:MaxResponseBytes` | Fixed 4 MiB maximum, enforced for declared and streamed responses. |
| `Emenda:WorksheetUpload:MaxUploadBytes`, `MaxInputEdge`, `MaxInputPixels`, `TargetEdge`, `TargetPixels` | Fixed limits are published by [the upload policy endpoint](../modules/AutomaticExtraction.md). Check tighter legacy limits against proxy and memory budgets. |

For `start.sh` remove `EMENDA_EXTRACTION_ENABLED`, `EMENDA_LAYOUT_ENABLED`,
`EMENDA_SHARED_ORIGINALS_ENABLED`, `EMENDA_EXTRACTION_AUTO_ORIENT_PAGES` and
`EMENDA_ADMIN_POST_LOGOUT_REDIRECT_URI`. Preflight rejects old off switches paired with
retained analysis inputs or a shared-original student list. Clear the inputs before removing
the switches if the previous deployment deliberately disabled those integrations.

Remove `EMENDA_EXTRACTION_CLEANUP_LEGACY_OBJECTS` from launch environments. Even a stale
`true` value has no effect. Before any separate historical cleanup, review the
[object inventory](../operations/extraction-crop-inventory.md) and live references.

### Repair a stored worksheet

Run `dotnet Emenda.Host.dll orient-extraction <job-id> <expected-version>` with the target environment's normal Emenda configuration. The command handles one idle completed or failed job. It also examines completed supplements. It uses the same confidence threshold, concurrency limit and encoder as the extraction worker. It keeps stable source links, stages corrected objects and thumbnails, then switches metadata and transforms existing question regions in one transaction. It preserves prior judgments and reviewer decisions.

For Emenda-owned sources, retirement checks other live references, deletes every S3 version of the old key and its display variants, and verifies removal. Retry the same command after a storage interruption or a pending-cleanup response. Student-owned content uses the owner's attach/release protocol. Other owners' references keep shared bytes alive. The command does not initiate a historical bulk scan.

### Optional Student-managed originals

Standalone installations need no Student endpoint or key. To enroll new **assertion-verified** worksheet jobs, first configure Student's shared-original endpoints, student allowlist and ADR-0014 public key ring. Then configure the existing Portal assertion and extraction capabilities and set:

| `start.sh` variable | Host key under `Emenda:SharedOriginals` | Value |
|---|---|---|
| `EMENDA_SHARED_ORIGINALS_STUDENTS` | `EnabledStudents:<index>` | Space-separated exact student IDs; no wildcards |
| `EMENDA_SHARED_ORIGINALS_STUDENT_URL` | `StudentBaseUrl` | Trusted Student HTTPS origin; certificate must validate in the container |
| `EMENDA_SHARED_ORIGINALS_KEY_ID` | `EmendaKeyId` | Dedicated RSA signing key's `kid` in Student's local public ring |
| `EMENDA_SHARED_ORIGINALS_KEY_FILE` | `EmendaKeyPath` | Absolute path to a private PEM file (RSA ≥ 2048, mode 0600 in a private directory), mounted read-only. Do not reuse Portal, Tutor or OSS keys. |

Emenda signs a fresh 60-second `originals.hold` token for each Student call with fixed claims `iss=urn:ruoyu:mistake`, `aud=urn:ruoyu:student-integration`, `sub=ruoyu.mistake`. These claims are independent of the incoming Portal assertion settings. Rotate by adding the new public key on Student first, switching Emenda, then retiring the old trust after the token lifetime and clock skew (at least 65 seconds). No redirect, anonymous retry, or shared bucket configuration is used.

To stop enrolling, unset `EMENDA_SHARED_ORIGINALS_STUDENTS` **and retain the HTTPS origin and key**. Complete any staging retries before removing the student from Student's own enrollment. Existing jobs retain their source format; managed pages still need the Student reader and release service. Do not downgrade to a version that reads every `sources_json.path` as a local OSS key. Back up Student's registry, holds and bucket as well as Emenda's database and crops. See [storage and failure handling](../Integration/Storage.md#student-managed-extraction-originals).

`start.sh` is the deployment entry point for Emenda; product repositories only call its API and do not start it.
The script checks the required inputs for each configured integration before replacing the container.

The connection is explicit; there is no fallback connection.
Callers must be trusted application backends. `X-Emenda-Api-Key` identifies the backend, not
a student or a tenant boundary; the backend must authorize every student and resource it
accesses. Use a temporary caller key for local development.

The bucket stays private. Returned pre-signed URLs are short-lived bearer capabilities;
configure the public endpoint/proxy so the signed host and object path reach the same bucket.

## Initialize a new installation

Configure the image and persistent mount first, then explicitly create an empty caller
registry **once**:

```bash
export EMENDA_IMAGE='ghcr.io/philfanzhou/emenda:latest'
export EMENDA_DATA_DIR='emenda-data'
./start.sh --init-callers
```

This creates an empty version 1 document without overwriting existing state. For upgrades, mount the existing file unchanged for the first start. All subsequent changes go to PostgreSQL. Back up the whole database including `emenda_security` and the private bucket. See [migration, rollback and lost-key recovery](AdminConsole.md#first-bootstrap-and-recovery).

Configure secrets in your deployment environment, not in source control:

```bash
export EMENDA_DB_CONNECTION='Host=postgres;Port=5432;Database=emenda;Username=emenda;Password=<secret>'
export EMENDA_API_KEY='<random 32+ character secret>'
export EMENDA_CALLER_NAME='learning-backend'
export OSS_INTERNAL_ENDPOINT='http://seaweedfs:8333'
export OSS_ACCESS_KEY='<secret>'
export OSS_SECRET_KEY='<secret>'
export OSS_BUCKET_NAME='emenda'
export OSS_PUBLIC_BASE_URL='https://example.internal/oss'
./start.sh
```

`start.sh` checks inputs, runs the new image with `--check-config` and a read-only registry check (`Emenda:Security:DynamicCallers:CheckDatabase=true`),
then creates the candidate container before stopping the previous instance. Preflight reads
the caller registry and validates local configuration without database migration, listeners
or background work. Missing or invalid caller state blocks deployment. If Docker cannot start
the candidate, the script restores the old container name and its prior running state.
A successful Docker start does not guarantee application readiness. Check `/health/ready`
after deployment. No automatic rollback occurs after the new process starts. The direct offline check without this flag only validates the legacy import inputs. For never-migrated static-only deployments outside `start.sh`, explicitly set
`Emenda:Security:DynamicCallers:Path` to an empty value and manage keys through deployment
configuration only.

The optional admin console configuration is documented in [Admin Console](AdminConsole.md).
No identity-provider configuration is needed to use the business API.

## Schema upgrades

Startup transactionally creates or upgrades the product schema it owns. The current target
is schema v34 (`20261206000000_FinalRemovalReceipt`). It adds the final withdrawal response to the deletion receipt for retries. Schema v33 separates catalog links from extraction question IDs. Schema v32 (`20261204000000_ManagedLegacyImages`) added the private legacy image registry and its reference trigger. Configure `Oss__LegacyImageBucket` to enable byte uploads, using a bucket reserved for this Emenda database on its configured S3 endpoint. Back up that bucket with the database. See [the legacy image lifecycle](../operations/legacy-image-ownership.md). Schema v31 (`20261203000000_RetireConversationCollection`) retires AI Tutor
conversation collection: both collection tables, every conversation mistake and its process
logs are copied unchanged into `legacy_archive` and removed, together with
`mistake_item.conversation_active`; extraction and legacy mistakes are untouched. The
`Emenda:ConversationCollection` settings and `EMENDA_CONVERSATION_*` variables are no longer
read, and no route reads or signs objects under `mistakes/conversation/`: remove that prefix
from the bucket once the archive is no longer needed. Schema v19
(`20261122000000_DropManagedSourceTables`) removed the platform-era managed source tables and
guard triggers; that upgrade refuses to run — leaving the database unchanged — if any of them
holds a row. Both are forward-only: restore a backup instead of migrating down. Back up the
complete database and credential volume before upgrading a deployed instance. See
[migration history](../database/migrations.md).

Schema v28 drops `product_intake_request` (receipts of the removed `/api/intake/uploads` API)
and `reanalyze_job` (the removed VL reanalysis); any remaining rows are copied unchanged into
`legacy_archive` first. Existing items remain accessible through their IDs and source references.

### PostgreSQL 18 catalog compatibility

PostgreSQL 18 records `NOT NULL` constraints in `pg_constraint` as type `n`.
Startup validates their effective nullability through `pg_attribute.attnotnull`,
and excludes only validated type-`n` entries from the separate key/check constraint
comparison. Unvalidated entries, unexpected checks and nullability changes still
fail closed. The regression suite `CatalogStartupPostgresTests` exercises current-schema
restart without rewriting constraints, migration history or existing rows, plus
rejection of changed nullability and additional checks. Run it against an isolated
PostgreSQL instance using `MISTAKE_READONLY_TEST_CONNECTION`.

Older images such as `0.1.1-rc.3` predate this catalog normalization and can refuse
to restart after a PostgreSQL 18 upgrade. Deploy the compatibility fix; do not
delete `NOT NULL` constraints or change migration history merely to bypass the
failure. This compatibility check does not establish support for
every historical legacy-schema conversion on PostgreSQL 18.


## Intake and lifecycle

Mistakes enter through the AI Tutor-backed path only:

- `POST /api/intake/extractions` — asynchronous automatic extraction (StructaDoc layout plus
  AI Tutor recognition and judgement). It requires both configured upstreams. See
  [Automatic extraction](../modules/AutomaticExtraction.md) for configuration, limits and
  the `emenda-extraction-v27` contract. Upgrade Emenda to schema 40 before enabling Portal exam links (mistake-http-v15). Upgrade Emenda to schema 37 and the student portal before accepting photo-only exams. Schema 37 preserves existing records and allows missing titles, subjects and dates. The previous schema requires all three fields for every record before downgrade. The portal uses its existing caller key and student assertion signer for worksheet page receipts. Back up the Emenda database and private mistakes bucket together. Deploy schema 41 and complete [worksheet recovery](#worksheet-recovery) before switching archive clients. v17 stores one picture per new question: `questions[].images` is `[]` for new results and the picture is `questions[].primaryImage`. Release a Portal that reads `primaryImage` (falling back to `images` for older records) before or together with this Emenda; an older Portal that reads only `images` shows no task picture for new results, although the grouped summary and the mistake item still show the one picture. v16 added the optional `start=manual` query on `POST /api/intake/extractions/images`, the `AwaitingStart` status and `POST /api/intake/extractions/{id}/start`; callers that omit the query keep immediate queueing. Before enabling v15 withdrawals, upgrade all extraction writers and cleanup workers together so every running worker recognizes withdrawal crop references. On `jobArchived: true` close the review dialog and preserve the saved group.

The removed entry points `POST /api/intake/uploads`, `POST /api/mistakes/upload`,
`POST /api/mistakes` and `/api/mistakes/conversation-collections` are no longer mapped.

The lifecycle routes under `/api/mistakes` support review, partial update, deletion,
process logs and presigned reads. Rejection persists `Rejected` and its process
log without moving images. Extraction-generated items are reviewed through
`/api/intake/extractions/{id}/questions/{questionId}/review`.

Image display sizes are generated in the background in batches of eight. Schema v23 queues every existing image on
upgrade, so the first start after upgrading backfills thumbnails without manual steps. See
[Display sizes](../Integration/ImageVariants.md).

## Health, contracts and verification

| Route | Authentication | Purpose |
|---|---|---|
| `GET /health/live` | Anonymous | Process liveness |
| `GET /health/ready` | Anonymous | DB/S3, plus StructaDoc when both analysis upstreams are configured |
| `GET /contracts/mistake-http-v15.json` | Anonymous | Lifecycle contract |
| `GET /contracts/emenda-extraction-v27.json` | Anonymous | Extraction intake contract |
| `/api/*` | `X-Emenda-Api-Key` | Trusted backend business requests |

Earlier contracts (`mistake-http-v1`…`v5`, `emenda-intake-v1`) remain available with an
`X-Emenda-Contract-Status: historical` header and a `Link` to their successor.

Readiness does not prove upload permissions, image routing or completed business
processing. [Standalone Verification](StandaloneVerification.md) 已迁移到当前自动提取流程
（`/api/intake/extractions` 异步提取 + StructaDoc 布局 + AI Tutor 分析契约）；执行整改的机器
没有 Docker 与 PostgreSQL 15，迁移后的入口尚未重新运行，需在独立环境重新 `prepare`、运行并另记结果。

Schema v29 retires the practice table and practice routes. Roll out Portal clients that only consume mistake analysis and review before upgrading Emenda. Restore the pre-upgrade database and matching service image together for rollback.

## Archive page index

Schema 44 and extraction v27 add section scoring. Upgrade the provider before enabling the new score forms. Read back the four section fields and scoreToken before enabling writes. Verify an overall-only paper, a partial score and a stale save. Older applications cannot validate schema 44. Preserve section scores and tokens when restoring.

Schema 43 and extraction v26 add the shared exam annotation document. Upgrade Emenda before enabling the teacher writer or learner viewer. Existing exams start with an empty layer. The signed Portal BFF is responsible for verifying the teacher, linked student and subject on every write. No additional credentials or object storage paths are needed. To disable editing, revert the Portal components first. Keep schema 43 to preserve annotations. Restoring a pre-upgrade database discards subsequent edits.

Schema 42 and [extraction v25](../Integration/emenda-extraction-v25.json) add [duplicate protection](../modules/AutomaticExtraction.md#exact-duplicates-in-worksheets-and-exams). Back up PostgreSQL and the private bucket together. Drain older writers before migration so they cannot create unindexed archives. Rehearse on a restored copy and budget initial startup time for a one-time pass over archive references.

On a staged rollout set `Emenda__DuplicatePages__ObserveOnly=true` on all instances. This keeps transactional index writes, returns no preflight matches and permits old clients to save overlapping archives. Normal startup completes the resumable backfill before accepting requests. Check logged totals and overlapping positions, verify `SELECT count(*) FROM archive_page_cursor` returns zero, and run worksheet recovery as needed. Deploy the Portal API and web app together. Remove the override or set it to `false` on all instances to enforce (the default). To stop blocking, restore the override and restart. Keep schema 42 and all archives. Restoring an earlier binary requires the corresponding backup.

For an offline scale check, use a dedicated PostgreSQL test administrator connection in `MISTAKE_MIGRATION_TEST_CONNECTION`. Set `EMENDA_TEST_PAGE_SCALE=1` and run `dotnet test src/Tests/Emenda.Service.Tests -c Release --filter ArchivePagePostgresTests --logger "console;verbosity=detailed"`. The disposable database exercises up to one million uses for one student. Inspect the query plan assertions and separate lookup and save p95 measurements. The save benchmark starts with registered receipts and excludes image upload and asynchronous file copies.

## Worksheet recovery

Before upgrade inventory the candidate population on the source using read-only SQL. Back up PostgreSQL and the private bucket together and verify restoration on an isolated copy. Stop older writers and cleanup workers during cutover.

```sql
SELECT status, count(*), sum(jsonb_array_length(sources_json)) AS pages
FROM extraction_job j
WHERE caller LIKE 'caller:%'
  AND (source_key LIKE 'images:%' OR source_key LIKE 'images-manual:%')
  AND source_key NOT LIKE 'images-manual:worksheet:%'
  AND NOT EXISTS (SELECT 1 FROM student_exam e WHERE e.analysis_job = j.id)
GROUP BY status;
```

Run the v25 host with the same database and bucket configuration. Normal startup migrations run before both commands. Audit verifies source bytes without importing archives. Use an already upgraded clone for rehearsal.

```sh
dotnet Emenda.Host.dll recover-worksheets audit
dotnet Emenda.Host.dll recover-worksheets apply
dotnet Emenda.Host.dll recover-worksheets apply
```

Check the reported counts and nonzero exits. Resolve missing or corrupt objects before switching clients. Apply creates one group per eligible job using its ID, caller, student, timestamp and ordered verified sources. It preserves the binding and available result counts. A second apply should import zero. Jobs already deleted without sources cannot be reconstructed. Exam bindings and unrelated diagnostic inputs are excluded. No command starts recognition or changes confirmed mistakes.

Start the service, allow relocation to complete and verify signed page reads, student isolation, retained results and unchanged job counts. Switch the portal API and UI together. For rollback keep the upgraded service with its prior contract enabled or restore the matched database and object backup after reconciling any newer writes. Downgrade refuses to discard populated worksheets.

## Extraction image reconciliation

`Emenda__ImageReconciliation__Mode` defaults to `Audit`. Enable `Automatic` only after validating
bucket ownership, conditional requests and recovery space. Use `Off` to stop this worker.
See [the operating and recovery guide](../operations/extraction-image-reconciliation.md) for
the seven-day observation period, reference guards and manual review process.
