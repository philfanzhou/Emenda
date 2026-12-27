using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ExamOperations : Migration
{
    internal const string MigrationId = "20261227030000_ExamOperations";
    internal static readonly string[] Columns =
    [
        "exam_operation|caller|text|N", "exam_operation|request_id|uuid|N",
        "exam_operation|student_id|text|N", "exam_operation|exam_id|uuid|N",
        "exam_operation|scope_hash|text|N", "exam_operation|base_version|text|Y",
        "exam_operation|digest|text|N", "exam_operation|length|integer|N",
        "exam_operation|expires_at|timestamp with time zone|N", "exam_operation|receipt|text|Y",
        "exam_operation_part|caller|text|N", "exam_operation_part|request_id|uuid|N",
        "exam_operation_part|part_no|integer|N", "exam_operation_part|content|bytea|N"
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE exam_operation (
            caller text NOT NULL, request_id uuid NOT NULL, student_id text NOT NULL, exam_id uuid NOT NULL,
            scope_hash text NOT NULL, base_version text, digest text NOT NULL, length integer NOT NULL,
            expires_at timestamptz NOT NULL, receipt text,
            PRIMARY KEY (caller, request_id),
            CONSTRAINT exam_operation_exam_fk FOREIGN KEY (student_id,exam_id)
                REFERENCES student_exam(student_id,id) ON DELETE CASCADE);
        CREATE INDEX exam_operation_expiry_idx ON exam_operation(expires_at);
        CREATE INDEX exam_operation_exam_idx ON exam_operation(student_id,exam_id);
        CREATE TABLE exam_operation_part (
            caller text NOT NULL, request_id uuid NOT NULL, part_no integer NOT NULL, content bytea NOT NULL,
            PRIMARY KEY (caller,request_id,part_no),
            CONSTRAINT exam_operation_part_fk FOREIGN KEY (caller,request_id)
                REFERENCES exam_operation(caller,request_id) ON DELETE CASCADE);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM exam_operation) THEN
                RAISE EXCEPTION 'Preserve pending operations and committed exam receipts';
            END IF;
        END $$;
        DROP TABLE exam_operation_part;
        DROP TABLE exam_operation;
        """);
}
