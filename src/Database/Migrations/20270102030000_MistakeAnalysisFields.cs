using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class MistakeAnalysisFields : Migration
{
    internal const string MigrationId = "20270102030000_MistakeAnalysisFields";
    internal static readonly string[] Columns =
    [
        "mistake_item|review_verdict|jsonb|Y",
        "mistake_item|crop_verdict|jsonb|Y",
        "mistake_item|crop_recipe|jsonb|Y"
    ];

    private const string RefreshView = """
        DO $migration$
        DECLARE columns text;
        BEGIN
          SELECT string_agg(CASE WHEN attname=ANY(ARRAY['source_regions','content','source_detail'])
            THEN format('image_document(%I,false) AS %I',attname,attname) ELSE quote_ident(attname) END,',' ORDER BY attnum)
          INTO columns FROM pg_attribute WHERE attrelid='mistake_item'::regclass AND attnum>0 AND NOT attisdropped;
          EXECUTE 'CREATE OR REPLACE VIEW mistake_item_images AS SELECT '||columns||' FROM mistake_item';
        END $migration$;
        """;

    protected override void Up(MigrationBuilder builder) => builder.Sql("""
        ALTER TABLE mistake_item
            ADD COLUMN IF NOT EXISTS review_verdict jsonb,
            ADD COLUMN IF NOT EXISTS crop_verdict jsonb,
            ADD COLUMN IF NOT EXISTS crop_recipe jsonb;
        ALTER TABLE mistake_item
            ADD CONSTRAINT mistake_review_verdict_object CHECK (review_verdict IS NULL OR jsonb_typeof(review_verdict) = 'object'),
            ADD CONSTRAINT mistake_crop_verdict_object CHECK (crop_verdict IS NULL OR jsonb_typeof(crop_verdict) = 'object'),
            ADD CONSTRAINT mistake_crop_recipe_object CHECK (crop_recipe IS NULL OR jsonb_typeof(crop_recipe) = 'object');
        COMMENT ON COLUMN mistake_item.review_verdict IS 'Analysis verdict: verdict/expected/observed/reason/decision/decided_at/decided_by/source/note. NULL = not analyzed.';
        COMMENT ON COLUMN mistake_item.crop_verdict IS 'Crop quality verdict: ok/issues/note/needs_recrop/checked_by/checked_at. NULL = not checked.';
        COMMENT ON COLUMN mistake_item.crop_recipe IS 'Crop recipe: version/unit/parts[{order,label,imageId,rect,rot}]/source/created_at/note.';
        """ + Environment.NewLine + RefreshView);

    protected override void Down(MigrationBuilder builder) => builder.Sql("""
        DROP VIEW IF EXISTS mistake_item_images;
        ALTER TABLE mistake_item
            DROP CONSTRAINT IF EXISTS mistake_crop_recipe_object,
            DROP CONSTRAINT IF EXISTS mistake_crop_verdict_object,
            DROP CONSTRAINT IF EXISTS mistake_review_verdict_object;
        ALTER TABLE mistake_item
            DROP COLUMN IF EXISTS crop_recipe,
            DROP COLUMN IF EXISTS crop_verdict,
            DROP COLUMN IF EXISTS review_verdict;
        """ + Environment.NewLine + RefreshView);
}
