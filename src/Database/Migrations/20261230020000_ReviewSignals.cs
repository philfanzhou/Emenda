using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ReviewSignals : Migration
{
    internal const string MigrationId = "20261230020000_ReviewSignals";
    private static readonly string[] Tables = ["student_exam", "student_worksheet", "mistake_item", "review_task",
        "extraction_job", "extraction_proposal", "extraction_supplement", "extraction_object"];
    internal static IEnumerable<string> Triggers => Tables.Select(t => $"{t}|trg_review_signal|21|ruoyu_signal|False|False");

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
            ELSIF TG_TABLE_NAME='mistake_item' THEN
                IF NEW.review_status IN (1,2) AND jsonb_array_length(NEW.source_regions)>0 AND
                    (TG_OP='INSERT' OR NEW.source_regions IS DISTINCT FROM OLD.source_regions
                     OR (OLD.review_status=3 AND NEW.review_status=1)) THEN
                    tenant:=coalesce(NEW.source_caller,tenant);
                    category:='mistake'; course:=NEW.subject; material:=NEW.id;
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

    protected override void Up(MigrationBuilder builder)
    {
        builder.Sql($"CREATE FUNCTION ruoyu_signal() RETURNS trigger LANGUAGE plpgsql AS $signal${Body}$signal$;");
        foreach (var table in Tables)
            builder.Sql($"CREATE TRIGGER trg_review_signal AFTER INSERT OR UPDATE ON {table} FOR EACH ROW EXECUTE FUNCTION ruoyu_signal();");
    }

    protected override void Down(MigrationBuilder builder)
    {
        foreach (var table in Tables) builder.Sql($"DROP TRIGGER trg_review_signal ON {table};");
        builder.Sql("DROP FUNCTION ruoyu_signal();");
    }
}
