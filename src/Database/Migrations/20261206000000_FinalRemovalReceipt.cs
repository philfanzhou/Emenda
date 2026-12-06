using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class FinalRemovalReceipt : Migration
{
    internal const string MigrationId = "20261206000000_FinalRemovalReceipt";

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE public.extraction_deletion ADD COLUMN final_removal jsonb");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE public.extraction_deletion DROP COLUMN final_removal");
}
