namespace Emenda.Database;

// Storage adapters resolve UUID references for existing readers and object-level cleanup locks.
// No bucket key is needed to address an image in a task, a revision or a retained mistake.
internal static class ImageReferences
{
    internal static readonly Dictionary<string, string[]> Documents = new()
    {
        ["extraction_job"] = ["sources_json"],
        ["extraction_supplement"] = ["sources_json"],
        ["extraction_revision"] = ["snapshot_json", "withdrawal_json"],
        ["mistake_item"] = ["source_regions", "content", "source_detail"]
    };

    internal const string Register = """
        DECLARE iid uuid; fid uuid; dest text;
        BEGIN
          SELECT image_id INTO iid FROM image WHERE handle=address;
          IF FOUND THEN RETURN iid; END IF;
          SELECT target INTO dest FROM image_location WHERE handle=address;
          IF dest IS NULL THEN
            dest := CASE
              WHEN starts_with(address,'mistakes/worksheets/') THEN replace(address,'mistakes/worksheets/','emenda/pending-pages/')
              WHEN starts_with(address,'mistakes/extractions/') AND position('/versions/' in address)=0 THEN
                CASE WHEN position('/supplements/' in address)>0
                  THEN replace(replace(address,'mistakes/extractions/','emenda/analysis-jobs/'),'/originals/','/')
                  ELSE replace(address,'mistakes/extractions/','emenda/analysis-jobs/') END
              ELSE address END;
          END IF;
          fid := gen_random_uuid();
          INSERT INTO image(image_id,handle,current_file_id) VALUES(gen_random_uuid(),address,fid)
            ON CONFLICT (handle) DO NOTHING RETURNING image_id INTO iid;
          IF FOUND THEN
            INSERT INTO image_file(file_id,image_id,object_key) VALUES(fid,iid,dest);
          ELSE
            SELECT image_id INTO STRICT iid FROM image WHERE handle=address;
          END IF;
          RETURN iid;
        END
        """;

    // Leave user text and unrecognized non-storage fields untouched.
    private const string StudiaReceipt = """
                  address := '{"provider":"Studia","jobId":'||(v->'jobId')::text||
                    ',"studentId":'||(v->'studentId')::text||',"role":'||(v->'role')::text||
                    ',"imageId":'||(v->'imageId')::text||'}';
        """;

    internal static readonly string Translate = Translator(false);

    private static string Translator(bool downgrade) => """
        DECLARE part record; v jsonb; result jsonb; address text; pieces text[];
        BEGIN
          IF input IS NULL THEN RETURN NULL; END IF;
          IF jsonb_typeof(input)='array' THEN
            SELECT coalesce(jsonb_agg(image_document(e,encode_ids) ORDER BY ord),'[]') INTO result
              FROM jsonb_array_elements(input) WITH ORDINALITY a(e,ord);
            RETURN result;
          END IF;
          IF jsonb_typeof(input)<>'object' THEN RETURN input; END IF;
          result := input;
          FOR part IN SELECT key,value FROM jsonb_each(input) LOOP
            v := part.value;
            IF part.key IN ('path','sourceImagePath','previousPath') THEN
              IF encode_ids AND jsonb_typeof(v)='string' THEN
                address := input->>part.key;
                IF starts_with(address,'{"provider":"Studia",') THEN
                  v := address::jsonb;
                ELSIF starts_with(address,'student-originals/') THEN
                  pieces := string_to_array(address,'/');
                  IF array_length(pieces,1)<>5 OR pieces[4] NOT IN ('originals','supplements') THEN
                    RAISE EXCEPTION 'invalid_student_reference';
                  END IF;
                  v := jsonb_build_object('provider','Studia','imageId',pieces[5]::uuid,
                    'studentId',pieces[3],'jobId',pieces[2]::uuid,'role',pieces[4]);
                ELSIF address LIKE 'mistakes/%' OR address LIKE 'emenda/%' OR starts_with(address,'emenda-image:') THEN
                  v := jsonb_build_object('provider','Emenda','imageId',register_image(address));
                ELSE CONTINUE;
                END IF;
              ELSIF NOT encode_ids AND jsonb_typeof(v)='object' AND v ? 'provider' THEN
                IF v->>'provider'='Emenda' THEN
                  SELECT handle INTO STRICT address FROM image WHERE image_id=(v->>'imageId')::uuid;
                ELSIF v->>'provider'='Studia' THEN
                  /* STUDIA_RECEIPT */
                ELSE RAISE EXCEPTION 'unknown_image_provider';
                END IF;
                IF address IS NULL THEN RAISE EXCEPTION 'incomplete_image_reference'; END IF;
                v := to_jsonb(address);
              ELSE CONTINUE;
              END IF;
            ELSIF jsonb_typeof(v) IN ('object','array') THEN
              v := image_document(v,encode_ids);
            ELSE CONTINUE;
            END IF;
            result := jsonb_set(result,ARRAY[part.key],v);
          END LOOP;
          RETURN result;
        END
        """.Replace("/* STUDIA_RECEIPT */", downgrade ? "address := legacy_studia_ref(v);" : StudiaReceipt);

