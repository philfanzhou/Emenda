using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ImageOrientation : Migration
{
    internal const string MigrationId = "20270102010000_ImageOrientation";
    internal static readonly string[] Columns =
    [
        "image|orientation_status|text|Y",
        "image|orientation_started|timestamp with time zone|Y",
        "image|orientation_attempt|uuid|Y",
        "image|orientation_operation|uuid|Y",
        "image|processing_until|timestamp with time zone|Y",
        "image|next_retry_at|timestamp with time zone|Y",
        "image|retry_count|integer|N",
        "image|last_error|text|Y",
        "image|last_failure_at|timestamp with time zone|Y",
        "image|orientation_result|jsonb|Y",
        "image|requested_degrees|smallint|Y",
        "image_file|retired_at|timestamp with time zone|Y"
    ];
    protected override void Up(MigrationBuilder builder) => builder.Sql("""
        -- A single upgrade may also have populated image in the previous migration.
        SET CONSTRAINTS current_image_file IMMEDIATE;
        ALTER TABLE image
            ADD COLUMN IF NOT EXISTS orientation_status text,
            ADD COLUMN IF NOT EXISTS orientation_started timestamptz,
            ADD COLUMN IF NOT EXISTS orientation_attempt uuid,
            ADD COLUMN IF NOT EXISTS orientation_operation uuid,
            ADD COLUMN IF NOT EXISTS processing_until timestamptz,
            ADD COLUMN IF NOT EXISTS next_retry_at timestamptz,
            ADD COLUMN IF NOT EXISTS retry_count integer NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS last_error text,
            ADD COLUMN IF NOT EXISTS last_failure_at timestamptz,
            ADD COLUMN IF NOT EXISTS orientation_result jsonb,
            ADD COLUMN IF NOT EXISTS requested_degrees smallint;
        ALTER TABLE image_file ADD COLUMN retired_at timestamptz;
        SET CONSTRAINTS current_image_file DEFERRED;
        CREATE INDEX image_orientation_due ON image(orientation_status,next_retry_at);
        CREATE INDEX image_orientation_retired ON image_file(retired_at);
        """);
    protected override void Down(MigrationBuilder builder) => builder.Sql("""
        DROP INDEX image_orientation_retired;
        ALTER TABLE image_file DROP COLUMN retired_at;
        DROP INDEX IF EXISTS image_orientation_due;
        ALTER TABLE image DROP COLUMN orientation_status, DROP COLUMN orientation_started,
            DROP COLUMN orientation_attempt, DROP COLUMN orientation_operation, DROP COLUMN processing_until,
            DROP COLUMN next_retry_at, DROP COLUMN retry_count, DROP COLUMN last_error, DROP COLUMN last_failure_at,
            DROP COLUMN orientation_result, DROP COLUMN requested_degrees;
        """);
}
