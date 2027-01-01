"""Reconcile a verified private backup inventory with the offline Emenda image catalog."""
import argparse
import json
import os
from pathlib import Path
import re
import psycopg

DISPLAY = re.compile(r"_(small|medium|thumbnail)\.jpg$")
EXTENSIONS = (".jpg", ".png", ".jpeg", ".webp", ".JPG", ".PNG", ".JPEG", ".WEBP", "")


def reconcile(db, files):
    if not files:
        raise ValueError("Empty inventory")
    db.execute("LOCK TABLE image,image_file,image_location IN SHARE ROW EXCLUSIVE MODE NOWAIT")
    db.execute("CREATE TEMP TABLE verified_asset(k text PRIMARY KEY, digest text, mime text, size bigint, parent text, variant text) ON COMMIT DROP")
    with db.cursor().copy("COPY verified_asset FROM STDIN") as copy:
        for key, record in files.items():
            if (not key.startswith(("emenda/", "mistakes/")) or not re.fullmatch("[a-f0-9]{64}", record["hash"])
                    or record["size"] < 1 or any(p in ("", ".", "..") for p in key.split("/"))):
                raise ValueError("Unrecognized image inventory entry")
            size = DISPLAY.search(key)
            parent = None
            if size:
                choices = [key[:size.start()] + ext for ext in EXTENSIONS if key[:size.start()] + ext in files]
                if len(choices) != 1:
                    raise ValueError("Ambiguous or absent parent. Inspect backup before proceeding.")
                parent = choices[0]
            copy.write_row((key, record["hash"], record["mime"], record["size"], parent, size[1] if size else "full"))
    if db.execute("""
        SELECT EXISTS(SELECT FROM image_file f JOIN verified_asset a ON f.object_key=a.k
        WHERE f.content_sha256 IS NOT NULL AND f.content_sha256<>a.digest)
        """).fetchone()[0]:
        raise ValueError("Existing digest does not match the verified inventory")
    # Physical inventory alone must never create a task, student association or release authority.
    db.execute("""
        WITH unclaimed AS MATERIALIZED (
          SELECT gen_random_uuid() AS iid, gen_random_uuid() AS fid, a.k FROM verified_asset a
          WHERE a.parent IS NULL AND NOT EXISTS(SELECT FROM image_file WHERE object_key=a.k)
        ), owners AS (
          INSERT INTO image(image_id,handle,current_file_id)
          SELECT iid,'inventory:'||iid,fid FROM unclaimed RETURNING image_id
        )
        INSERT INTO image_file(file_id,image_id,object_key)
        SELECT fid,iid,k FROM unclaimed JOIN owners ON image_id=iid
        """)
    db.execute("""
        UPDATE image_file f SET content_sha256=a.digest,byte_length=a.size,mime_type=a.mime
        FROM verified_asset a WHERE f.object_key=a.k AND f.variant='full' AND a.parent IS NULL
        """)
    db.execute("""
        INSERT INTO image_file(file_id,image_id,variant,source_file_id,object_key,content_sha256,mime_type,byte_length)
        SELECT gen_random_uuid(),f.image_id,a.variant,f.file_id,a.k,a.digest,a.mime,a.size
        FROM verified_asset a JOIN image_file f ON a.parent=f.object_key AND f.variant='full'
        ON CONFLICT(source_file_id,variant) DO NOTHING
        """)
    confirmed = db.execute("""
        SELECT count(*) FROM verified_asset a WHERE EXISTS (
          SELECT FROM image_file f LEFT JOIN image_file parent ON parent.file_id=f.source_file_id
          WHERE f.object_key=a.k AND f.content_sha256=a.digest AND f.byte_length=a.size AND f.variant=a.variant
          AND parent.object_key IS NOT DISTINCT FROM a.parent)
        """).fetchone()[0]
    if confirmed != len(files):
        raise ValueError("Catalog coverage differs from the supplied inventory")
    missing = db.execute("""
        SELECT count(DISTINCT f.object_key) FROM image_file f
        WHERE NOT EXISTS(SELECT FROM verified_asset a WHERE a.k=f.object_key)
        """).fetchone()[0]
    return confirmed, missing


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--database", required=True)
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    with psycopg.connect(os.environ["EMENDA_PG_DSN"]) as db:
        if db.info.dbname != args.database:
            raise ValueError("Unexpected target database")
        matched, missing = reconcile(db, json.loads(args.manifest.read_text(encoding="utf-8")))
        if not args.apply:
            db.rollback()
        print(f"Verified objects: {matched}. Catalog addresses absent from inventory: {missing}.")


if __name__ == "__main__":
    main()
