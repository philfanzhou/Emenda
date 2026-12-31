using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class MaterialOrigins : Migration
{
    internal const string MigrationId = "20261231020000_MaterialOrigins";

    protected override void Up(MigrationBuilder builder) => builder.Sql("""
        ALTER TABLE mistake_item
            ADD COLUMN material_kind text,
            ADD COLUMN material_id uuid,
            ADD COLUMN material_question_id uuid,
            ADD CONSTRAINT mistake_material_complete CHECK (
                (material_kind IS NULL AND material_id IS NULL AND material_question_id IS NULL)
                OR (material_kind IS NOT NULL AND material_kind IN ('exam','worksheet','homework')
                    AND material_id IS NOT NULL AND material_id <> '00000000-0000-0000-0000-000000000000'
                    AND material_question_id IS NOT NULL AND material_question_id <> '00000000-0000-0000-0000-000000000000'));

        -- Never infer an upload from a crop job ID. Use the archived parent or its attested recovery record.
        CREATE TEMP TABLE material_backfill ON COMMIT DROP AS
        WITH candidates AS (
            SELECT m.id, m.source_detail#>>'{marking,kind}' AS kind,
                   (m.source_detail#>>'{marking,id}')::uuid AS parent,
                   (m.source_detail#>>'{marking,markingQuestionId}')::uuid AS question
            FROM mistake_item m WHERE m.source_detail->'marking' IS NOT NULL
            UNION
            SELECT m.id,'exam',e.id,q.id
            FROM mistake_item m JOIN extraction_question q ON q.item_id=m.id
            JOIN student_exam e ON e.student_id=m.student_id AND e.analysis_job=q.job_id
            WHERE m.source_detail->'marking' IS NULL
            UNION
            SELECT m.id,'worksheet',w.id,q.id
            FROM mistake_item m JOIN extraction_question q ON q.item_id=m.id
            JOIN student_worksheet w ON w.student_id=m.student_id AND w.analysis_job=q.job_id
                AND w.caller='caller:'||m.source_caller
            WHERE m.source_detail->'marking' IS NULL
            UNION
            SELECT m.id,'worksheet',w.id,(r->>'questionId')::uuid
            FROM student_worksheet w JOIN student_material_annotation a
              ON w.id=a.source_id AND a.source_kind='worksheet' AND w.student_id=a.student_id
              AND w.caller='caller:'||a.caller AND a.source_image_key=w.pages[a.position]::text
            CROSS JOIN LATERAL jsonb_array_elements(a.document_json#>'{recovery,items}') r
            JOIN mistake_item m ON m.id::text=r->>'itemId' AND m.student_id=w.student_id
              AND (m.source_caller IS NULL OR m.source_caller=a.caller)
            WHERE r->>'kind'='worksheet' AND r->>'id'=w.id::text
        ) SELECT * FROM candidates;

        DO $$
        BEGIN
            IF EXISTS (SELECT id FROM material_backfill GROUP BY id HAVING count(*) > 1)
                OR EXISTS (SELECT FROM material_backfill b JOIN mistake_item m ON m.id=b.id
                    WHERE b.kind IS NULL OR b.parent IS NULL OR b.question IS NULL
                       OR (m.source_exam_id IS NOT NULL AND (b.kind<>'exam' OR m.source_exam_id<>b.parent))) THEN
                RAISE EXCEPTION 'Conflicting or incomplete material evidence. Repair before retrying.';
            END IF;
        END $$;
        UPDATE mistake_item m SET material_kind=b.kind, material_id=b.parent, material_question_id=b.question
        FROM material_backfill b WHERE b.id=m.id;
        CREATE UNIQUE INDEX mistake_material_idx ON mistake_item
            (student_id,material_kind,material_id,material_question_id,source_caller);
        """);

    protected override void Down(MigrationBuilder builder) => builder.Sql("""
        ALTER TABLE mistake_item DROP COLUMN material_kind, DROP COLUMN material_id, DROP COLUMN material_question_id;
        """);
}
