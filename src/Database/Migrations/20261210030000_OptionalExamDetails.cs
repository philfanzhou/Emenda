using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class OptionalExamDetails : Migration
{
    internal const string MigrationId = "20261210030000_OptionalExamDetails";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE student_exam ALTER COLUMN title DROP NOT NULL,
            ALTER COLUMN subject DROP NOT NULL, ALTER COLUMN exam_date DROP NOT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE student_exam ALTER COLUMN title SET NOT NULL,
            ALTER COLUMN subject SET NOT NULL, ALTER COLUMN exam_date SET NOT NULL;
        """);
}
