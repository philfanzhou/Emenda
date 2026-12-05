using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class SeparateCatalogQuestionId : Migration
{
    internal const string MigrationId = "20261205000000_SeparateCatalogQuestionId";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- For live jobs the extraction binding is authoritative, even when the catalog column differs.
        UPDATE public.mistake_item m
        SET source_detail = jsonb_set(m.source_detail, '{questionId}', to_jsonb(q.id)),
            question_id = CASE WHEN m.question_id = q.id::text THEN NULL ELSE m.question_id END
        FROM public.extraction_question q
        WHERE m.source_kind = 'extraction' AND q.item_id = m.id
          AND m.source_upload_id = 'extract:' || replace(q.job_id::text, '-', '')
          AND (m.question_id = q.id::text OR m.source_detail->>'questionId' IS DISTINCT FROM q.id::text);

        -- Also cover archived and orphaned items whose extraction binding survives only in source_detail.
        UPDATE public.mistake_item SET question_id = NULL
        WHERE source_kind = 'extraction' AND question_id = source_detail->>'questionId';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN RAISE EXCEPTION 'separate_catalog_question_id_irreversible'; END $$;
        """);
}
