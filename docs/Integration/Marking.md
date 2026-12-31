# Whole-question mistake admission

Schema 54 replaces the ruoyu_signal function. Exams and worksheet uploads still create initial tasks. Mistake inserts, changes to source regions and reopened items still notify readers. They never enqueue an initial review. Initial discovery, task listings and claims exclude mistake initials, including stale pending rows. Feedback uses its existing tickets and permissions. The migration changes no columns and does not backfill historic records.

## Trusted adapter

Exercita uses the existing private POST /api/repractice/review/{operation} service route with both the product caller key and X-Material-Review. Only this trusted adapter resolves the authorized original bytes and derives the following scope from the authenticated Portal request. Never expose this route or keys to an agent.

| Operation | Admission payload | Effect |
| --- | --- | --- |
| admitted | ids containing marking question UUIDs | Returns the subset with an existing extraction question receipt |
| admit | requestId, snapshot, revision, subject, complete question, images, ordered regions and optional composition | Stores a composed question picture and a confirmed mistake |
| recrop | Same payload, new requestId | Keeps the item identity, text and verdict, replaces the picture and expires its prior overlay |
| sync | requestId, snapshot, revision, subject and current question | Updates an existing item, revokes its eligibility when all definite errors disappear and never inserts a new mistake |

The request envelope has student, actor, grant, subjects, kind, id and admission. Kind is homework, exam or worksheet. The question comes from the committed result. A complete question with at least one wrong, incomplete or missing response qualifies. Text extraction is optional, including for visible blanks. A correct or unclear peer does not prevent admission. Native exam and worksheet writes check the question against the local page documents under a parent lock. Homework ownership and version are checked under the Exercita parent lock.

Each image carries a sourceId and base64 bytes. Regions use sourceId and upright normalized x0, y0, x1, y1 fractions. Optional composition.rows uses each zero-based region index exactly once. At most twelve regions and the existing private request size limit apply. The response returns requestId, markingQuestionId, itemId, primaryImage metadata and an authorized image reference, verified and replayed. Resolve images with the existing student-scoped mistake image reader.

## Persistence and retry

The extraction source key uses a private manual namespace. The stable extraction question ID derives from caller, student, kind, submission and marking question ID. This identity is independent of the question catalog, image hashes, actor, snapshot and requestId. Existing source uniqueness, question primary key, transaction locks and extraction revision receipts serialize repeated admission. A replay with a changed payload under the same request key is rejected. The internal path stages verified images and publishes the supplied result directly without starting layout or inference.

The existing source_detail.marking object holds the material kind, id, markingQuestionId, snapshot, revision and the response identities and judgements. The full educational body stays in the source documents. A failed downstream write is retried from the committed source. A recrop uses the existing extraction publisher. Legacy extraction semantics are unchanged.

Use a disposable PostgreSQL instance with MISTAKE_MIGRATION_TEST_CONNECTION. Run MarkingAdmissionTests, MaterialReviewTests and ExtractionSchemaPostgresTests. The admission test uses the HTTP host and file-backed storage with real PNGs. It checks concurrent admission, cross-page composition, receipt reuse, scoped identity, independent submissions, corrections and the absence of recursive review tasks.

When a committed source correction rejects an admitted item, the same transaction supersedes open feedback tickets for that caller, student and mistake. The correction invalidates the previous lease. Completed and withdrawn history remains available.
