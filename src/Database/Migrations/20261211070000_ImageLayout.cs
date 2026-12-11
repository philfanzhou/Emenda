using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ImageLayoutMigration : Migration
{
    internal const string MigrationId = "20261211070000_ImageLayout";
    internal static readonly string[] Columns =
    [
        "image_location|handle|text|N", "image_location|target|text|N", "image_location|source|text|Y",
        "image_location|digest|text|Y", "image_location|ready|boolean|N", "image_location|retire|boolean|N",
        "image_location|next_attempt|timestamp with time zone|Y",
        "managed_legacy_image|student_key|text|Y", "managed_legacy_image|layout_state|text|Y"
    ];

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE image_location (
            handle text PRIMARY KEY, target text NOT NULL, source text, digest text,
            ready boolean NOT NULL, retire boolean NOT NULL, next_attempt timestamptz);
        CREATE INDEX image_location_due ON image_location(next_attempt);
        CREATE INDEX image_location_source ON image_location(source);
        CREATE INDEX image_location_target ON image_location(target);

        -- Matches .NET Guid(byte[16]).ToString("N") used for historical student namespaces.
        CREATE FUNCTION pg_temp.layout_id(value text) RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
            SELECT substr(h,7,2)||substr(h,5,2)||substr(h,3,2)||substr(h,1,2)||
                   substr(h,11,2)||substr(h,9,2)||substr(h,15,2)||substr(h,13,2)||substr(h,17,16)
            FROM (SELECT encode(sha256(convert_to(value,'UTF8')),'hex') h) d
        $$;
        ALTER TABLE managed_legacy_image ADD COLUMN student_key text, ADD COLUMN layout_state text;
        UPDATE managed_legacy_image l SET student_key=pg_temp.layout_id(owners.student),
            next_attempt=clock_timestamp()
        FROM (SELECT r->>'sourceImagePath' handle,min(m.student_id) student
            FROM mistake_item m, jsonb_array_elements(m.source_regions) r
            WHERE r->>'sourceImagePath' LIKE 'emenda-image:%' GROUP BY 1) owners
        WHERE l.path=owners.handle;
        CREATE TEMP TABLE layout_pages ON COMMIT DROP AS
        SELECT p.*, pg_temp.layout_id(p.student_id) owner_key,
               'mistakes/worksheets/'||pg_temp.layout_id(p.student_id)||'/'||p.sha256||
               CASE WHEN p.content_type='image/png' THEN '.png' ELSE '.jpg' END old_key
        FROM worksheet_page p;
        CREATE INDEX ON layout_pages(student_id,id);
        CREATE INDEX ON layout_pages(old_key);
        CREATE TEMP TABLE layout_exams ON COMMIT DROP AS
        SELECT DISTINCT e.id exam_id, p.old_key, p.sha256, 'emenda/exam-papers/'||p.owner_key||'/'||
            left(replace(e.id::text,'-',''),2)||'/'||replace(e.id::text,'-','')||'/pages/'||
            replace(p.id::text,'-','')||CASE WHEN p.content_type='image/png' THEN '.png' ELSE '.jpg' END target
        FROM student_exam e CROSS JOIN LATERAL unnest(e.pages) r(id)
        JOIN layout_pages p ON p.id=r.id AND p.student_id=e.student_id;
        CREATE INDEX ON layout_exams(old_key,exam_id);
        INSERT INTO image_location
          SELECT DISTINCT target,target,old_key,sha256,false,true,now() FROM layout_exams;
        -- A receipt can predate any exam. Preserve it for resumable uploads and existing job manifests.
        INSERT INTO image_location
          SELECT old_key,coalesce((SELECT min(e.target) FROM layout_exams e WHERE e.old_key=p.old_key),
                    replace(old_key,'mistakes/worksheets/','emenda/pending-pages/')),
                 old_key,sha256,false,true,now() FROM layout_pages p;

        -- Rebind old page-based job inputs without changing source IDs, order or admission hashes.
        CREATE TEMP TABLE layout_job_pages ON COMMIT DROP AS
        SELECT j.id job,s->>'id' source_id,p.old_key,p.sha256,
            coalesce((SELECT min(x.target) FROM layout_exams x JOIN student_exam e ON e.id=x.exam_id
                      AND e.student_id=j.student_id WHERE x.old_key=p.old_key AND e.analysis_job=j.id),
                     'mistakes/extractions/'||replace(j.id::text,'-','')||'/originals/'||
                     replace(s->>'id','-','')||CASE WHEN p.content_type='image/png' THEN '.png' ELSE '.jpg' END) handle
        FROM extraction_job j CROSS JOIN LATERAL jsonb_array_elements(j.sources_json) s
        JOIN layout_pages p ON p.student_id=j.student_id AND p.old_key=s->>'path';
        CREATE INDEX ON layout_job_pages(job,source_id);
        INSERT INTO image_location
            SELECT handle,replace(handle,'mistakes/extractions/','emenda/analysis-jobs/'),old_key,sha256,false,true,now()
            FROM layout_job_pages WHERE handle LIKE 'mistakes/extractions/%' ON CONFLICT(handle) DO NOTHING;
        UPDATE image_location l SET target=jobs.target FROM
            (SELECT old_key,min(replace(handle,'mistakes/extractions/','emenda/analysis-jobs/')) target
             FROM layout_job_pages WHERE handle LIKE 'mistakes/extractions/%' GROUP BY old_key) jobs
            WHERE l.handle=jobs.old_key AND l.target LIKE 'emenda/pending-pages/%';
        INSERT INTO extraction_object(path,job_id,pending,legacy,attempts,next_attempt)
            SELECT handle,job,false,false,0,now() FROM layout_job_pages WHERE handle LIKE 'mistakes/extractions/%'
            ON CONFLICT(path) DO NOTHING;
        UPDATE extraction_job j SET sources_json=(
            SELECT jsonb_agg(CASE WHEN p.handle IS NULL THEN src ELSE jsonb_set(src,'{path}',to_jsonb(p.handle)) END ORDER BY ord)
            FROM jsonb_array_elements(j.sources_json) WITH ORDINALITY s(src,ord)
            LEFT JOIN layout_job_pages p ON p.job=j.id AND p.source_id=src->>'id')
            WHERE EXISTS(SELECT 1 FROM layout_job_pages p WHERE p.job=j.id);

        WITH refs AS (
            SELECT o.path, j.student_id FROM extraction_object o LEFT JOIN extraction_job j ON j.id=o.job_id
            UNION ALL SELECT s->>'path', j.student_id FROM extraction_job j, jsonb_array_elements(j.sources_json) s
            UNION ALL SELECT s->>'path', j.student_id FROM extraction_supplement x JOIN extraction_job j ON j.id=x.job_id,
                jsonb_array_elements(x.sources_json) s
            UNION ALL SELECT r->>'sourceImagePath',m.student_id FROM mistake_item m, jsonb_array_elements(m.source_regions) r
            UNION ALL SELECT f->>'path',m.student_id FROM mistake_item m,
                jsonb_array_elements(CASE WHEN jsonb_typeof(m.source_detail->'retainedFiles')='array' THEN m.source_detail->'retainedFiles' ELSE '[]' END) f
            UNION ALL SELECT f->>'path', j.student_id FROM extraction_revision r JOIN extraction_job j ON j.id=r.job_id,
                jsonb_path_query(r.snapshot_json, 'strict $.** ? (@.type() == "object" && exists(@.path))') f
                WHERE j.version=r.version
            UNION ALL SELECT f->>'path', j.student_id FROM extraction_revision r JOIN extraction_job j ON j.id=r.job_id,
                jsonb_path_query(r.withdrawal_json, 'strict $.** ? (@.type() == "object" && exists(@.path))') f
        ), objects AS (
            SELECT path,min(student_id) student FROM refs WHERE path LIKE 'mistakes/%'
              AND path NOT LIKE 'mistakes/worksheets/%' AND path NOT ILIKE 'mistakes/conversation/%'
              AND path !~ '_(thumbnail|small|medium)\.jpg$' GROUP BY path
        ), plan AS (
            SELECT path,
                CASE WHEN path ~ '^mistakes/extractions/[0-9a-f]{32}/versions/' AND student IS NOT NULL
                     THEN 'emenda/mistake-images/'||pg_temp.layout_id(student)||'/'||pg_temp.layout_id(path)||'/original.png'
                     WHEN path ~ '^mistakes/extractions/[0-9a-f]{32}/(originals|analysis[^/]*|versions)/'
                     THEN replace(path,'mistakes/extractions/','emenda/analysis-jobs/')
                     WHEN path ~ '^mistakes/extractions/[0-9a-f]{32}/supplements/'
                     THEN replace(replace(path,'mistakes/extractions/','emenda/analysis-jobs/'),'/originals/','/')
                     WHEN path NOT LIKE 'mistakes/extractions/%' AND student IS NOT NULL
                     THEN 'emenda/mistake-images/'||pg_temp.layout_id(student)||'/'||pg_temp.layout_id(path)||'/original.'||
                       CASE WHEN lower(path) LIKE '%.png' THEN 'png' WHEN lower(path) LIKE '%.webp' THEN 'webp' ELSE 'jpg' END
                END target
            FROM objects
        )
        INSERT INTO image_location
          SELECT path,target,path, CASE WHEN path LIKE 'mistakes/extractions/%/versions/%' THEN substring(path from '-([0-9a-f]{16}|[0-9a-f]{64})\.png$') END,false,
                 path LIKE 'mistakes/extractions/%',now() FROM plan WHERE target IS NOT NULL
          ON CONFLICT(handle) DO NOTHING;
        WITH metadata AS (
            SELECT s AS obj FROM extraction_job j, jsonb_array_elements(j.sources_json) s
            UNION ALL SELECT s FROM extraction_supplement x, jsonb_array_elements(x.sources_json) s
            UNION ALL SELECT f FROM mistake_item m,
                jsonb_array_elements(CASE WHEN jsonb_typeof(m.source_detail->'retainedFiles')='array'
                    THEN m.source_detail->'retainedFiles' ELSE '[]' END) f
        )
        UPDATE image_location l SET digest=obj->>'sha256' FROM metadata
        WHERE l.handle=obj->>'path' AND obj->>'sha256' ~ '^[0-9a-f]{64}$';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'image_layout_irreversible'; END $$;");
}
