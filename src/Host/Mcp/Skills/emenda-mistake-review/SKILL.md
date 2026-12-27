---
name: emenda-mistake-review
description: Inspect pending exam pictures and reconcile explicitly selected review decisions. Use for exact pair checks, resumable confirmation and post-archive verification.
---

# Review exact items

Open `emenda_get_exam_review` for the selected exam. Page through the current version and pending pairs. Ask for each selected picture with expectedVersion, questionId and itemId. Compare the actual joined image to the original and answer card. Check number, crop order, diagram labels, legibility, final answer, reference solution, explanation and evidence. Reject duplicate credit for overlapping questions. Leave unreadable, uncertain or incomplete evidence pending. Record which check failed.

Only proceed when the user requested review and the corresponding capability is listed. A preview, a report request or submission alone stops here. Do not supply reviewer identity. Carry the exact pictureSha256 returned for each inspected pair.

Use `emenda_review_exam_mistake` for one decision with explicit scope selected, expectedVersion, decisionType confirm or reject, and pairs containing exactly one questionId, itemId and pictureSha256. Give a specific reason for a rejection. Use `emenda_confirm_exam_mistakes` only for an explicitly selected batch of eligible pairs and decisionType confirm. Never approve by count alone.

Check completed IDs, per-item outcomes and pending count. On interruption replay the identical requestId and payload before continuing. Read the current pairs again. Use a fresh request for remaining verified pairs only. A changed version, picture, answer or mapping invalidates earlier approval. Reinspect before deciding. Stop on revoked access.

After the last decision verify archive status. Read back every page of `emenda_list_exam_mistakes` for this exam when permitted and reconcile IDs with confirmed decisions. Report unresolved items and keep publication separate.
