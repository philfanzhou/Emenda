# Emenda Documentation

Emenda is a self-hosted, AI-driven mistake-management service for learning platforms,
extracted from the Ruoyu.Study platform and now an independent open-source product.

[Mistake origins and material queries](Integration/MaterialOrigins.md)

[Material feedback and report revisions](Integration/Feedback.md)

## Exam analysis design

- [Private learning operations](./Integration/MCP.md)
- [Target paper workflow, Markdown revisions and complete PDF](./design/ExamAnalysis.md)
- [Proposed provider operations, permissions and teaching skills](./Integration/ExamAnalysisProvider.md)
- [Historical exam capture rehearsal and recovery decisions](./Integration/ExamRecordHistoricalCapture.md)
- [Private exam record schema, evidence rules and compatibility](./design/ExamRecords.md)
- [Scoped candidate links and review lifecycle](./design/CandidateRecordScopes.md)
- [Evidence-backed score allocation](./design/ScoreNormalization.md)
- [Private exam record JSON Schema, formatVersion 1](./design/ExamRecords.v1.schema.json)
- [Private exam record synthetic examples](./design/ExamRecordsExamples.md)
- [Private exam record regression and evaluator-only answer key](./design/ExamRecordRegression.md)
- [Independent record-only MCP readback and case matrix](./Integration/ExamRecordReadback.md)
- [Private exam record identity, alignment, precedence and authority](./design/ExamRecordIdentity.md)
- [Private exam record identity decision tables and expected matches](./design/ExamRecordIdentityExamples.md)
- [Private exam record matcher implementation and criterion traceability](./design/ExamRecordMatcher.md)
- [Private exam record rule catalogue, coverage and score reconciliation](./design/ExamRecordRuleCatalogue.md)
- [Scoped record reconciliation and field authority](./design/ExamRecordReconciliation.md)

## Authoritative product documentation

| Document | Purpose |
|---|---|
| [README.md](../README.md) | Product overview, configuration, intake paths, contracts and schema |
| [SECURITY.md](../SECURITY.md) | Reporting a vulnerability and deployment security expectations |
| [CONTRIBUTING.md](../CONTRIBUTING.md) | Local build/test workflow and pull-request expectations |
| [Deployment](./development/Deployment.md) | Container deployment, required configuration, health checks and API examples |
| [Image normalization](./operations/image-orientation.md) | StructaDoc integration and staged image recovery |
| [Automation and releases](./development/Automation.md) | CI/CodeQL/Dependabot workflows, GHCR image tags and the release process |
| [Direct admission](./database/DirectMistakes.md) | Schema 56 upgrade, item visibility and rollback |
| [Lifecycle contract](./Integration/mistake-http-v16.json) | Current `/api/mistakes` lifecycle wire (read, update, delete, presigned and sized image reads) |
| [Private paper record revision storage, reads, writes and sizing](./database/paper-record-revision.md) | Scoped JSONB snapshots, indexes, migration, retention, rollback, immutable revision reads, compare-and-save writes, receipts, staging and measurement for formatVersion 1 private exam records |
| [Extraction image reconciliation](./operations/extraction-image-reconciliation.md) | Daily audit, conditional cleanup and recovery |
| [Display sizes](./Integration/ImageVariants.md) | Image kinds, thumbnail sizes, generation, automatic backfill and cleanup with task deletion |
| [Standalone verification](./development/StandaloneVerification.md) | Task-owned PostgreSQL/S3 acceptance entry point (still targets the removed `/api/intake/uploads`; needs porting to extraction) |
| [Local acceptance record](./development/StandaloneVerificationResult.md) | Observed checks, runtime versions, tested binary hashes and unverified boundaries |
| [Automatic extraction](./modules/AutomaticExtraction.md) | Multi-image grouping, AI judgment, asynchronous intake, admin correction and retained history |
| [Extraction HTTP contract](./Integration/emenda-extraction-v28.json) | Asynchronous intake with optional manual start, one stored picture per question, caller-scoped revisions, and direct collection |
| [Paired AI Tutor source](../integrations/ai-tutor/README.md) | Exact upstream baseline and complete shared-provider implementation patch |

## Inherited service documentation

The directories below were inherited from the Ruoyu.Study Mistake service. They still
describe the platform-era implementation (including stale gRPC-era descriptions) and are
being rewritten for the standalone product. Treat `README.md` as authoritative for the
product surface until a document says otherwise.

| Entry | Purpose |
|---|---|
| [overview/](./overview/README.md) | Service-level overview inherited from the platform |
| [modules/](./modules/README.md) | Internal business capabilities |
| [Integration/](./Integration/README.md) | External system interactions |
| [database/](./database/README.md) | Data structures and ownership |
| [development/](./development/README.md) | Development and verification entry points |

The domain terminology inherited from the platform is in [CONTEXT.md](../CONTEXT.md).

## Homework re-practice sources

POST /api/repractice/sources requires the existing product caller key and the caller's verified student and subject scope. Supply studentId, subjects, optional examId and after (last UUID). Read items until after is null. The independent HomeworkRepracticeSourcesV1 projection keeps the pinned v16 mistake contract unchanged. Each page returns at most 200 active records with original identity, collection time, revision, source exam ID, a short statement preview and optional catalog linkage. Supplying 1–100 questionIds filters the same scope and includes causes for historical comparison. The caller rebuilds the student slice only after a successful complete read. A missing link never deletes a submitted homework result. This operation cannot create a mistake or start analysis.

- [Marking admission contract](Integration/Marking.md)
- [Review dispatch](modules/review-signals.md)
