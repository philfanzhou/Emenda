# Direct mistake admission (schema 56)

A validated marking submission writes eligible mistakes directly through the API. Extraction publishes an incorrect answer or a correct answer explicitly requested for collection. Uncertain judgments remain in the analysis. No person has to approve an item for the learner to see it.

The [mistake API](../Integration/mistake-http-v16.json) and [extraction API](../Integration/emenda-extraction-v28.json) expose active items without a review filter, reviewer or decision timestamp. A correction can withdraw an item. The row and its original ID remain for source binding, replay and history. Ordinary lists, counts, detail, image and re-practice reads exclude withdrawn items. Administrative withdrawal evidence has separate access checks. The historical deletion receipt field `retainedConfirmed` counts retained active items.

A [post-admission audit](../modules/review-signals.md) uses an independent `mistakeAudit` task. Its queue, lease and resolution can represent a later AI check without duplicating state on the item. A learning workflow can require a resolved audit independently of visibility in the mistake book. Homework grading and feedback retain their own states.

## Upgrade from schema 55

1. Drain old callers and workers. Take a restorable database backup before applying `20261231030000_DirectMistakes`. Keep the matching image store and application artifacts.
2. Run the standard schema upgrade. It adds `withdrawn_at` and drops `review_status`, `reviewer_id`, `reviewed_at` and their indexes. The new list index covers student, subject and grade.
3. Verify active counts and image reads per learner. Deploy the matching portal clients, MCP gateway and teaching packages before resuming writes. Remove grants for obsolete extraction review and exam confirmation operations.

| Previous item | Result |
| --- | --- |
| Confirmed (2) | Active with the same ID |
| Pending (1) | Active unless the current linked extraction revision identifies a non-error with no explicit collection request |
| Withdrawn, rejected or other status | Hidden with a withdrawal timestamp from the prior decision, update or creation time |

The migration keeps historical receipts and logs. The down migration reconstructs visibility as confirmed or rejected, losing the old distinction between pending and confirmed and the reviewer details. Restore the pre-upgrade backup for exact rollback.

## Direct admission and independent verification

User Portal authorizes the learner. Automation hosts the Skill providers. Emenda owns validated HTTP APIs, item identity and audit leases. All first caller-owned admissions, including direct extraction and exam submissions, produce a visible item and one independent mistakeAudit in the same transaction. Verification gates learning eligibility. Replays, synchronization and recrops preserve identity. Withdrawal closes open work. Existing data is not rescanned. No additional migration follows schema 56.
