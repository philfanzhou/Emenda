using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class MaterialOnlySignals : Migration
{
    internal const string MigrationId = "20261231010000_MaterialOnlySignals";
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
                    (TG_OP='INSERT' OR NEW.subject IS DISTINCT FROM OLD.subject OR NEW.pages IS DISTINCT FROM OLD.pages) THEN
                    category:='exam'; course:=NEW.subject; material:=NEW.id;
                END IF;
            ELSIF TG_TABLE_NAME='student_worksheet' THEN
                IF NEW.caller LIKE 'caller:%' AND cardinality(NEW.pages)>0 AND
                    (TG_OP='INSERT' OR NEW.pages IS DISTINCT FROM OLD.pages) THEN
                    tenant:=substring(NEW.caller from 8); category:='worksheet'; course:=0; material:=NEW.id;
                END IF;
            END IF;
            IF material IS NOT NULL THEN
                INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                SELECT gen_random_uuid(),tenant,pupil,course,category,material,'queued','pending',now(),0,
                    jsonb_build_object('category','initial'),now()
                WHERE NOT EXISTS (SELECT FROM review_task WHERE owner=tenant AND student_id=pupil
                    AND kind=category AND source_id=material AND subject=course AND payload->>'category'='initial'
                    AND state IN ('pending','processing','retrying'));
            END IF;
            RETURN NULL;
        END;
        """;

    private static void Install(MigrationBuilder builder, string body) =>
        builder.Sql($"CREATE OR REPLACE FUNCTION ruoyu_signal() RETURNS trigger LANGUAGE plpgsql AS $signal${body}$signal$;");

    protected override void Up(MigrationBuilder builder) => Install(builder, Body);
    protected override void Down(MigrationBuilder builder) => Install(builder, ReviewSignals.Body);
}
