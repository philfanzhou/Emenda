using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database.Migrations;

[DbContext(typeof(MistakeDbContext)), Migration(ManagedLegacyImageSchema.Migration)]
public sealed class ManagedLegacyImages : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(ManagedLegacyImageSchema.Up);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE managed_legacy_image IN ACCESS EXCLUSIVE MODE;
        DO $$ BEGIN
            IF EXISTS (SELECT FROM managed_legacy_image) THEN RAISE EXCEPTION 'managed images still exist'; END IF;
        END $$;
        DROP TRIGGER trg_managed_legacy_image ON mistake_item;
        DROP FUNCTION guard_managed_legacy_image();
        DROP TABLE managed_legacy_image;
        """);
}
