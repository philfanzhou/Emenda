using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamUploadTime : Migration
{
    internal const string MigrationId = "20270102040000_ExamUploadTime";

    internal static readonly string[] Columns =
    [
        "student_exam|created_at|timestamp with time zone|N",
    ];

    internal static readonly string[] Indexes =
    [
        "student_exam_created_idx|student_exam|student_id,created_at,id|N",
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE student_exam ADD COLUMN created_at timestamptz NULL DEFAULT clock_timestamp();
        UPDATE student_exam e SET created_at = sub.first_at FROM (
            SELECT student_id, exam_id, min(created_at) AS first_at
            FROM paper_record_revision GROUP BY student_id, exam_id
        ) sub WHERE sub.student_id=e.student_id AND sub.exam_id=e.id;
        ALTER TABLE student_exam ALTER COLUMN created_at SET NOT NULL;
        CREATE INDEX student_exam_created_idx ON student_exam(student_id, created_at, id);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE student_exam DROP COLUMN created_at;
        """);
}