    internal const string Bind = """
        BEGIN
          CASE TG_TABLE_NAME
            WHEN 'mistake_item' THEN
              NEW.source_regions := image_document(NEW.source_regions,true);
              NEW.content := image_document(NEW.content,true);
              NEW.source_detail := image_document(NEW.source_detail,true);
            WHEN 'extraction_revision' THEN
              NEW.snapshot_json := image_document(NEW.snapshot_json,true);
              NEW.withdrawal_json := image_document(NEW.withdrawal_json,true);
            ELSE NEW.sources_json := image_document(NEW.sources_json,true);
          END CASE;
          RETURN NEW;
        END
        """;

    internal static readonly string ItemGuard = PracticeRemovalSchema.ItemGuard.Replace(
        "jsonb_array_elements(NEW.source_regions)", "jsonb_array_elements(image_document(NEW.source_regions,false))");

    internal static readonly string LegacyGuard = ManagedLegacyImageSchema.Guard
        .Replace("previous := OLD.source_regions", "previous := image_document(OLD.source_regions,false)")
        .Replace("following := NEW.source_regions", "following := image_document(NEW.source_regions,false)");

    internal static string Install => $"""
        CREATE FUNCTION register_image(address text) RETURNS uuid LANGUAGE plpgsql AS $f$ {Register} $f$;
        CREATE FUNCTION image_document(input jsonb, encode_ids boolean) RETURNS jsonb LANGUAGE plpgsql AS $f$ {Translate} $f$;
        UPDATE extraction_object SET path=image_document(
            image_document(jsonb_build_object('path',path),true),false)->>'path'
            WHERE starts_with(path,'student-originals/');
        CREATE FUNCTION bind_images() RETURNS trigger LANGUAGE plpgsql AS $f$ {Bind} $f$;
        CREATE OR REPLACE FUNCTION guard_extraction_object_reference() RETURNS trigger LANGUAGE plpgsql AS $f$ {ItemGuard} $f$;
        CREATE OR REPLACE FUNCTION guard_managed_legacy_image() RETURNS trigger LANGUAGE plpgsql AS $f$ {LegacyGuard} $f$;
        """ + string.Join("\n", Documents.Select(d => $"""
        DO $migration$
        DECLARE columns text;
        BEGIN
          SELECT string_agg(CASE WHEN attname=ANY(ARRAY['{string.Join("','",d.Value)}'])
            THEN format('image_document(%I,false) AS %I',attname,attname) ELSE quote_ident(attname) END,',' ORDER BY attnum)
          INTO columns FROM pg_attribute WHERE attrelid='{d.Key}'::regclass AND attnum>0 AND NOT attisdropped;
          EXECUTE 'CREATE VIEW {d.Key}_images AS SELECT '||columns||' FROM {d.Key}';
        END $migration$;
        ALTER TABLE {d.Key} DISABLE TRIGGER USER;
        UPDATE {d.Key} SET {string.Join(",", d.Value.Select(c => $"{c}=image_document({c},true)"))};
        ALTER TABLE {d.Key} ENABLE TRIGGER USER;
        CREATE TRIGGER zz_bind_images BEFORE INSERT OR UPDATE ON {d.Key} FOR EACH ROW EXECUTE FUNCTION bind_images();
        """));

    // Reconstruct the previous reader's reference only during a downgrade.
    internal static string Uninstall => """
        CREATE FUNCTION legacy_studia_ref(v jsonb) RETURNS text LANGUAGE sql IMMUTABLE AS $$
          SELECT 'student-originals/'||replace(v->>'jobId','-','')||'/'||(v->>'studentId')||'/'||
            (v->>'role')||'/'||replace(v->>'imageId','-','')
        $$;
        UPDATE extraction_object SET path=legacy_studia_ref(path::jsonb) WHERE starts_with(path,'{"provider":"Studia",');
        """ + $"CREATE OR REPLACE FUNCTION image_document(input jsonb, encode_ids boolean) RETURNS jsonb LANGUAGE plpgsql AS $f$ {Translator(true)} $f$;" + string.Join("\n", Documents.Select(d => $"""
        DROP VIEW {d.Key}_images;
        DROP TRIGGER zz_bind_images ON {d.Key};
        ALTER TABLE {d.Key} DISABLE TRIGGER USER;
        UPDATE {d.Key} SET {string.Join(",", d.Value.Select(c => $"{c}=image_document({c},false)"))};
        ALTER TABLE {d.Key} ENABLE TRIGGER USER;
        """)) + $"""
        CREATE OR REPLACE FUNCTION guard_extraction_object_reference() RETURNS trigger LANGUAGE plpgsql AS $f$ {PracticeRemovalSchema.ItemGuard} $f$;
        CREATE OR REPLACE FUNCTION guard_managed_legacy_image() RETURNS trigger LANGUAGE plpgsql AS $f$ {ManagedLegacyImageSchema.Guard} $f$;
        DROP FUNCTION legacy_studia_ref(jsonb),bind_images(),image_document(jsonb,boolean),register_image(text);
        """;
}
