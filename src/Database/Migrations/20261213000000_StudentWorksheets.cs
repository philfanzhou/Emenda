using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class StudentWorksheets : Migration
{
    internal const string MigrationId = "20261213000000_StudentWorksheets";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE student_worksheet (
            student_id text NOT NULL,
            caller text NOT NULL,
            id uuid NOT NULL,
            pages uuid[] NOT NULL,
            admission_hash text NOT NULL,
            created_at timestamptz NOT NULL,
            analysis_job uuid,
            result_total integer,
            result_incorrect integer,
            result_uncertain integer,
            PRIMARY KEY (student_id, caller, id));
        CREATE INDEX student_worksheet_date_idx ON student_worksheet(student_id, caller, created_at, id);
        CREATE UNIQUE INDEX student_worksheet_analysis_idx ON student_worksheet(analysis_job);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
            IF EXISTS (SELECT FROM student_worksheet) THEN RAISE EXCEPTION 'Cannot discard worksheet archives'; END IF;
        END $$;
        DROP TABLE student_worksheet;
        """);
}
