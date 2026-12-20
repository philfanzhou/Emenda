using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamAnnotations : Migration
{
    internal const string MigrationId = "20261220000000_ExamAnnotations";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE student_exam_annotation (
            student_id text NOT NULL,
            exam_id uuid NOT NULL,
            position integer NOT NULL,
            page_id uuid NOT NULL,
            document_json jsonb NOT NULL,
            edit_token uuid NOT NULL,
            updated_by uuid NOT NULL,
            updated_at timestamptz NOT NULL,
            PRIMARY KEY (student_id, exam_id, position),
            CONSTRAINT annotation_exam_fk FOREIGN KEY (student_id, exam_id)
                REFERENCES student_exam(student_id, id) ON DELETE CASCADE);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE student_exam_annotation;");
}
