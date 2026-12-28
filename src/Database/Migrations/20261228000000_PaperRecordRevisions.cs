using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class PaperRecordRevisions : Migration
{
    internal const string MigrationId = "20261228000000_PaperRecordRevisions";

    internal static readonly string[] Columns =
    [
        "paper_record_revision|student_id|text|N",
        "paper_record_revision|exam_id|uuid|N",
        "paper_record_revision|revision|integer|N",
        "paper_record_revision|format_version|smallint|N",
        "paper_record_revision|request_key|uuid|N",
        "paper_record_revision|request_digest|text|N",
        "paper_record_revision|actor|text|N",
        "paper_record_revision|created_at|timestamp with time zone|N",
        "paper_record_revision|body|jsonb|N",
    ];

    internal static readonly string[] Indexes =
    [
        "paper_record_revision_pkey|paper_record_revision|student_id,exam_id,revision|U",
        "paper_record_revision_request_idx|paper_record_revision|student_id,exam_id,request_key|U",
    ];

    internal static readonly string[] Constraints =
    [
        "paper_record_revision_pkey|p|student_id,exam_id,revision|-|-|-|V",
        "paper_record_revision_exam_fk|f|student_id,exam_id|student_exam|student_id,id|c|V",
        "paper_record_revision_revision_check|c|revision|-|-|-|V",
        "paper_record_revision_format_check|c|format_version|-|-|-|V",
        "paper_record_revision_digest_check|c|request_digest|-|-|-|V",
        "paper_record_revision_actor_check|c|actor|-|-|-|V",
        "paper_record_revision_body_check|c|body|-|-|-|V",
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE paper_record_revision (
            student_id text NOT NULL,
            exam_id uuid NOT NULL,
            revision integer NOT NULL,
            format_version smallint NOT NULL,
            request_key uuid NOT NULL,
            request_digest text NOT NULL,
            actor text NOT NULL,
            created_at timestamptz NOT NULL,
            body jsonb NOT NULL,
            CONSTRAINT paper_record_revision_pkey PRIMARY KEY (student_id, exam_id, revision),
            CONSTRAINT paper_record_revision_exam_fk FOREIGN KEY (student_id, exam_id)
                REFERENCES student_exam(student_id, id) ON DELETE CASCADE,
            CONSTRAINT paper_record_revision_revision_check CHECK (revision >= 1),
            CONSTRAINT paper_record_revision_format_check CHECK (format_version >= 1),
            CONSTRAINT paper_record_revision_digest_check CHECK (request_digest ~ '^[a-f0-9]{64}$'),
            CONSTRAINT paper_record_revision_actor_check CHECK (length(actor) > 0),
            CONSTRAINT paper_record_revision_body_check CHECK (jsonb_typeof(body) = 'object'));
        CREATE UNIQUE INDEX paper_record_revision_request_idx
            ON paper_record_revision(student_id, exam_id, request_key);
        """);

    // Stored revisions are private learner material. A recovery never drops them implicitly.
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM paper_record_revision) THEN
                RAISE EXCEPTION 'Retain private paper revisions during recovery';
            END IF;
        END $$;
        DROP TABLE paper_record_revision;
        """);
}
