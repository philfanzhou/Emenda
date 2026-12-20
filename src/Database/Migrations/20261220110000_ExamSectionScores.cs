using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamSectionScores : Migration
{
    internal const string MigrationId = "20261220110000_ExamSectionScores";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE student_exam
            ADD COLUMN score_a numeric, ADD COLUMN max_score_a numeric,
            ADD COLUMN score_b numeric, ADD COLUMN max_score_b numeric,
            ADD COLUMN score_token uuid NOT NULL DEFAULT gen_random_uuid();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE student_exam DROP COLUMN score_a, DROP COLUMN max_score_a,
            DROP COLUMN score_b, DROP COLUMN max_score_b, DROP COLUMN score_token;
        """);
}
