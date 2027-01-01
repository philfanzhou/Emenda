using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ArchiveReadiness : Migration
{
    internal const string MigrationId = "20270102020000_ArchiveReadiness";
    internal const string Body = """
        DECLARE
            pupil text; course int; category text; material uuid; tenant text := 'study-platform';
        BEGIN
            IF TG_TABLE_NAME='review_task' THEN
                PERFORM pg_notify('ruoyu_review',md5(NEW.student_id));
                RETURN NULL;
            END IF;
            IF TG_TABLE_NAME LIKE 'extraction_%' THEN
                PERFORM pg_notify('ruoyu_extraction','');
                IF TG_TABLE_NAME='extraction_job' THEN
                    PERFORM pg_notify('ruoyu_change',md5(NEW.student_id));
                    IF TG_OP='UPDATE' AND (NEW.version IS DISTINCT FROM OLD.version OR NEW.status='Archived') THEN
                        UPDATE extraction_object SET next_attempt=now()
                            WHERE job_id=NEW.id AND NOT legacy AND next_attempt='infinity';
                    END IF;
                END IF;
                RETURN NULL;
            END IF;
            pupil:=NEW.student_id;
            PERFORM pg_notify('ruoyu_change',md5(pupil));
            IF TG_TABLE_NAME='student_exam' THEN
                IF NEW.subject IS NOT NULL AND cardinality(NEW.pages)>0 AND
                    (TG_OP='INSERT' OR NEW.subject IS DISTINCT FROM OLD.subject OR NEW.pages IS DISTINCT FROM OLD.pages
                        OR (OLD.review_pending IS NOT NULL AND NEW.review_pending IS NULL)) THEN
                    category:='exam'; course:=NEW.subject; material:=NEW.id;
                END IF;
            ELSIF TG_TABLE_NAME='student_worksheet' THEN
                IF NEW.caller LIKE 'caller:%' AND cardinality(NEW.pages)>0 AND
                    (TG_OP='INSERT' OR NEW.pages IS DISTINCT FROM OLD.pages
                        OR (OLD.review_pending IS NOT NULL AND NEW.review_pending IS NULL)) THEN
                    tenant:=substring(NEW.caller from 8); category:='worksheet'; course:=0; material:=NEW.id;
                END IF;
            END IF;
            IF material IS NOT NULL THEN
                IF TG_OP='UPDATE' AND OLD.pages IS DISTINCT FROM NEW.pages THEN
                    UPDATE review_task SET state='superseded',lease=NULL WHERE owner=tenant AND student_id=pupil
                        AND kind=category AND source_id=material AND payload->>'category'='initial'
                        AND state IN ('pending','processing','retrying','waiting_evidence');
                END IF;
                IF EXISTS (SELECT FROM worksheet_page WHERE student_id=pupil AND id=ANY(NEW.pages)
                    AND pending_image IS NOT NULL) THEN
                    IF category='exam' THEN
                        UPDATE student_exam SET review_pending=now() WHERE student_id=pupil AND id=material;
                    ELSE
                        UPDATE student_worksheet SET review_pending=now() WHERE student_id=pupil
                            AND id=material AND caller=NEW.caller;
                    END IF;
                    RETURN NULL;
                END IF;
                -- A replacement can remove the last pending page before its publisher runs.
                IF NEW.review_pending IS NOT NULL THEN
                    IF category='exam' THEN
                        UPDATE student_exam SET review_pending=NULL WHERE student_id=pupil AND id=material;
                    ELSE
                        UPDATE student_worksheet SET review_pending=NULL WHERE student_id=pupil
                            AND id=material AND caller=NEW.caller;
                    END IF;
                    RETURN NULL;
                END IF;
                INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                SELECT gen_random_uuid(),tenant,pupil,course,category,material,'queued','pending',now(),0,
                    jsonb_build_object('category','initial'),coalesce(OLD.review_pending,now())
                WHERE NOT EXISTS (SELECT FROM review_task WHERE owner=tenant AND student_id=pupil
                    AND kind=category AND source_id=material AND subject=course AND payload->>'category'='initial'
                    AND state IN ('pending','processing','retrying'));
            END IF;
            RETURN NULL;
        END;
        """;

    private static void Install(MigrationBuilder builder, string body) =>
        builder.Sql($"CREATE OR REPLACE FUNCTION ruoyu_signal() RETURNS trigger LANGUAGE plpgsql AS $signal${body}$signal$;");

    protected override void Up(MigrationBuilder builder)
    {
        builder.Sql("""
            ALTER TABLE worksheet_page ADD COLUMN pending_image uuid, ADD COLUMN upload_digest text;
            CREATE INDEX worksheet_pending ON worksheet_page(pending_image);
            ALTER TABLE student_exam ADD COLUMN review_pending timestamptz;
            ALTER TABLE student_worksheet ADD COLUMN review_pending timestamptz;
            """);
        Install(builder,Body);
    }

    protected override void Down(MigrationBuilder builder)
    {
        Install(builder,MaterialOnlySignals.Body);
        builder.Sql("""
            DO $$ BEGIN
                IF EXISTS(SELECT FROM worksheet_page WHERE pending_image IS NOT NULL) THEN
                    RAISE EXCEPTION 'Drain pending pages before rollback';
                END IF;
            END $$;
            ALTER TABLE student_exam DROP COLUMN review_pending;
            ALTER TABLE student_worksheet DROP COLUMN review_pending;
            ALTER TABLE worksheet_page DROP COLUMN pending_image, DROP COLUMN upload_digest;
            """);
    }
}
