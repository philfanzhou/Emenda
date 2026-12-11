# Deployment

Emenda serves trusted backend callers with a dedicated PostgreSQL database and a private
S3-compatible bucket, configured through appsettings/environment configuration only. The
optional admin console uses standard OIDC with SignaCore or another configured issuer. The image
runs in the default `Production` ASP.NET Core environment and keeps the dynamic caller file at
`/app/data/emenda-callers.json`.

The runtime image includes the Tesseract CLI and its `osd` language data for worksheet orientation. For a non-container installation, install both on the host and make `tesseract` available on the service process's PATH. PostgreSQL advisory locks limit simultaneous page checks and rotations to two across Emenda processes using the same database. See [Automatic extraction](../modules/AutomaticExtraction.md) for the fallback and image format rules.

## Configuration

| Purpose | `start.sh` environment | Host configuration |
|---|---|---|
| Worksheet orientation detection (default enabled) | `EMENDA_EXTRACTION_AUTO_ORIENT_PAGES` | `Emenda:Extraction:AutoOrientPages` |
| Dedicated PostgreSQL connection | `EMENDA_DB_CONNECTION` (required) | `ConnectionStrings:Emenda` |
| Static caller credential | `EMENDA_API_KEY` (required) | `Emenda:Security:Callers:0:ApiKey` |
| Stable caller name | `EMENDA_CALLER_NAME` (default `platform`) | `Emenda:Security:Callers:0:Name` |
| Persistent credential mount | `EMENDA_DATA_DIR` (default named volume `emenda-data`) | file `/app/data/emenda-callers.json` |
| Private bucket for managed legacy images | `OSS_LEGACY_IMAGE_BUCKET` (optional) | `Oss:LegacyImageBucket` |
| Internal S3 endpoint | `OSS_INTERNAL_ENDPOINT` (required) | `Oss:InternalEndpoint` |
| Internal TLS | `OSS_INTERNAL_SECURE` (default `false`) | `Oss:InternalSecure` |
| S3 credentials | `OSS_ACCESS_KEY`, `OSS_SECRET_KEY` (required) | `Oss:AccessKey`, `Oss:SecretKey` |
| Private bucket | `OSS_BUCKET_NAME` (default `emenda`) | `Oss:BucketName` |
| Public pre-signed URL base | `OSS_PUBLIC_BASE_URL` (required) | `Oss:PublicBaseUrl` |
| Host port | `EMENDA_HTTP_PORT` (default `5007`) | published container port `5007` |
| Image | `EMENDA_IMAGE` (default local `emenda:latest`) | container image |
| Container log rotation | `EMENDA_LOG_MAX_SIZE` (default `20m`), `EMENDA_LOG_MAX_FILE` (default `3`) | docker `json-file` `max-size` / `max-file` |
| Extra host ports | `EMENDA_EXTRA_HTTP_PORTS` (space separated) | more published ports for container port `5007` |
| Reverse proxy headers | `EMENDA_FORWARDED_HEADERS` | `ASPNETCORE_FORWARDEDHEADERS_ENABLED` |
| Worksheet extraction | `EMENDA_EXTRACTION_ENABLED`; then `EMENDA_TUTOR_BASE_URL`, `EMENDA_TUTOR_API_KEY` (required), `EMENDA_EXTRACTION_CLEANUP_LEGACY_OBJECTS` | `Emenda:Extraction:*` ([Automatic extraction](../modules/AutomaticExtraction.md)) |
| Layout detection | `EMENDA_LAYOUT_ENABLED`; then `EMENDA_LAYOUT_BASE_URL`, `EMENDA_LAYOUT_API_KEY` (required), `EMENDA_LAYOUT_PER_IMAGE_BUDGET_SECONDS` | `Mistake:Layout:*` ([StructaDoc](../Integration/StructaDoc.md)) |
| Portal student assertions | `EMENDA_STUDENT_ASSERTION_ISSUER`; then `EMENDA_STUDENT_ASSERTION_AUDIENCE`, `EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE` (a PEM file; required), `EMENDA_STUDENT_ASSERTION_CALLER` (default the caller name) | `Emenda:Security:PortalStudentAssertions:0:*` ([Integration](../Integration/README.md)) |

