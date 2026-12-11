using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class FlatExamImages : Migration
{
    internal const string MigrationId = "20261211080000_FlatExamImages";
    public const string CleanupPrefix = "flat-exam-cleanup:";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        CREATE TEMP TABLE flat_exam_moves ON COMMIT DROP AS
        SELECT *,replace(target,'/pages/','/') AS destination FROM image_location
        WHERE target ~ '^emenda/exam-papers/[0-9a-f]{32}/[0-9a-f]{2}/[0-9a-f]{32}/pages/[0-9a-f]{32}\.(jpg|png)$';

        -- A completed v38 row reads from its nested target. An unfinished row still reads
        -- from its source, even when an interrupted PUT left a partial nested family.
        UPDATE image_location l SET
            handle=CASE WHEN m.handle=m.target THEN m.destination ELSE m.handle END,
            target=m.destination, source=CASE WHEN m.ready THEN m.target ELSE m.source END,
            ready=false, retire=NOT m.ready AND m.retire, next_attempt=clock_timestamp()
        FROM flat_exam_moves m WHERE l.handle=m.handle;

        -- Preserve both partial nested families and outstanding v38 source retirement.
        -- These queue-only rows are removed after cleanup; manifests never reference them.
        INSERT INTO image_location(handle,target,source,digest,ready,retire,next_attempt)
        SELECT '{{CleanupPrefix}}'||obsolete,min(destination),obsolete,NULL,true,true,clock_timestamp()
        FROM (
            SELECT target AS obsolete,destination FROM flat_exam_moves
            UNION ALL SELECT source,destination FROM flat_exam_moves
                WHERE ready AND retire AND next_attempt IS NOT NULL AND source IS NOT NULL
        ) pending GROUP BY obsolete;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'image_layout_irreversible'; END $$;");
}
