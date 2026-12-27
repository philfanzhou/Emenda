using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ImageReconciliation : Migration
{
    internal const string MigrationId = "20261227020000_ImageReconciliation";

    internal static readonly string[] Columns =
    [
        "image_reconciliation|id|uuid|N", "image_reconciliation|scope|text|N",
        "image_reconciliation|path|text|N", "image_reconciliation|job_id|uuid|N",
        "image_reconciliation|etag|text|N", "image_reconciliation|length|bigint|N",
        "image_reconciliation|modified|timestamp with time zone|N",
        "image_reconciliation|first_seen|timestamp with time zone|N",
        "image_reconciliation|last_seen|timestamp with time zone|N",
        "image_reconciliation|status|text|N", "image_reconciliation|backup|bytea|Y",
        "image_reconciliation|content_type|text|Y", "image_reconciliation|sha256|text|Y",
        "image_reconciliation|removed_at|timestamp with time zone|Y"
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE image_reconciliation (
            id uuid PRIMARY KEY, scope text NOT NULL, path text NOT NULL, job_id uuid NOT NULL,
            etag text NOT NULL, length bigint NOT NULL, modified timestamptz NOT NULL,
            first_seen timestamptz NOT NULL, last_seen timestamptz NOT NULL, status text NOT NULL,
            backup bytea, content_type text, sha256 text, removed_at timestamptz);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM image_reconciliation WHERE backup IS NOT NULL) THEN
                RAISE EXCEPTION 'Preserve image recovery data before downgrade';
            END IF;
        END $$;
        DROP TABLE image_reconciliation;
        """);
}
