using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class DirectMistakes : Migration
{
    internal const string MigrationId = "20261231030000_DirectMistakes";

    protected override void Up(MigrationBuilder builder) => builder.Sql("""
        ALTER TABLE mistake_item ADD COLUMN withdrawn_at timestamp with time zone;
        -- Preserve identities for corrections, historical references and idempotent replays.
        -- An undecided model outcome alone is insufficient evidence for admission.
        UPDATE mistake_item m SET withdrawn_at = coalesce(m.reviewed_at, m.updated_at, m.created_at)
        WHERE m.review_status NOT IN (1, 2) OR (m.review_status = 1 AND EXISTS (
            SELECT FROM extraction_question q JOIN extraction_job j ON j.id=q.job_id
            JOIN extraction_revision r ON r.job_id=j.id AND r.version=j.version
            CROSS JOIN LATERAL jsonb_array_elements(r.snapshot_json->'questions') v
            WHERE q.item_id=m.id AND v->>'itemId'=m.id::text
              AND v#>>'{question,outcome}' IS DISTINCT FROM 'incorrect'
              AND v#>>'{question,includedByRequest}' IS DISTINCT FROM 'true'));
        ALTER TABLE mistake_item DROP COLUMN review_status, DROP COLUMN reviewer_id, DROP COLUMN reviewed_at;
        CREATE INDEX "IX_mistake_item_student_id_subject_grade" ON mistake_item(student_id,subject,grade);
        """);

    protected override void Down(MigrationBuilder builder) =>
        builder.Sql("""
            -- Reconstruct visibility only. Exact reviewer provenance requires the pre-upgrade backup.
            ALTER TABLE mistake_item ADD COLUMN review_status integer, ADD COLUMN reviewer_id varchar(36),
                ADD COLUMN reviewed_at timestamp with time zone;
            UPDATE mistake_item SET review_status = CASE WHEN withdrawn_at IS NULL THEN 2 ELSE 3 END,
                reviewed_at = withdrawn_at;
            ALTER TABLE mistake_item ALTER COLUMN review_status SET NOT NULL, DROP COLUMN withdrawn_at;
            DROP INDEX "IX_mistake_item_student_id_subject_grade";
            CREATE INDEX "IX_mistake_item_review_status" ON mistake_item(review_status);
            CREATE INDEX "IX_mistake_item_student_id_subject_grade_review_status"
                ON mistake_item(student_id,subject,grade,review_status);
            """);
}