### Repair a stored worksheet

Run `dotnet Emenda.Host.dll orient-extraction <job-id> <expected-version>` with the target environment's normal Emenda configuration. The command handles one idle completed or failed job. It also examines completed supplements. It uses the same confidence threshold, concurrency limit and encoder as the extraction worker. It keeps stable source links, stages corrected objects and thumbnails, then switches metadata and transforms existing question regions in one transaction. It preserves prior judgments and reviewer decisions.

For Emenda-owned sources, retirement checks other live references, deletes every S3 version of the old key and its display variants, and verifies removal. Retry the same command after a storage interruption or a pending-cleanup response. Student-owned content uses the owner's attach/release protocol. Other owners' references keep shared bytes alive. The command does not initiate a historical bulk scan.

### Optional Student-managed originals

Standalone installations need no Student endpoint or key. To enroll new **assertion-verified** worksheet jobs, first configure Student's shared-original endpoints, student allowlist and ADR-0014 public key ring. Then configure the existing Portal assertion and extraction capabilities and set:

| `start.sh` variable | Host key under `Emenda:SharedOriginals` | Value |
|---|---|---|
| `EMENDA_SHARED_ORIGINALS_ENABLED` | `Enabled` | `true` enables new intake; default `false` |
| `EMENDA_SHARED_ORIGINALS_STUDENTS` | `EnabledStudents:<index>` | Space-separated exact student IDs; no wildcards |
| `EMENDA_SHARED_ORIGINALS_STUDENT_URL` | `StudentBaseUrl` | Trusted Student HTTPS origin; certificate must validate in the container |
| `EMENDA_SHARED_ORIGINALS_KEY_ID` | `EmendaKeyId` | Dedicated RSA signing key's `kid` in Student's local public ring |
| `EMENDA_SHARED_ORIGINALS_KEY_FILE` | `EmendaKeyPath` | Absolute path to a private PEM file (RSA ≥ 2048, mode 0600 in a private directory), mounted read-only. Do not reuse Portal, Tutor or OSS keys. |

Emenda signs a fresh 60-second `originals.hold` token for each Student call: `iss=urn:ruoyu:mistake`, `aud=urn:ruoyu:student-integration`, `sub=ruoyu.mistake`. Host settings `Issuer`, `Audience`, `Subject` can match a customized Student deployment. Rotate by adding the new public key on Student first, switching Emenda, then retiring the old trust after the token lifetime and clock skew (at least 65 seconds). No redirect, anonymous retry, or shared bucket configuration is used.

To stop enrolling, set `Enabled=false` **and retain the HTTPS origin and key**. Complete any staging retries before removing the student from Student's own enrollment. Existing jobs retain their source format; managed pages still need the Student reader and release service. Do not downgrade to a version that reads every `sources_json.path` as a local OSS key. Back up Student's registry, holds and bucket as well as Emenda's database and crops. See [storage and failure handling](../Integration/Storage.md#student-managed-extraction-originals).

`start.sh` is the deployment entry point for Emenda; product repositories only call its API and do not start it.
Each optional capability stays off unless its switch is set, and the script refuses to start when the switch is set
but a required setting is missing.

The connection is explicit; there is no fallback connection.
Callers must be trusted application backends. `X-Emenda-Api-Key` identifies the backend, not
a student or a tenant boundary; the backend must authorize every student and resource it
accesses. Anonymous API mode is for local development only.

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

This command creates `{"version":1,"callers":[]}` exclusively; it fails instead of
replacing an existing file. Service startup never silently initializes missing credential
state. The static credential supplied below is merged with this registry; rotations and
deletions retain durable suppression of any predecessor. Preserve the credential volume.
If it is lost or damaged, restore it and restart. Creating a fresh empty registry or
restoring an old snapshot can undo historical revocations: also rotate/remove deployment
static keys before such an explicit recovery. See [Admin Console](AdminConsole.md).

Configure secrets in your deployment environment, not in source control:

