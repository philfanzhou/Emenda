# Review and extraction wakeups

Material publication accepts ruoyu-review 2.2.0 documents and keeps accepting 2.1.0 during a rolling upgrade. Deploy Emenda before the new review renderer. Exercita checks the audit against the preview. Emenda preserves the provider's page and item audit data inside the existing annotation JSON and verifies the stored document before completing the task. Audit metadata never overrides a missing source match, open gap or inconclusive confirmation. No schema migration is required for this change.

Migration 54 keeps initial review dispatch for newly eligible exams and caller-owned worksheets. Changes to mistake pictures notify readers without creating an initial review. Pending discovery and initial claims exclude mistakes, including previously queued initial tasks. Explicit feedback remains available. See [marking admission](../Integration/Marking.md).

Extraction uses a separate PostgreSQL session listening on ruoyu_extraction before draining jobs, corrections, supplements and storage cleanup. Retries and running leases set the next deadline. Retained objects sleep until revision or deletion. Reconnect performs a fresh drain. Do not use transaction pooling for listeners. Roll back with the matching database snapshot.

First admission also sends the existing transactional review notification for a separate mistakeAudit ticket. No new listener or polling interval is required. The [admission contract](../Integration/Marking.md#first-admission-audit) defines gating, resolution and replay.

## Admission identity

The material review adapter recognizes questions already attached through the owning archive's extraction or its immutable recovery evidence. Lookup requires the same caller, student, material, subject scope and question ID. A stale attempt to collect such a question returns a conflict before staging a new extraction, preserving the original item and its learning history. A new marking admission still uses its regular idempotent receipt. Worksheet saves cannot create, drop or replace page recovery provenance.

## Direct admission and independent verification

User Portal authorizes the learner. Automation hosts the Skill providers. Emenda owns validated HTTP APIs, item identity and audit leases. All first caller-owned admissions, including direct extraction and exam submissions, produce a visible item and one independent mistakeAudit in the same transaction. Verification gates learning eligibility. Replays, synchronization and recrops preserve identity. Withdrawal closes open work. Existing data is not rescanned. No additional migration follows schema 56.
