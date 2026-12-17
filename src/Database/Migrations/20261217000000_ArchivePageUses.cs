using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ArchivePageUses : Migration
{
    internal const string MigrationId = "20261217000000_ArchivePageUses";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE archive_page_use (
            student_id text NOT NULL,
            page_id uuid NOT NULL,
            scope text NOT NULL,
            archive_id uuid NOT NULL,
            position smallint NOT NULL,
            PRIMARY KEY (student_id, page_id, scope));
        CREATE TABLE archive_page_cursor (
            kind text PRIMARY KEY,
            student_id text NOT NULL,
            caller text NOT NULL,
            id uuid NOT NULL);
        INSERT INTO archive_page_cursor VALUES
            ('worksheet', '', '', '00000000-0000-0000-0000-000000000000'),
            ('exam', '', '', '00000000-0000-0000-0000-000000000000');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE archive_page_cursor, archive_page_use;");
}
