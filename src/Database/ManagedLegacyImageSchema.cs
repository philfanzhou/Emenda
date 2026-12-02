namespace Emenda.Database;

public static class ManagedLegacyImageSchema
{
    public const string Migration = "20261204000000_ManagedLegacyImages";
    public const string Prefix = "emenda-image:";

    // A row counts distinct referencing items. -1 is terminal, including during a partial S3 deletion.
    internal const string Guard = """
        DECLARE
            previous jsonb := '[]';
            following jsonb := '[]';
            change record;
        BEGIN
            IF TG_OP <> 'INSERT' THEN previous := OLD.source_regions; END IF;
            IF TG_OP <> 'DELETE' THEN following := NEW.source_regions; END IF;
            IF previous = following AND (TG_OP <> 'UPDATE' OR OLD.source_kind = NEW.source_kind) THEN RETURN NULL; END IF;
            FOR change IN
                WITH paths AS (
                    SELECT DISTINCT r->>'sourceImagePath' AS path, -1 AS delta FROM jsonb_array_elements(previous) r
                    UNION ALL
                    SELECT DISTINCT r->>'sourceImagePath', 1 FROM jsonb_array_elements(following) r
                )
                SELECT path, sum(delta) AS delta FROM paths WHERE starts_with(path,'emenda-image:')
                GROUP BY path ORDER BY path
            LOOP
                IF TG_OP <> 'DELETE' AND NEW.source_kind <> 'legacy' AND change.delta >= 0 THEN
                    RAISE EXCEPTION 'managed_legacy_image_unavailable' USING ERRCODE='23514';
                END IF;
                IF change.delta > 0 THEN
                    UPDATE managed_legacy_image SET item_count=item_count+1 WHERE path=change.path AND item_count>=0;
                ELSIF change.delta < 0 THEN
                    UPDATE managed_legacy_image SET item_count=CASE WHEN item_count=1 THEN -1 ELSE item_count-1 END,
                        next_attempt=CASE WHEN item_count=1 THEN clock_timestamp() ELSE next_attempt END
                    WHERE path=change.path AND item_count>0;
                ELSE CONTINUE;
                END IF;
                IF NOT FOUND THEN RAISE EXCEPTION 'managed_legacy_image_unavailable' USING ERRCODE='23514'; END IF;
            END LOOP;
            RETURN NULL;
        END
        """;

    internal const string Up = """
        LOCK TABLE mistake_item IN SHARE ROW EXCLUSIVE MODE;
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM mistake_item m, jsonb_array_elements(m.source_regions) r
                       WHERE starts_with(r->>'sourceImagePath','emenda-image:')) THEN
                RAISE EXCEPTION 'existing source path overlaps managed legacy image identifiers';
            END IF;
        END $$;
        CREATE TABLE managed_legacy_image (
            path text PRIMARY KEY, store text NOT NULL, sha256 text NOT NULL, media_type text NOT NULL,
            item_count integer NOT NULL, original bytea, next_attempt timestamptz);
        CREATE INDEX ix_managed_legacy_image_due ON managed_legacy_image(next_attempt);
        CREATE FUNCTION guard_managed_legacy_image() RETURNS trigger LANGUAGE plpgsql AS $guard$
        """ + Guard + """
        $guard$;
        CREATE TRIGGER trg_managed_legacy_image AFTER INSERT OR UPDATE OR DELETE ON mistake_item
            FOR EACH ROW EXECUTE FUNCTION guard_managed_legacy_image();
        """;
}
