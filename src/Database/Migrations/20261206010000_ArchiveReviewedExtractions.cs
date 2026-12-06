using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ArchiveReviewedExtractions : Migration
{
    internal const string MigrationId = "20261206010000_ArchiveReviewedExtractions";
    internal static readonly string RevisionGuard = ExtractionDeletionSchema.RevisionGuard.Replace(
        "AND NEW.created_at = OLD.created_at", "AND NEW.withdrawal_json IS NOT DISTINCT FROM OLD.withdrawal_json AND NEW.created_at = OLD.created_at");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($"""
        ALTER TABLE public.extraction_job ADD COLUMN archived_at timestamptz, ADD COLUMN archive_request_key uuid;
        ALTER TABLE public.extraction_revision ADD COLUMN withdrawal_json jsonb;
        CREATE OR REPLACE FUNCTION public.guard_extraction_revision() RETURNS trigger LANGUAGE plpgsql AS $guard$ {RevisionGuard} $guard$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($"""
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM public.extraction_job WHERE archived_at IS NOT NULL)
                OR EXISTS (SELECT 1 FROM public.extraction_revision WHERE withdrawal_json IS NOT NULL)
                THEN RAISE EXCEPTION 'extraction_archive_in_use'; END IF;
        END $$;
        CREATE OR REPLACE FUNCTION public.guard_extraction_revision() RETURNS trigger LANGUAGE plpgsql AS $guard$ {ExtractionDeletionSchema.RevisionGuard} $guard$;
        ALTER TABLE public.extraction_revision DROP COLUMN withdrawal_json;
        ALTER TABLE public.extraction_job DROP COLUMN archived_at, DROP COLUMN archive_request_key;
        """);
}
