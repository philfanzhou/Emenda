# Review and extraction wakeups

Material publication accepts ruoyu-review 2.2.0 documents and keeps accepting 2.1.0 during a rolling upgrade. Deploy Emenda before the new review renderer. Exercita checks the audit against the preview. Emenda preserves the provider's page and item audit data inside the existing annotation JSON and verifies the stored document before completing the task. Audit metadata never overrides a missing source match, open gap or inconclusive confirmation. No schema migration is required for this change.

Migration 54 keeps initial review dispatch for newly eligible exams and caller-owned worksheets. Changes to mistake pictures notify readers without creating an initial review. Pending discovery and initial claims exclude mistakes, including previously queued initial tasks. Explicit feedback remains available. See [marking admission](../Integration/Marking.md).

Extraction uses a separate PostgreSQL session listening on ruoyu_extraction before draining jobs, corrections, supplements and storage cleanup. Retries and running leases set the next deadline. Retained objects sleep until revision or deletion. Reconnect performs a fresh drain. Do not use transaction pooling for listeners. Roll back with the matching database snapshot.

First admission also sends the existing transactional review notification for a separate mistakeAudit ticket. No new listener or polling interval is required. The [admission contract](../Integration/Marking.md#first-admission-audit) defines gating, resolution and replay.
