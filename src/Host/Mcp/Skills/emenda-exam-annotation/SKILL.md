---
name: emenda-exam-annotation
description: Plan and inspect red corrections directly on authorized exam pages. Use for upright placement, preserving handwriting and comparing saved marks with previews.
---

# Correct the paper in place

Read `emenda_get_exam_annotations` and the authorized original by position and pageId. Compare the upright display to the written direction and rotate only the viewing copy. Normalize x by displayed width and y by displayed height. Keep coordinates within the unit rectangle. Use displayed width for stroke width, check size and fontSize.

Keep the current version 1 document and its marks unchanged and in order. Append uniquely identified marks with id, batchId, type, width and red #ff0000. For pen supply at least two points. Use x, y and size for a check or x, y, fontSize and brief text for a correction. Circle a missed condition or point to the first wrong step. Put the correct answer in nearby open space and longer reasoning in the report. Preserve handwriting, diagrams, school marks and answer numbers.

Call `emenda_preview_exam_annotations` with position, pageId, baseEditToken (null initially) and document. Inspect at full scale for clipping, overlap, incorrect orientation or text too small to read. A read-only inspection uses a null document. A preview ends here.

If saving is requested and authorized, call `emenda_save_exam_annotations` with the same fields. Reload and reconcile a stale edit token. Read back each modified document and preview the stored version with the new token and a null document. Compare mark IDs, coordinates, counts and original hashes.
