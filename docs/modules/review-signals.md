# Review and extraction wakeups

Material publication accepts ruoyu-review 2.2.0 documents and keeps accepting 2.1.0 during a rolling upgrade. Deploy Emenda before the new review renderer. Exercita checks the audit against the preview. Emenda preserves the provider's page and item audit data inside the existing annotation JSON and verifies the stored document before completing the task. Audit metadata never overrides a missing source match, open gap or inconclusive confirmation. No schema migration is required for this change.

Migration 53 queues new exams with pages and a subject, caller-owned worksheets, and mistake pictures in the native review queue. Exams use the study-platform integration identity. The change does not import old uploads. Queue reads include due instants. Notifications on ruoyu_review and ruoyu_change contain only a hashed student routing key. Active work still requires a teacher grant, subject scope, live lease and source version.

The holder of an initial claim may fetch pending mistake images. A complete, unambiguous review containing a wrong answer can confirm a pending item atomically with its marks and history. All-correct pending items may be rejected with a reason. Ambiguous readings require evidence. Confirmed items retain the existing correction contract.

Extraction uses a separate PostgreSQL session listening on ruoyu_extraction before draining jobs, corrections, supplements and storage cleanup. Retries and running leases set the next deadline. Retained objects sleep until revision or deletion. Reconnect performs a fresh drain. Do not use transaction pooling for listeners. Roll back with the matching database snapshot.
