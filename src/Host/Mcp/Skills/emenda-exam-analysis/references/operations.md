# Private operations through Ruoyu

Use only the public emenda_ names. All calls use a requestId UUID, an examId and a payload containing a JSON object serialized as a string. Only emenda_list_exams substitutes the authorized subject number for examId. Keep identity, reviewer, caller, grant and scope identifiers out of payloads. A tool may return success false with a domain issue. A transport timeout is an unknown outcome.

For a new private report use emenda_save_exam_report with expectedRevision 0, formatVersion 1, reason and body. To revise, load emenda_get_exam_report_draft and use emenda_update_exam_report with the current expectedRevision and complete body or a replace object containing an exact unique before string and the desired after string. Preserve unchanged sections. The result is always a full Markdown revision.

Call emenda_validate_exam_analysis with expectedRevision. Resolve issues and reassess warnings. Reload if evidence changed. Publish through emenda_publish_exam_report only when authorized, using the validated expectedRevision, expectedPublished (null initially) and fingerprint. Compare emenda_get_exam_report for that revision with the saved digest. Read emenda_list_exam_mistakes through the last cursor. Do not expect a report operation to review items.

## Interrupted work

Keep the complete message within 64 KiB. For larger authorized writes serialize the domain object as UTF-8 once. Reuse the same requestId and tool throughout. Use the draft revision as a decimal string for report baseVersion and the inventory fingerprint for annotation or candidate baseVersion.

- Begin with stage begin, baseVersion, length in bytes and lower-case hex sha256 of the whole body.
- Send stage part, zero-based part, unpadded Base64URL data and sha256 of each raw part. Use the returned partSize except for the last part.
- For large annotation saves inspect the pending preview using a separate preview request with uploadRequestId and the whole sha256. Then send stage commit and the whole sha256 on the original write.
- After a lost response send stage receipt with the whole sha256 or replay exactly. For a pending upload resend identical missing parts. On a stale version read current state and reapply only the intended change. Stop on revocation. After interruption compare committed receipts and actual item states before sending outstanding decisions.

Keep request IDs and hashes in the authorized task record. Exclude images, student identities, draft text and tokens from diagnostic logs.