```bash
export EMENDA_DB_CONNECTION='Host=postgres;Port=5432;Database=emenda;Username=emenda;Password=<secret>'
export EMENDA_API_KEY='<random 32+ character secret>'
export EMENDA_CALLER_NAME='learning-backend'
export OSS_INTERNAL_ENDPOINT='seaweedfs:8333'
export OSS_ACCESS_KEY='<secret>'
export OSS_SECRET_KEY='<secret>'
export OSS_BUCKET_NAME='emenda'
export OSS_PUBLIC_BASE_URL='https://example.internal/oss'
./start.sh
```

`start.sh` validates required variables and the presence of the credential file before
replacing its named container. A bad registry causes business authentication to return 503,
not a fallback to old static credentials. Management changes are immediate; external file
edits require a restart. For static-only deployments outside `start.sh`, explicitly set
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
  AI Tutor recognition and judgement). It defaults off; see
  [Automatic extraction](../modules/AutomaticExtraction.md) for configuration, limits and
  the `emenda-extraction-v23` contract. Upgrade Emenda to schema 40 before enabling Portal exam links (mistake-http-v15). Upgrade Emenda to schema 37 and the student portal before accepting photo-only exams. Schema 37 preserves existing records and allows missing titles, subjects and dates. The previous schema requires all three fields for every record before downgrade. The portal uses its existing caller key and student assertion signer for worksheet page receipts. Back up the Emenda database and private mistakes bucket together. From v23, creating an exam analysis binds the task without starting it: the task waits in `AwaitingStart` until the caller sends `POST /api/intake/extractions/{id}/start`. Deploy this Emenda before a portal that expects the exam task to wait; an earlier Emenda starts the exam analysis as soon as it is created. A portal that never sends that start request, such as an older student portal, would leave every exam task waiting, so deploy the portal that starts it together with this Emenda. v17 stores one picture per new question: `questions[].images` is `[]` for new results and the picture is `questions[].primaryImage`. Release a Portal that reads `primaryImage` (falling back to `images` for older records) before or together with this Emenda; an older Portal that reads only `images` shows no task picture for new results, although the grouped summary and the mistake item still show the one picture. v16 added the optional `start=manual` query on `POST /api/intake/extractions/images`, the `AwaitingStart` status and `POST /api/intake/extractions/{id}/start`; callers that omit the query keep immediate queueing. Before enabling v15 withdrawals, upgrade all extraction writers and cleanup workers together so every running worker recognizes withdrawal crop references. A portal can remove the upload immediately on `jobArchived: true`. Refreshing the task list also removes it.

The removed entry points `POST /api/intake/uploads`, `POST /api/mistakes/upload`,
`POST /api/mistakes` and `/api/mistakes/conversation-collections` are no longer mapped.

The lifecycle routes under `/api/mistakes` support review, partial update, deletion,
process logs and presigned reads. Rejection persists `Rejected` and its process
log without moving images. Extraction-generated items are reviewed through
`/api/intake/extractions/{id}/questions/{questionId}/review`.

Image display sizes are generated in the background (`Emenda__ImageVariants__Enabled`, default
`true`; `Emenda__ImageVariants__BatchSize`, default 8). Schema v23 queues every existing image on
upgrade, so the first start after upgrading backfills thumbnails without manual steps. See
[Display sizes](../Integration/ImageVariants.md).

## Health, contracts and verification

| Route | Authentication | Purpose |
|---|---|---|
| `GET /health/live` | Anonymous | Process liveness |
| `GET /health/ready` | Anonymous | DB/S3, plus StructaDoc when layout detection is enabled |
| `GET /contracts/mistake-http-v14.json` | Anonymous | Lifecycle contract |
| `GET /contracts/emenda-extraction-v23.json` | Anonymous | Extraction intake contract |
| `/api/*` | `X-Emenda-Api-Key` | Trusted backend business requests |

Earlier contracts (`mistake-http-v1`…`v5`, `emenda-intake-v1`) remain available with an
`X-Emenda-Contract-Status: historical` header and a `Link` to their successor.

Readiness does not prove upload permissions, public signed-image routing or completed
business processing. [Standalone Verification](StandaloneVerification.md) still exercises
the removed `/api/intake/uploads` path and must be ported to extraction before it can be
used again.

Schema v29 retires the practice table and practice routes. Roll out Portal clients that only consume mistake analysis and review before upgrading Emenda. Restore the pre-upgrade database and matching service image together for rollback.
