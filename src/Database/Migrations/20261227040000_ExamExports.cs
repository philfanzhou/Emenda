using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamExports : Migration
{
    internal const string MigrationId = "20261227040000_ExamExports";
    internal static readonly string[] Columns =
    [
        "exam_export|id|uuid|N",
        "exam_export|student_id|text|N",
        "exam_export|exam_id|uuid|N",
        "exam_export|owner_key|text|N",
        "exam_export|request_key|uuid|N",
        "exam_export|input|text|N",
        "exam_export|fingerprint|text|N",
        "exam_export|state|text|N",
        "exam_export|progress|integer|N",
        "exam_export|total|integer|N",
        "exam_export|expires_at|timestamp with time zone|N",
        "exam_export|started_at|timestamp with time zone|Y",
        "exam_export|failure|text|Y",
        "exam_export|artifact|bytea|Y",
        "exam_export|digest|text|Y",
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE exam_export (
            id uuid NOT NULL,
            student_id text NOT NULL,
            exam_id uuid NOT NULL,
            owner_key text NOT NULL,
            request_key uuid NOT NULL,
            input text NOT NULL,
            fingerprint text NOT NULL,
            state text NOT NULL,
            progress integer NOT NULL,
            total integer NOT NULL,
            expires_at timestamptz NOT NULL,
            started_at timestamptz,
            failure text,
            artifact bytea,
            digest text,
            PRIMARY KEY (id),
            CONSTRAINT exam_export_exam_fk FOREIGN KEY (student_id,exam_id)
                REFERENCES student_exam(student_id,id) ON DELETE CASCADE);
        CREATE UNIQUE INDEX exam_export_request_idx ON exam_export(owner_key,request_key);
        CREATE INDEX exam_export_exam_idx ON exam_export(student_id,exam_id);
        CREATE INDEX exam_export_expiry_idx ON exam_export(expires_at);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM exam_export) THEN
                RAISE EXCEPTION 'Preserve active export receipts';
            END IF;
        END $$;
        DROP TABLE exam_export;
        """);
}
