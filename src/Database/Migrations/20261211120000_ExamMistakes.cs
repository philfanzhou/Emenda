using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamMistakes : Migration
{
    internal const string MigrationId = "20261211120000_ExamMistakes";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE extraction_deletion ADD COLUMN status_before_deletion text;
        ALTER TABLE mistake_item ADD COLUMN source_exam_id uuid,
            ADD CONSTRAINT mistake_item_source_exam_fk FOREIGN KEY (student_id, source_exam_id)
            REFERENCES student_exam(student_id, id);
        CREATE INDEX mistake_item_source_exam_idx ON mistake_item(student_id, source_exam_id);

        -- Earlier versions could share a job across papers. Only bind unambiguous history.
        WITH sources AS (
            SELECT student_id, analysis_job, (array_agg(id))[1] AS exam_id
            FROM student_exam WHERE analysis_job IS NOT NULL
            GROUP BY student_id, analysis_job HAVING count(*) = 1
        )
        UPDATE mistake_item m SET source_exam_id = s.exam_id FROM sources s
        WHERE m.student_id = s.student_id AND m.source_kind = 'extraction'
          AND m.source_upload_id = 'extract:' || replace(s.analysis_job::text, '-', '');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE mistake_item DROP COLUMN source_exam_id;
        ALTER TABLE extraction_deletion DROP COLUMN status_before_deletion;
        """);
}
