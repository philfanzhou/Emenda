using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class WorksheetArchive : Migration
{
    internal const string MigrationId = "20261210020000_WorksheetArchive";
    internal static readonly string[] Columns =
    [
        "worksheet_page|student_id|text|N",
        "worksheet_page|id|uuid|N",
        "worksheet_page|sha256|text|N",
        "worksheet_page|content_type|text|N",
        "worksheet_page|length|integer|N",
        "worksheet_page|width|integer|N",
        "worksheet_page|height|integer|N",
        "worksheet_page|orientation|integer|Y",
        "student_exam|student_id|text|N",
        "student_exam|id|uuid|N",
        "student_exam|title|text|N",
        "student_exam|subject|integer|N",
        "student_exam|exam_date|date|N",
        "student_exam|score|numeric|Y",
        "student_exam|max_score|numeric|Y",
        "student_exam|pages|uuid[]|N",
        "student_exam|admission_hash|text|N",
        "student_exam|analysis_job|uuid|Y",
        "student_exam|result_version|integer|Y",
        "student_exam|result_total|integer|Y",
        "student_exam|result_incorrect|integer|Y",
        "student_exam|result_uncertain|integer|Y",
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE worksheet_page (
            student_id text NOT NULL,
            id uuid NOT NULL,
            sha256 text NOT NULL,
            content_type text NOT NULL,
            length integer NOT NULL,
            width integer NOT NULL,
            height integer NOT NULL,
            orientation integer,
            PRIMARY KEY (student_id, id));
        CREATE TABLE student_exam (
            student_id text NOT NULL,
            id uuid NOT NULL,
            title text NOT NULL,
            subject integer NOT NULL,
            exam_date date NOT NULL,
            score numeric,
            max_score numeric,
            pages uuid[] NOT NULL,
            admission_hash text NOT NULL,
            analysis_job uuid,
            result_version integer,
            result_total integer,
            result_incorrect integer,
            result_uncertain integer,
            PRIMARY KEY (student_id, id));
        CREATE INDEX student_exam_date_idx ON student_exam(student_id, exam_date, id);
        """);
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE student_exam, worksheet_page;");
}
