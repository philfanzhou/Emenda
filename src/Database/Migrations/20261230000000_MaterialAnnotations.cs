using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class MaterialAnnotations : Migration
{
    internal const string MigrationId = "20261230000000_MaterialAnnotations";
    internal static readonly string[] Columns =
    [
        "student_material_annotation|student_id|text|N",
        "student_material_annotation|caller|text|N",
        "student_material_annotation|source_kind|text|N",
        "student_material_annotation|source_id|uuid|N",
        "student_material_annotation|position|integer|N",
        "student_material_annotation|source_image_key|text|N",
        "student_material_annotation|source_hash|text|N",
        "student_material_annotation|document_json|jsonb|N",
        "student_material_annotation|edit_token|uuid|N",
        "student_material_annotation|updated_by|uuid|N",
        "student_material_annotation|updated_at|timestamp with time zone|N",
    ];
    internal static readonly string[] Indexes =
        ["student_material_annotation_pkey|student_material_annotation|student_id,caller,source_kind,source_id,position|U"];
    internal static readonly string[] Constraints =
        ["student_material_annotation_pkey|p|student_id,caller,source_kind,source_id,position|-|-|-|V"];

    internal const string Clear = """
        BEGIN
            DELETE FROM student_material_annotation
            WHERE source_kind=CASE WHEN TG_TABLE_NAME='mistake_item' THEN 'mistake' ELSE 'worksheet' END
                AND source_id=OLD.id AND student_id=OLD.student_id;
            RETURN OLD;
        END
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($"""
        CREATE TABLE student_material_annotation (
            student_id text NOT NULL, caller text NOT NULL, source_kind text NOT NULL,
            source_id uuid NOT NULL, position integer NOT NULL,
            source_image_key text NOT NULL, source_hash text NOT NULL,
            document_json jsonb NOT NULL, edit_token uuid NOT NULL,
            updated_by uuid NOT NULL, updated_at timestamptz NOT NULL,
            PRIMARY KEY (student_id, caller, source_kind, source_id, position));
        CREATE FUNCTION clear_material_overlay() RETURNS trigger LANGUAGE plpgsql AS $$
        {Clear}
        $$;
        CREATE TRIGGER clear_mistake_overlay AFTER DELETE ON mistake_item
            FOR EACH ROW EXECUTE FUNCTION clear_material_overlay();
        CREATE TRIGGER clear_worksheet_overlay AFTER DELETE ON student_worksheet
            FOR EACH ROW EXECUTE FUNCTION clear_material_overlay();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
            IF EXISTS (SELECT FROM student_material_annotation) THEN
                RAISE EXCEPTION 'Preserve material annotations before rollback';
            END IF;
        END $$;
        DROP TRIGGER clear_worksheet_overlay ON student_worksheet;
        DROP TRIGGER clear_mistake_overlay ON mistake_item;
        DROP FUNCTION clear_material_overlay();
        DROP TABLE student_material_annotation;
        """);
}
