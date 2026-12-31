# Emenda

[![CI](https://github.com/philfanzhou/Emenda/actions/workflows/ci.yml/badge.svg)](https://github.com/philfanzhou/Emenda/actions/workflows/ci.yml)
[![CodeQL](https://github.com/philfanzhou/Emenda/actions/workflows/codeql.yml/badge.svg)](https://github.com/philfanzhou/Emenda/actions/workflows/codeql.yml)
[![Release](https://github.com/philfanzhou/Emenda/actions/workflows/release.yml/badge.svg)](https://github.com/philfanzhou/Emenda/actions/workflows/release.yml)

Self-hosted, AI-driven mistake management service for learning platforms.

Emenda owns the mistake lifecycle: intake, original questions and answers, AI-assisted error analysis,
corrections and process history. It is extracted from the [Ruoyu.Study](https://gitee.com/philfanzhou/Ruoyu.Study)
platform, where it ran as the Mistake service; the git history of that service is preserved
in this repository.

## Status

Emenda is configured from standard appsettings/environment configuration, owns a dedicated
PostgreSQL database and S3 bucket, and authenticates trusted backend callers with a
per-caller credential.

Mistakes enter through **automatic extraction** (`POST /api/intake/extractions`), backed by the
paired AI Tutor service: StructaDoc layout plus AI Tutor multi-image recognition and judgement;
only incorrect attempts become active mistakes. Emenda does not pull data from other
services; AI Tutor conversation collection was retired in schema v31.

## Configuration

Configuration comes from `appsettings*.json` and environment variables. Start the container
with `./start.sh` (or the same environment variables):

| Environment variable | Required | Purpose |
|---|---|---|
| `EMENDA_DB_CONNECTION` | yes | PostgreSQL connection string of a dedicated Emenda database (`ConnectionStrings__Emenda`) |
| `EMENDA_API_KEY` | yes | Per-caller credential value (`Emenda__Security__Callers__0__ApiKey`) |
| `EMENDA_CALLER_NAME` | no | Stable caller name for audit and the intake idempotency namespace (default `platform`) |
| `OSS_INTERNAL_ENDPOINT` | yes | Internal S3 origin including the scheme, e.g. `http://seaweedfs:8333` or `https://s3.example.org`. See [upgrade instructions](docs/development/Deployment.md#upgrading-configuration). |
| `OSS_ACCESS_KEY` / `OSS_SECRET_KEY` / `OSS_PUBLIC_BASE_URL` | yes | S3 credentials and public URL for pre-signed links |
| `OSS_BUCKET_NAME` | no | Private S3 bucket (default `emenda`) |
| `EMENDA_ADMIN_AUTHORITY` / `EMENDA_ADMIN_CLIENT_ID` / `EMENDA_ADMIN_CLIENT_SECRET` / `EMENDA_ADMIN_REDIRECT_URI` | no | Identity provider and registered callbacks for the admin console (`Emenda__Admin__Oidc__*`) |
| `EMENDA_ADMIN_OIDC_ROLE_CLAIM` | no | ID-token role claim name, default `role`. |

The **admin console** at `GET /admin` lists upload jobs and mistakes, supports exact
student ID filters, detail and deletion, and manages caller credentials. OIDC uses the
configured issuer and callback URLs directly. Trusted LAN deployments can keep their HTTP URLs.

Use `./start.sh --init-callers` only on a **new installation**. Upgrades import the existing caller file once into PostgreSQL. Back up the full database including `emenda_security`. Restore the database and rotate lost keys under their existing names. See [Admin Console](docs/development/AdminConsole.md#first-bootstrap-and-recovery).

[Remote MCP access](docs/Integration/MCP.md) runs at `/mcp` on the same listener.
Share the HTTPS `/setup` URL with a native agent. With portal pairing enabled, the user
signs in on `/setup/authorize` and selects a student. The agent receives a short-lived
read-only key. Each request rechecks portal access. Administrator-issued keys still work.
Both methods limit access to one caller and one student's active mistakes.

Business requests under `/api/*` must carry one `X-Api-Key` or the compatible `X-Emenda-Api-Key`. See the [scoped caller rollout](docs/development/AdminConsole.md#scoped-product-callers). Health (`/health/live`,
`/health/ready`), the contract endpoint (`/contracts/*`) and the root endpoint stay
anonymous. Callers own student authorization; API keys identify trusted backends, not
isolated tenants. Withdrawal preserves source identity. See
[Deployment](docs/development/Deployment.md).

See [direct admission and the schema 56 upgrade](docs/database/DirectMistakes.md) before switching callers.

### Automatic extraction

The asynchronous intake at `POST /api/intake/extractions` preserves originals, uses
StructaDoc layout plus a paired AI Tutor multi-image analysis API, and creates
active items only for source-backed incorrect attempts. It supports one image
with multiple questions and one question spanning multiple images. Correct and unknown
results remain available without creating mistakes.

In **上传任务** at `/admin`, open a task’s **详情** to see its original images and grading results.
Submit a hint to adjust one pending mistake or reanalyze a completed upload. Version history and failed-job retry are available. A task submitted with manual start shows **待开始分析** and a **开始分析** button.
Provide both upstreams together (`EMENDA_TUTOR_BASE_URL`, `EMENDA_TUTOR_API_KEY`,
`EMENDA_LAYOUT_BASE_URL`, `EMENDA_LAYOUT_API_KEY`) or omit all four for an installation
without analysis. Partial configuration fails preflight. See [Automatic extraction](docs/modules/AutomaticExtraction.md),
the [paired AI Tutor implementation](integrations/ai-tutor/README.md) and the
[configuration upgrade guide](docs/development/Deployment.md#upgrading-configuration).

### HTTP contracts

The lifecycle contract is [mistake-http-v16](docs/Integration/mistake-http-v16.json) and the
extraction contract is [emenda-extraction-v28](docs/Integration/emenda-extraction-v28.json);
both are served anonymously under `GET /contracts/{version}.json`. Earlier published
documents (`mistake-http-v1` through `v12`, `emenda-intake-v1`, and `emenda-extraction-v1` through `v22`) stay available as historical versions.

### Conversation collection retired (schema v31, contract v11)

Emenda no longer collects mistakes from AI Tutor conversations. Contract v11 drops
`/api/mistakes/conversation-collections` (admit, status, stop) and
`/api/mistakes/{id}/conversation-analysis`, the `conversationSource`/`conversationActive` members
and the `conversation` source kind. Schema v31 copies both collection tables, every conversation
mistake and its process logs unchanged into `legacy_archive`, then removes them together with
`mistake_item.conversation_active`; extraction and legacy mistakes are untouched. The
`Emenda:ConversationCollection` configuration and the `EMENDA_CONVERSATION_*` variables of
`start.sh` are no longer read. Nothing references the objects under `mistakes/conversation/` any
more and no route reads or signs them; remove that prefix from the bucket once the archive is no
longer needed. v31 is forward-only: back up the database before upgrading.

### Exam annotations (schema v43)

A signed collection caller can read `exams/{id}/annotations/summary` and `exams/{id}/pages/{position}/annotation`. The teacher portal authorizes the actor and supplies the subject and teacher account on PUT to the latter route. The server derives the immutable page ID and stores one JSONB document per student, exam and position in `student_exam_annotation`, with the last teacher, update time and edit token. A document contains up to 2,000 marks and 1,000,000 JSON characters. Clearing marks writes an empty document. Stale or missing tokens on subsequent saves return 409. No rendered images or revision history are stored.

### Private paper record revisions (schema v50)

Schema 51 adds private worksheet and confirmed mistake overlays for the Ruoyu review workflow. See [migration and access requirements](docs/database/migrations.md#schema-51--material-annotations). Original exam pages keep their existing annotation store.

Schema 50 adds `paper_record_revision`, the only table that stores formatVersion 1 private exam record snapshots. Each row is one complete, independently readable snapshot scoped to an archived exam by `(student_id, exam_id)` with a cascading foreign key to `student_exam`, and identified by a monotonic `revision` starting at 1. The request key and its SHA-256 digest, the format version, the service-supplied actor and the creation time are columns outside the `jsonb` body; activity context, position lineage and fact provenance stay inside the body per [the private exam record specification](docs/design/ExamRecords.md). A revision is never updated or deleted individually: a correction is a new revision. Deleting the archived exam deletes every revision and leaves no detached copy, while removing a mistake link, a catalog link or a source page leaves revisions untouched. There is no GIN index and no per-question table. See [storage and sizing](docs/database/paper-record-revision.md) and [migration history](docs/database/migrations.md).

### Worksheet collection and archival (schema v35)

A learner can withdraw a pending mistake or a voluntarily collected correct answer while retaining the question in the recognized total. The database permits releasing its verified item binding during withdrawal. A subsequent collection binds a fresh item to the same question. Each withdrawal preserves the inspected question and its ordered crops in the administrator detail. Confirming or withdrawing the last pending item archives the upload and hides it from caller task endpoints. The mistake image endpoint reads directly from the authorized item. See the [correction contract](docs/Integration/extraction-corrections-v2.md).

### Original answers and review (schema v29)

Schema v29 drops the practice table and its attachment routes. An original answer stays in
the mistake content with the question, reference answer, explanation and evidence. Review
records the confirmed root cause. A retained confirmed mistake keeps its referenced crops
after task deletion. Upgrade Portal clients before the service. Restoring a pre-upgrade
database backup and its matching image is required to roll back this migration.

### Display sizes (schema v23)

Every displayed mistake image (legacy and extraction original/supplement/crop)
has `medium` (800 px), `small` (400 px) and `thumbnail` (200 px) JPEG variants next to it. They are
queued when an image is written, generated by a background worker, rendered on demand when missing and
removed together with their parent, including when an administrator deletes a task; retained confirmed
mistakes keep their crops and thumbnails. Schema v23 queues all existing images, so current tasks and
confirmed mistakes are backfilled automatically. See [Display sizes](docs/Integration/ImageVariants.md).

### Unified mistake source (schema v24–v26, contracts v7–v8)

Every mistake carries one source-independent shape: `source_kind` (`extraction`, `conversation`
or `legacy`), `source_caller`, `content` (question text and an `images` list matching `source_regions`
in order, each marked as a question image or an original) and `source_detail`. The database trigger and
the application's `MistakeMaterializer` derive them from the source-specific columns with one mapping;
caller scoping, source checks and archive reads use them, and `mistake-http-v7` returns `sourceKind` and
`content` on every mistake next to the unchanged v6 fields. The v24 upgrade is forward-only and backfills
existing rows automatically; schema v25 resolves the caller of mistakes whose extraction task was deleted
earlier; contract v7 needs no schema change. Schema v26 makes these columns the only record: it checks that
every old value is recoverable from them, then drops `analysis_snapshot`, `conversation_source`,
`conversation_caller` and the trigger. It is forward-only, so back up the database before upgrading. Contract
v8 no longer returns `analysisSnapshot` (its text is `content`); every v8 response is also valid v7. See the
[unified mistake intake design](docs/design/UnifiedMistakeIntake.md).

Schema v27 drops the unused `mistake_analysis` table and `reanalyze_job.analysis_input` (left from the analysis
retired in v19); the upgrade refuses to run while either holds data. Schema v28 drops the retired `reanalyze_job`
and `product_intake_request` tables after copying any remaining rows into `legacy_archive`.

### Database schema v20

Schema v20 adds persistent AI proposals, original-question supplements and crop cleanup.
Only current incorrect items have formal crops; originals and accepted supplements stay.
Old geometry, checkpoints and log crop snapshots are retired irreversibly while version
and idempotency receipts remain. Object references are fenced against physical cleanup.
Cleanup skips objects marked `legacy=true`. Explicit job deletion or revision can still
retire objects after reference checks. The [existing-data geometry migration](docs/Integration/extraction-corrections-v2.md)
requires a reviewed inventory and authorization. Shared test/production acceptance is separate
from a successful build.

### Database schema v19

Schema v19 drops the managed source tables (`source_*`, `legacy_return*`, `layout_job*`)
and their guard triggers. The upgrade locks those tables and refuses to run, leaving the
database unchanged, if any of them holds a row; mistakes, practices, logs, extraction,
conversation and analysis data are untouched. v19 is forward-only. See
[migration history](docs/database/migrations.md).


## Layout

- `src/` — service solution (`Host`, `Service`, `Domain`, `Database`, `Tests`)
- `docs/` — versioned HTTP contract and documentation
- `manifest/` — minimal source package manifest used by the build rehearsal
- `vendor/` — shared components vendored from Ruoyu.Study and maintained independently here
- `start.sh` — container start entry point

## Build

```bash
dotnet build src/Emenda.sln -c Release
dotnet test src/Tests/Emenda.Domain.Tests/Emenda.Domain.Tests.csproj -c Release
```

The database-backed suites need PostgreSQL 15 and a dedicated connection; the image build
needs Docker.

For real PostgreSQL + S3 acceptance, use the repository-owned
[standalone verification entry point](docs/development/StandaloneVerification.md).

## Container images

`release.yml` publishes multi-platform (amd64/arm64) images to GitHub Container Registry
for version tags only; merges to `main` run CI and do not build images.

| Tag | Meaning |
|---|---|
| `ghcr.io/philfanzhou/emenda:latest` | latest stable release |
| `ghcr.io/philfanzhou/emenda:X.Y.Z` (also `X.Y`, `X`) | stable semantic version |
| `ghcr.io/philfanzhou/emenda:X.Y.Z-rc.N` | prerelease |

Every tag also produces a GitHub Release with generated notes. See
[Automation](docs/development/Automation.md) for the workflow contract and the release
process.

## License

MIT — see [LICENSE](LICENSE).
