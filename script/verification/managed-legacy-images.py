"""Run #74 against a built Emenda image with disposable PostgreSQL and versioned MinIO.
Usage: python3 managed-legacy-images.py EMENDA_IMAGE [SCHEMA_V31_IMAGE] (Docker, curl and Python 3)
"""
import binascii
import json
import os
import secrets
import struct
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid
import xml.etree.ElementTree as ET
import zlib
from contextlib import ExitStack
from concurrent.futures import ThreadPoolExecutor


def docker(*args, data=None):
    return subprocess.check_output(["docker", *args], input=data).decode().strip()


def wait_for(check, label, seconds=75):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if check():
            return
        time.sleep(0.5)
    raise AssertionError("timed out waiting for " + label)


def png(color):
    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", binascii.crc32(kind + body))
    return (bytes.fromhex("89504e470d0a1a0a") + chunk(b"IHDR", struct.pack(">IIBBBBB", 32, 32, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress((b"\0" + bytes(color) * 32) * 32)) + chunk(b"IEND", b""))


def verify(image, previous_image=None):
    name = "emenda74-" + uuid.uuid4().hex[:12]
    password = secrets.token_hex(24)
    token = secrets.token_hex(24)
    shared, private = "shared-images", "private-images"
    with ExitStack() as cleanup:
        docker("network", "create", name)
        cleanup.callback(docker, "network", "rm", name)

        def start(tag, alias, args, env, command=()):
            container = name + "-" + alias
            docker("run", "-d", "--name", container, "--network", name, "--network-alias", alias,
                   *args, *(word for k, v in env.items() for word in ("-e", k + "=" + v)), tag, *command)
            cleanup.callback(docker, "rm", "-fv", container)
            return container

        pg = start("postgres:18.7-alpine3.24", "pg", ["--tmpfs", "/var/lib/postgresql"],
                   {"POSTGRES_DB": "emenda", "POSTGRES_PASSWORD": password})
        s3 = start(os.environ.get("EMENDA_TEST_MINIO_IMAGE", "minio/minio:latest"),
                   "s3", ["-v", "/data", "-p", "127.0.0.1::9000"],
                   {"MINIO_ROOT_USER": "fixture", "MINIO_ROOT_PASSWORD": password}, ["server", "/data"])

        def port(container, internal):
            return docker("port", container, str(internal) + "/tcp").rsplit(":", 1)[1]

        base = "http://127.0.0.1:" + port(s3, 9000)

        def request(url, method="GET", data=None, headers=None):
            try:
                req = urllib.request.Request(url, method=method, data=data, headers=headers or {})
                with urllib.request.urlopen(req, timeout=10) as response:
                    return response.status, response.read()
            except urllib.error.HTTPError as error:
                return error.code, error.read()
            except (OSError, TimeoutError):
                return 0, b""

        def object_request(method, target, data=None):
            args = ["curl", "-sfS", "--max-time", "12", "--aws-sigv4", "aws:amz:us-east-1:s3",
                    "-K", "-", "-X", method, base + "/" + target]
            if data is not None:
                with tempfile.NamedTemporaryFile() as f:
                    f.write(data)
                    f.flush()
                    return subprocess.check_output(args + ["--data-binary", "@" + f.name], input=auth)
            return subprocess.check_output(args, input=auth)

        auth = ('user = "fixture:' + password + '"\n').encode()
        wait_for(lambda: request(base + "/minio/health/live")[0] == 200, "MinIO")
        object_request("PUT", shared)
        old = "mistakes/old/example.png"
        original = png((17, 99, 203))
        object_request("PUT", shared + "/" + old, original)
        connection = "Host=pg;Database=emenda;Username=postgres;Password=" + password
        def sql(q):
            return docker("exec", "-i", pg, "psql", "-XAtq", "-v", "ON_ERROR_STOP=1", "-U", "postgres", "-d", "emenda", data=q.encode())

        def seed(i, *, previous=False):
            column, value = ("review_status,", "1,") if previous else ("", "")
            sql(f"""INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,
                {column}created_at,source_kind,content) VALUES ('{i}','fixture',2,4,'fixture',
                '[{{"sourceImagePath":"{old}"}}]',{value}now(),'legacy','{{"images":[{{"path":"{old}"}}]}}');""")

        sentinel = str(uuid.uuid4())
        wait_for(lambda: subprocess.run(
            ["docker", "exec", pg, "pg_isready", "-q", "-h", "127.0.0.1", "-U", "postgres", "-d", "emenda"]
        ).returncode == 0, "PostgreSQL")
        if previous_image:
            docker("run", "--rm", "--network", name, "-e", "ConnectionStrings__Emenda=" + connection,
                   "-e", "Emenda__Security__Callers__0__Name=fixture", "-e", "Emenda__Security__Callers__0__ApiKey=" + token,
                   previous_image, "--upgrade-empty-db")
            assert sql('SELECT count(*) FROM "__EFMigrationsHistory"') == "31"
            seed(sentinel, previous=True)
        app = start(image, "app", ["-p", "127.0.0.1::5007"], {
            "ConnectionStrings__Emenda": connection,
            "Emenda__Security__Callers__0__Name": "fixture", "Emenda__Security__Callers__0__ApiKey": token,
            "Emenda__Security__DynamicCallers__Path": "",
            "Oss__InternalEndpoint": "http://s3:9000", "Oss__AccessKey": "fixture", "Oss__SecretKey": password,
            "Oss__BucketName": shared, "Oss__LegacyImageBucket": private,
        })
        api = "http://127.0.0.1:" + port(app, 5007)

        def call(method, path, data=None, mime="application/json", expected=200):
            code, body = request(api + path, method, data, {"X-Emenda-Api-Key": token, "Content-Type": mime})
            assert code == expected, (method, path, code, body[:200])
            return body

        def versions():
            root = ET.fromstring(object_request("GET", private + "?versions"))
            return [(e.findtext("{*}Key"), e.findtext("{*}VersionId")) for e in root
                    if e.tag.split("}")[-1] in ("Version", "DeleteMarker")]

        ready = lambda: request(api + "/health/live")[0] == 200
        try:
            wait_for(ready, "Emenda startup")
            assert sql('SELECT count(*) FROM "__EFMigrationsHistory"') == "60"
            assert sql('SELECT max("MigrationId") FROM "__EFMigrationsHistory"') == "20270102030000_MistakeAnalysisFields"
            assert sql("SELECT count(*) FROM exam_operation") == "0"
            assert sql("SELECT count(*) FROM exam_export") == "0"
            assert sql("SELECT count(*) FROM exam_publication") == "0"
            assert sql("SELECT count(*) FROM exam_report") == "0"
            assert sql("SELECT count(*) FROM exam_report_revision") == "0"
            assert sql("SELECT count(*) FROM student_exam_annotation") == "0"
            assert sql("SELECT count(*) FROM archive_page_cursor") == "0"
            if previous_image:
                assert call("GET", "/api/mistakes/" + sentinel + "/images/0?size=full") == original
                assert sql("select count(*) from managed_legacy_image") == "0"
                print("PASS populated schema v31 upgrade, historical image readable, no ownership inferred", flush=True)
            ids = [str(uuid.uuid4()) for _ in range(3)]
            urls = ["/api/mistakes/" + i for i in ids]
            for i in ids:
                seed(i)
            call("PUT", urls[0] + "/images/0", original, "image/png", expected=503)
            assert sql("select count(*) from managed_legacy_image") == "0"
            object_request("PUT", private)
            object_request("PUT", private + "?versioning", b'<VersioningConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Status>Enabled</Status></VersioningConfiguration>')
            # A withdrawn item must be inaccessible even to the legacy image writer.
            sql(f"UPDATE mistake_item SET withdrawn_at=now() WHERE id='{ids[0]}'")
            call("PUT", urls[0] + "/images/0", original, "image/png", expected=404)
            sql(f"UPDATE mistake_item SET withdrawn_at=NULL WHERE id='{ids[0]}'")
            path = json.loads(call("PUT", urls[0] + "/images/0", original, "image/png"))["sourceImagePath"]
            assert json.loads(call("PUT", urls[0] + "/images/0", original, "image/png"))["sourceImagePath"] == path

            def replace(url, handle, expected=200):
                return call("PUT", url, json.dumps({"sourceRegions": [{"sourceImagePath": handle}]}).encode(), expected=expected)

            replace(urls[1], path)
            wait_for(lambda: sql("select item_count from managed_legacy_image where original is null") == "2", "durable S3 upload")
            baseline = versions()
            assert len(baseline) == 4
            for size in ("full", "thumbnail", "small", "medium"):
                body = call("GET", urls[1] + "/images/0?size=" + size)
                assert body == original if size == "full" else body[:2] == bytes.fromhex("ffd8")
            sql(f"BEGIN; DELETE FROM mistake_item WHERE id='{ids[0]}'; ROLLBACK;")
            assert sql("select item_count from managed_legacy_image") == "2"
            call("DELETE", urls[0])
            assert sql("select item_count from managed_legacy_image") == "1"
            assert versions() == baseline
            assert call("GET", urls[1] + "/images/0?size=full") == original
            print("PASS shared image, four sizes, repeated upload, rollback and first deletion", flush=True)

            # Simulate incomplete object-family cleanup followed by storage outage and a process restart.
            key, version = next(pair for pair in baseline if pair[0].endswith("_thumbnail.jpg"))
            object_request("DELETE", private + "/" + key + "?versionId=" + version)
            assert call("GET", urls[1] + "/images/0?size=thumbnail")[:2] == bytes.fromhex("ffd8")
            assert len(versions()) == 3
            another = private + "/" + next(k for k, _ in baseline if k != key)
            object_request("PUT", another, object_request("GET", another))
            object_request("DELETE", another)
            assert len(versions()) == 5  # One missing key, an older data version, and a delete marker.
            docker("stop", "-t", "2", s3)
            replace(urls[1], old)
            replace(urls[2], path, expected=409)
            assert sql("select item_count from managed_legacy_image") == "-1"
            wait_for(lambda: sql("select count(*) from managed_legacy_image where next_attempt>now()") == "1",
                     "persisted storage retry")
            docker("restart", "-t", "2", app)
            docker("start", s3)
            api = "http://127.0.0.1:" + port(app, 5007)
            base = "http://127.0.0.1:" + port(s3, 9000)
            wait_for(ready, "Emenda restart")
            wait_for(lambda: sql("select count(*) from managed_legacy_image") == "0", "reclamation after restart")
            assert versions() == []
            replace(urls[2], path, expected=409)
            assert object_request("GET", shared + "/" + old) == original
            print("PASS last reference replaced, retired handle rejected, partial deletion and restart recovery", flush=True)

            call("PUT", urls[1] + "/images/0", original, "image/png")
            wait_for(lambda: len(versions()) == 4, "second upload")
            call("DELETE", urls[1])
            wait_for(lambda: not versions() and sql("select count(*) from managed_legacy_image") == "0", "last item deletion")
            print("PASS last item deleted, private versions purged, historical shared original retained", flush=True)

            seed(ids[0])
            def regions(url, paths, box=None):
                return call("PUT", url, json.dumps({"sourceRegions": [
                    {"sourceImagePath": p, "boundingBox": box} for p in paths]}).encode())

            regions(urls[0], [old, old])
            def put(url, index, data):
                return json.loads(call("PUT", url + "/images/" + str(index), data, "image/png"))["sourceImagePath"]
            a = put(urls[0], 0, original)
            b = put(urls[0], 1, png((73, 38, 110)))
            c = put(urls[2], 0, png((111, 12, 30)))
            wait_for(lambda: len(versions()) == 12, "three private image families")
            regions(urls[0], [a, b], {"x1": 1, "y1": 2, "x2": 15, "y2": 16})
            assert sql("select count(*) from managed_legacy_image where item_count=1") == "3"
            regions(urls[0], [b, c])
            wait_for(lambda: len(versions()) == 8, "only A reclaimed after A,B -> B,C")
            assert call("GET", urls[0] + "/images/0?size=full") == png((73, 38, 110))
            assert call("GET", urls[2] + "/images/0?size=full") == png((111, 12, 30))
            print("PASS crop-only edit and A,B to B,C with another item retaining C", flush=True)

            seed(ids[1])
            barrier = threading.Barrier(2)
            def add_reference():
                barrier.wait(timeout=5)
                return request(api + urls[1], "PUT", json.dumps({"sourceRegions": [{"sourceImagePath": b}]}).encode(),
                               {"X-Emenda-Api-Key": token, "Content-Type": "application/json"})[0]
            with ThreadPoolExecutor(max_workers=1) as pool:
                adding = pool.submit(add_reference)
                barrier.wait(timeout=5)
                call("DELETE", urls[0])
                status = adding.result(timeout=15)
            assert status in (200, 409), status
            if status == 200:
                assert call("GET", urls[1] + "/images/0?size=full") == png((73, 38, 110))
            else:
                assert call("GET", urls[1] + "/images/0?size=full") == original
            for url in urls[1:]:
                call("DELETE", url)
            wait_for(lambda: not versions() and sql("select count(*) from managed_legacy_image") == "0", "final cleanup")
            print("PASS concurrent new reference and last removal, no dangling references or private object versions", flush=True)
        except Exception:
            # Only this test's process logs; remove synthetic credentials before reporting failures.
            print(docker("logs", "--tail", "35", app).replace(password, "***").replace(token, "***"), file=sys.stderr)
            raise


if __name__ == "__main__":
    verify(*sys.argv[1:])
