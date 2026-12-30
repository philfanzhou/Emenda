# Review and extraction wakeups

Migration 53 queues new exams with pages and a subject, caller-owned worksheets, and mistake pictures in the native review queue. Exams use the study-platform integration identity. The change does not import old uploads. Queue reads include due instants. Notifications on ruoyu_review and ruoyu_change contain only a hashed student routing key. Active work still requires a teacher grant, subject scope, live lease and source version.

The holder of an initial claim may fetch pending mistake images. A complete, unambiguous review containing a wrong answer can confirm a pending item atomically with its marks and history. All-correct pending items may be rejected with a reason. Ambiguous readings require evidence. Confirmed items retain the existing correction contract.

Extraction uses a separate PostgreSQL session listening on ruoyu_extraction before draining jobs, corrections, supplements and storage cleanup. Retries and running leases set the next deadline. Retained objects sleep until revision or deletion. Reconnect performs a fresh drain. Do not use transaction pooling for listeners. Roll back with the matching database snapshot.
