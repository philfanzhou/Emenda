using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamPublications : Migration
{
    internal const string MigrationId = "20261227010000_ExamPublications";

    internal static readonly string[] Columns =
    [
        "exam_publication|report_id|uuid|N", "exam_publication|revision|integer|N",
        "exam_publication|previous_revision|integer|Y", "exam_publication|fingerprint|text|N",
        "exam_publication|snapshot_json|text|N", "exam_publication|published_at|timestamp with time zone|N",
        "exam_publication|request_key|uuid|N", "exam_publication|actor|text|N",
        "exam_publication|caller|text|N"
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE exam_publication (
            report_id uuid NOT NULL,
            revision integer NOT NULL,
            previous_revision integer,
            fingerprint text NOT NULL,
            snapshot_json text NOT NULL,
            published_at timestamptz NOT NULL,
            request_key uuid NOT NULL,
            actor text NOT NULL,
            caller text NOT NULL,
            PRIMARY KEY (report_id, revision),
            CONSTRAINT exam_publication_revision_fk FOREIGN KEY (report_id,revision)
                REFERENCES exam_report_revision(report_id,revision) ON DELETE CASCADE);
        CREATE UNIQUE INDEX exam_publication_request_idx ON exam_publication(report_id,request_key);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM exam_publication) THEN
                RAISE EXCEPTION 'Retain published exam reports during recovery';
            END IF;
        END $$;
        DROP TABLE exam_publication;
        """);
}
