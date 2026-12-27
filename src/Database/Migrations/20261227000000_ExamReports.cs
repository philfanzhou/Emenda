using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamReports : Migration
{
    internal const string MigrationId = "20261227000000_ExamReports";

    internal static readonly string[] Columns =
    [
        "exam_report|id|uuid|N", "exam_report|student_id|text|N", "exam_report|exam_id|uuid|N",
        "exam_report|latest_revision|integer|N", "exam_report|published_revision|integer|Y",
        "exam_report|created_at|timestamp with time zone|N", "exam_report|updated_at|timestamp with time zone|N",
        "exam_report_revision|report_id|uuid|N", "exam_report_revision|revision|integer|N",
        "exam_report_revision|body|text|N", "exam_report_revision|format_version|integer|N",
        "exam_report_revision|author|text|N", "exam_report_revision|reason|text|N",
        "exam_report_revision|created_at|timestamp with time zone|N", "exam_report_revision|digest|text|N",
        "exam_report_revision|request_key|uuid|N", "exam_report_revision|subject|integer|N"
    ];

    internal static readonly string[] Indexes =
    [
        "exam_report_pkey|exam_report|id|U", "exam_report_paper_idx|exam_report|student_id,exam_id|U",
        "exam_report_revision_pkey|exam_report_revision|report_id,revision|U",
        "exam_report_request_idx|exam_report_revision|report_id,request_key|U"
    ];

    internal static readonly string[] Constraints =
    [
        "exam_report_pkey|p|id|-|-|-|V", "exam_report_exam_fk|f|student_id,exam_id|student_exam|student_id,id|c|V",
        "exam_report_revision_pkey|p|report_id,revision|-|-|-|V",
        "exam_report_revision_fk|f|report_id|exam_report|id|c|V"
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE exam_report (
            id uuid PRIMARY KEY,
            student_id text NOT NULL,
            exam_id uuid NOT NULL,
            latest_revision integer NOT NULL,
            published_revision integer,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL,
            CONSTRAINT exam_report_exam_fk FOREIGN KEY (student_id, exam_id)
                REFERENCES student_exam(student_id, id) ON DELETE CASCADE);
        CREATE UNIQUE INDEX exam_report_paper_idx ON exam_report(student_id, exam_id);
        CREATE TABLE exam_report_revision (
            report_id uuid NOT NULL,
            revision integer NOT NULL,
            body text NOT NULL,
            format_version integer NOT NULL,
            author text NOT NULL,
            reason text NOT NULL,
            created_at timestamptz NOT NULL,
            digest text NOT NULL,
            request_key uuid NOT NULL,
            subject integer NOT NULL,
            PRIMARY KEY (report_id, revision),
            CONSTRAINT exam_report_revision_fk FOREIGN KEY (report_id)
                REFERENCES exam_report(id) ON DELETE CASCADE);
        CREATE UNIQUE INDEX exam_report_request_idx ON exam_report_revision(report_id, request_key);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM exam_report) THEN
                RAISE EXCEPTION 'Retain populated exam reports during recovery';
            END IF;
        END $$;
        DROP TABLE exam_report_revision, exam_report;
        """);
}
