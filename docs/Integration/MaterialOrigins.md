# Mistake origins and material queries

Schema 55 stores an optional, all-or-none tuple on `mistake_item`. `material_kind` is `worksheet`, `exam` or `homework`. `material_id` identifies the submission or archive, and `material_question_id` identifies its question. The processing job and the catalog entry keep their separate identities. A correction or recrop retains the material identity.

## Upgrade

Back up the database and retain image references. Rehearse the migration against a restored database first. Verify ownership of the parent and its pages before importing any crop-only history. For older materials, the upgrade reads marking provenance, archived question bindings, or the recovery record attached to the correct worksheet page. Multiple distinct origins for an item, invalid tuples and duplicate caller-scoped question bindings stop the migration. Standalone jobs without a material retain a null tuple until an archive is attached. Attaching a historical worksheet also binds its items. A portal installation should investigate any remaining unbound rows before switching readers.

```sql
SELECT material_kind, review_status, count(*), count(material_question_id)
FROM mistake_item GROUP BY 1,2 ORDER BY 1,2;
```

Install Emenda before updating readers. Run the existing schema upgrade command and verify the schema before accepting writes. The upgrade does not submit reviews. If rollback is needed, stop writes, retain any newer submissions and follow the database restore procedure with the previous image. The previous schema guard rejects a newer catalog.

## Shared exam and worksheet questions

Both active extraction questions may reference one mistake. Its primary tuple and crop follow the preferred analysis. The other archive is recorded as `source_detail.linkedOrigin` with `kind`, `id`, `question` and `job`. This optional field needs no schema change. Keep it when materializing the row. Each material filter returns its own question identity, and each archive counts the mistake once. Unfiltered learning and review use one item ID. A change of preferred source retargets the outstanding audit and invalidates its previous lease. Job cleanup retains an active item. Older readers only see the primary tuple, so keep the updated reader when both origins must remain visible.

## Material reads

Use the existing product caller credential. Authorize the learner before requesting data. Both reads use the same caller and student scope and only include confirmed records. They never parse source upload tokens.

- `GET /api/mistakes?studentId=...&materialKind=worksheet&materialId=...&subject=0&grade=0&reviewStatus=4&page=1&size=10` returns the paged selection and echoes the parent. Send both material fields together. Do not combine them with the separate exam filter. Material items include the three origin fields.
- `GET /api/mistakes/material-counts?studentId=...&materialKind=exam&ids=...&ids=...` returns `data.materialKind` and a `data.counts` dictionary for 1–20 nonempty UUIDs. An absent or inaccessible parent yields zero. A failed request leaves counts unknown.

## Grades

A marking admission may include a trusted `grade` from 1 through 12. Otherwise, preserve the stored grade or use a single unambiguous confirmed grade on the same material. Unknown grades remain zero. Historical backfills must use evidence for the original school year. A learner's present grade alone is insufficient.
