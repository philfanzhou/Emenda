#!/usr/bin/env python3
"""Isolated standalone acceptance. Python stdlib + Docker; never builds the Host."""
import argparse
import concurrent.futures
import datetime
import hashlib
import hmac
import http.server
import json
import os
from pathlib import Path
import re
import secrets
import socket
import stat
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zlib

LABEL = "io.emenda.standalone-verification.owner"
ROOT = Path(__file__).resolve().parents[2] if len(Path(__file__).resolve().parents) > 2 else Path("/app")
IMAGES = {"pg": "postgres:15-alpine", "s3": "chrislusf/seaweedfs:3.85",
          "vl": "python:3.13-alpine", "host": "mcr.microsoft.com/dotnet/aspnet:10.0"}
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}))

# Error codes that may be printed by the redacted runner. Anything else is suppressed.
SAFE_ERROR_CODES = {"invalid_request", "source_conflict", "source_in_progress", "job_deleted",
                    "job_archived", "extraction_disabled", "analysis_provider_unavailable",
                    "layout_runtimeunavailable", "layout_upstreamtimeout", "processing_failed",
                    "storage_unavailable", "database_unavailable", "not_found", "version_conflict",
                    "review_conflict", "extraction_read_endpoint_required", "invalid_size"}


class Failure(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Failure(message)


def private_json(path, data):
    path = Path(path)
    require(not path.is_symlink(), "Refusing a symlink output file")
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    os.fchmod(fd, 0o600)
    with os.fdopen(fd, "w") as stream:
        json.dump(data, stream, indent=2)
        stream.write("\n")


def check_location(path):
    path = Path(path).expanduser().resolve()
    require(not path.is_relative_to(ROOT), "Fixture and results must live outside the repository")
    require(path.parent.is_dir(), "Fixture parent directory must already exist")
    require(stat.S_IMODE(path.parent.stat().st_mode) & 0o077 == 0,
            "Fixture parent directory must be private (0700)")
    return path


def load_fixture(path):
    path = check_location(path)
    require(not path.is_symlink() and path.is_file(), "Fixture must be a regular file")
    require(stat.S_IMODE(path.stat().st_mode) & 0o077 == 0, "Fixture must be private (0600)")
    data = json.loads(path.read_text())
    require(re.fullmatch(r"emenda-verify-[0-9a-f]{16}", data.get("owner", "")), "Invalid fixture owner")
    require(data.get("version") == 1, "Unsupported fixture version")
    require(data["network"] == data["owner"], "Fixture network owner mismatch")
    for role, name in data["containers"].items():
        require(name == data["owner"] + "-" + role, "Fixture container owner mismatch")
    return path, data


def command(args, env=None, input_data=None, timeout=180):
    try:
        result = subprocess.run(args, env=env, input=input_data, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired):
        raise Failure("Infrastructure command unavailable or timed out") from None
    require(result.returncode == 0, "Infrastructure command failed: " + Path(args[0]).name + " " + (args[1] if len(args) > 1 else "") + " (exit " + str(result.returncode) + "; sensitive output suppressed)")
    return result.stdout.decode(errors="replace").strip()


def docker(fixture, *args, input_data=None, timeout=180):
    env = {k: v for k, v in os.environ.items() if k not in ("DOCKER_CONTEXT", "DOCKER_HOST")}
    env["DOCKER_HOST"] = fixture["docker_host"]
    return command(["docker", *args], env=env, input_data=input_data, timeout=timeout)


def owned(fixture, name, kind="container"):
    result = docker(fixture, kind, "inspect", name, "--format", "{{json .Labels}}" if kind == "network"
                    else "{{json .Config.Labels}}")
    require((json.loads(result) or {}).get(LABEL) == fixture["owner"], "Resource owner label mismatch")


def request(url, method="GET", body=None, headers=None, timeout=30):
    try:
        with HTTP.open(urllib.request.Request(url, data=body, headers=headers or {}, method=method),
                       timeout=timeout) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()
    except (OSError, TimeoutError):
        return 0, b""


def wait_until(probe, description, seconds=90):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if probe():
            return
        time.sleep(0.5)
    raise Failure(description + " did not become ready")


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def bucket_request(fixture):
    """Create a private bucket using a real AWS SigV4 authenticated request."""
    endpoint = fixture["s3_endpoint"]
    path = "/" + fixture["bucket"]
    now = datetime.datetime.now(datetime.timezone.utc)
    stamp, date = now.strftime("%Y%m%dT%H%M%SZ"), now.strftime("%Y%m%d")
    digest = hashlib.sha256(b"").hexdigest()
    canonical_headers = "host:" + endpoint + "\nx-amz-content-sha256:" + digest + "\nx-amz-date:" + stamp + "\n"
    signed_headers = "host;x-amz-content-sha256;x-amz-date"
    canonical = "PUT\n" + path + "\n\n" + canonical_headers + "\n" + signed_headers + "\n" + digest
    scope = date + "/us-east-1/s3/aws4_request"
    to_sign = "AWS4-HMAC-SHA256\n" + stamp + "\n" + scope + "\n" + hashlib.sha256(canonical.encode()).hexdigest()
    key = ("AWS4" + fixture["s3_secret_key"]).encode()
    for value in (date, "us-east-1", "s3", "aws4_request"):
        key = hmac.new(key, value.encode(), hashlib.sha256).digest()
    signature = hmac.new(key, to_sign.encode(), hashlib.sha256).hexdigest()
    authorization = "AWS4-HMAC-SHA256 Credential=" + fixture["s3_access_key"] + "/" + scope + ", SignedHeaders=" + signed_headers + ", Signature=" + signature
    code, _ = request("http://" + endpoint + path, "PUT", b"", {"Authorization": authorization,
                      "x-amz-date": stamp, "x-amz-content-sha256": digest})
    require(code == 200, "Private S3 bucket creation failed")


def prepare(args):
    path = check_location(args.fixture)
    require(not path.exists(), "Refusing to overwrite an existing fixture")
    owner = "emenda-verify-" + secrets.token_hex(8)
    fixture = {"version": 1, "owner": owner, "network": owner,
               "containers": {role: owner + "-" + role for role in ("pg", "s3", "vl", "host")},
               "created": [], "status": "preparing", "images": IMAGES,
               "pg_password": secrets.token_urlsafe(32), "s3_access_key": secrets.token_hex(12),
               "s3_secret_key": secrets.token_urlsafe(32), "api_keys": [secrets.token_urlsafe(40), secrets.token_urlsafe(40)],
               "vl_key": secrets.token_urlsafe(32), "tutor_api_key": secrets.token_urlsafe(32),
               "layout_api_key": secrets.token_urlsafe(32), "bucket": owner,
               "ports": {"pg": port(), "s3": port(), "host": port()},
               "owned_profile": False, "colima_profile": args.colima_profile}
    if args.docker_host:
        fixture["docker_host"] = args.docker_host
    else:
        profile = args.colima_profile or owner
        fixture["colima_profile"] = profile
        fixture["owned_profile"] = not bool(args.colima_profile)
        fixture["docker_host"] = "unix://" + str(Path.home() / ".colima" / profile / "docker.sock")
    fixture["s3_endpoint"] = "127.0.0.1:" + str(fixture["ports"]["s3"])
    fixture["db_connection"] = "Host=127.0.0.1;Port=" + str(fixture["ports"]["pg"]) + ";Database=emenda;Username=emenda;Password=" + fixture["pg_password"]
    private_json(path, fixture)
    if fixture["owned_profile"]:
        command(["colima", "start", fixture["colima_profile"], "--activate=false", "--ssh-config=false",
                 "--cpu", "2", "--memory", "3", "--disk", "12", "--root-disk", "8", "--mount", "none"], timeout=600)
    docker(fixture, "info", "--format", "{{.ServerVersion}}")
    for image in IMAGES.values():
        try:
            docker(fixture, "image", "inspect", image)
        except Failure:
            docker(fixture, "pull", image, timeout=600)
    create_dependencies(path, fixture)


def create_dependencies(path, fixture):
    owner = fixture["owner"]
    docker(fixture, "network", "create", "--label", LABEL + "=" + owner, owner)
    fixture["created"].append("network")
    private_json(path, fixture)
    for role in ("pg", "s3", "vl"):
        name = fixture["containers"][role]
        argv = ["create", "--name", name, "--label", LABEL + "=" + owner, "--network", owner]
        if role == "pg":
            argv += ["-p", "127.0.0.1:" + str(fixture["ports"]["pg"]) + ":5432", "--env", "POSTGRES_PASSWORD",
                     "--env", "POSTGRES_USER", "--env", "POSTGRES_DB", IMAGES[role]]
            container_env = {"POSTGRES_PASSWORD": fixture["pg_password"], "POSTGRES_USER": "emenda", "POSTGRES_DB": "emenda"}
        elif role == "s3":
            argv += ["-p", "127.0.0.1:" + str(fixture["ports"]["s3"]) + ":8333", IMAGES[role],
                     "server", "-dir=/data", "-ip=127.0.0.1", "-ip.bind=0.0.0.0", "-volume.max=8", "-master.volumeSizeLimitMB=64", "-s3", "-s3.port=8333", "-s3.config=/etc/verification-s3.json"]
            container_env = {}
        else:
            argv += ["--env", "VL_CONTROL_KEY", "--env", "TUTOR_API_KEY", "--env", "LAYOUT_API_KEY",
                     IMAGES[role], "python", "/verification.py", "serve-vl"]
            container_env = {"VL_CONTROL_KEY": fixture["vl_key"], "TUTOR_API_KEY": fixture["tutor_api_key"],
                             "LAYOUT_API_KEY": fixture["layout_api_key"]}
        # docker --env NAME reads from this subprocess environment, never argv secrets.
        env = {**os.environ, **container_env, "DOCKER_HOST": fixture["docker_host"]}
        env.pop("DOCKER_CONTEXT", None)
        command(["docker", *argv], env=env)
        fixture["created"].append(role)
        private_json(path, fixture)
        if role == "s3":
            config_path = path.parent / (owner + "-s3.json")
            private_json(config_path, {"identities": [{"name": owner, "credentials": [{"accessKey": fixture["s3_access_key"], "secretKey": fixture["s3_secret_key"]}], "actions": ["Admin", "Read", "Write", "List", "Tagging"]}]})
            docker(fixture, "cp", str(config_path), name + ":/etc/verification-s3.json")
        if role == "vl":
            docker(fixture, "cp", str(Path(__file__).resolve()), name + ":/verification.py")
        docker(fixture, "start", name)
    def pg_ready():
        try:
            docker(fixture, "exec", fixture["containers"]["pg"], "pg_isready", "-U", "emenda", "-d", "emenda")
            with socket.create_connection(("127.0.0.1", fixture["ports"]["pg"]), timeout=1):
                return True
        except (Failure, OSError):
            return False
    wait_until(pg_ready, "PostgreSQL 15")
    wait_until(lambda: request("http://" + fixture["s3_endpoint"])[0] == 403, "Private SeaweedFS S3")
    bucket_request(fixture)
    require(sql(fixture, "SHOW server_version;").startswith("15."), "PostgreSQL major version must be 15")
    fixture["status"] = "ready"
    private_json(path, fixture)
    print("Dependencies ready; private fixture: " + str(path))


def sql(fixture, query):
    owned(fixture, fixture["containers"]["pg"])
    return docker(fixture, "exec", "-i", fixture["containers"]["pg"], "psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1",
                  "-U", "emenda", "-d", "emenda", input_data=query.encode())


def png(color):
    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload) & 0xffffffff)
    rows = b"".join(b"\x00" + bytes(color) * 32 for _ in range(32))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 32, 32, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")


def multipart(student, grade, key, images):
    boundary = "emenda" + secrets.token_hex(16)
    parts = []
    for field, value in (("studentId", student), ("grade", str(grade)), ("sourceKey", key)):
        parts.append(("--" + boundary + '\r\nContent-Disposition: form-data; name="' + field + '"\r\n\r\n' + value + "\r\n").encode())
    for index, (image, media_type) in enumerate(images):
        parts += [("--" + boundary + '\r\nContent-Disposition: form-data; name="images"; filename="page-' + str(index) + '.png"\r\nContent-Type: ' + media_type + "\r\n\r\n").encode(), image, b"\r\n"]
    parts.append(("--" + boundary + "--\r\n").encode())
    return b"".join(parts), "multipart/form-data; boundary=" + boundary


def json_body(body):
    try:
        return json.loads(body)
    except (ValueError, UnicodeError):
        raise Failure("HTTP response was not the required JSON contract") from None


def api(fixture, route, method="GET", data=None, caller=0, raw=None, content_type=None):
    headers = {}
    if caller is not None:
        headers["X-Emenda-Api-Key"] = fixture["api_keys"][caller]
    body = raw
    if data is not None:
        body = json.dumps(data).encode()
        content_type = "application/json"
    if content_type:
        headers["Content-Type"] = content_type
    return request("http://127.0.0.1:" + str(fixture["ports"]["host"]) + route, method, body, headers, timeout=120)


def envelope(result):
    status, raw = result
    body = json_body(raw)
    require(status == 200 and body.get("success") is True and "data" in body, "Business envelope failed (HTTP " + str(status) + ")")
    return body["data"]


def submit(fixture, student, grade, key, images, caller=0):
    body, content_type = multipart(student, grade, key, images)
    status, raw = api(fixture, "/api/intake/extractions", "POST", caller=caller, raw=body, content_type=content_type)
    return status, json_body(raw)


def admitted(result):
    status, body = result
    safe = body.get("errorCode") if body.get("errorCode") in SAFE_ERROR_CODES else "unclassified"
    require(status == 202 and body.get("success") is True and isinstance(body.get("data"), dict),
            "Extraction admission did not succeed (HTTP " + str(status) + ", errorCode=" + str(safe) + ")")
    return body["data"]


def safe_code(value):
    return value if value in SAFE_ERROR_CODES else "unclassified"


def poll_job(fixture, job_id, caller=0, seconds=120):
    end = time.monotonic() + seconds
    while True:
        status, raw = api(fixture, "/api/intake/extractions/" + str(job_id), caller=caller)
        require(status == 200, "Extraction job read failed (HTTP " + str(status) + ")")
        body = json_body(raw)
        require(body.get("success") is True and isinstance(body.get("data"), dict), "Extraction job envelope invalid")
        data = body["data"]
        if data.get("status") in ("Succeeded", "Failed"):
            return data
        require(time.monotonic() < end, "Extraction job did not reach a terminal state")
        time.sleep(0.25)


def wait_completed(fixture, job_id, expected_items, expected_sources, caller=0):
    job = poll_job(fixture, job_id, caller)
    require(job.get("status") == "Succeeded",
            "Extraction job did not succeed (status=" + str(job.get("status")) + ", errorCode=" + safe_code(job.get("errorCode")) + ")")
    questions = job.get("questions") or []
    sources = job.get("sources") or []
    require(len(sources) == expected_sources, "Extraction source count mismatch")
    require(len(questions) == expected_items, "Extraction question count mismatch")
    items = [q for q in questions if q.get("itemId")]
    require(len(items) == expected_items, "Extraction collected item count mismatch")
    require(len({str(q["itemId"]) for q in items}) == expected_items, "Duplicate extraction item IDs")
    source_ids = {str(s["id"]) for s in sources}
    for question in questions:
        require(isinstance(question.get("primaryImage"), dict) and bool(question["primaryImage"].get("path")),
                "Collected question missing its one primary picture")
        regions = (question.get("question") or {}).get("regions") or []
        require(len(regions) > 0 and all(str(r.get("sourceId")) in source_ids for r in regions),
                "Question regions do not reference stored sources")
    return job


def submit_completed(fixture, student, grade, key, images, caller=0):
    job = admitted(submit(fixture, student, grade, key, images, caller=caller))
    return wait_completed(fixture, job["id"], len(images), len(images), caller=caller)


def identity(job):
    questions = job.get("questions") or []
    return (str(job["id"]),
            tuple(sorted(str(q["itemId"]) for q in questions if q.get("itemId"))),
            tuple(sorted(str((q.get("question") or {}).get("id")) for q in questions)))


def retry_job(fixture, job_id, caller=0):
    request_key = str(uuid.uuid4())
    status, raw = api(fixture, "/api/intake/extractions/" + str(job_id) + "/retry", "POST",
                      {"requestKey": request_key}, caller=caller)
    body = json_body(raw)
    require(status == 200 and body.get("success") is True and isinstance(body.get("data"), dict),
            "Extraction retry admission failed (HTTP " + str(status) + ")")
    return body["data"], request_key


def count_rows(fixture, table):
    require(table in ("mistake_item", "extraction_job", "process_log"), "Unknown table")
    return int(sql(fixture, "SELECT count(*) FROM " + table + ";"))


def host_env(fixture):
    provider = "http://" + fixture["containers"]["vl"] + ":8080"
    return {"ConnectionStrings__Emenda": "Host=" + fixture["containers"]["pg"] + ";Port=5432;Database=emenda;Username=emenda;Password=" + fixture["pg_password"],
            "Emenda__Security__Callers__0__Name": "verification-a", "Emenda__Security__Callers__0__ApiKey": fixture["api_keys"][0],
            "Emenda__Security__Callers__1__Name": "verification-b", "Emenda__Security__Callers__1__ApiKey": fixture["api_keys"][1],
            "Emenda__Security__DynamicCallers__Path": "/tmp/emenda-verification-callers.json",
            "Mistake__Http__Port": "5007",
            "Emenda__Extraction__TutorBaseUrl": provider,
            "Emenda__Extraction__TutorApiKey": fixture["tutor_api_key"],
            "Emenda__Extraction__OperationTimeoutSeconds": "120",
            "Mistake__Layout__BaseUrl": provider,
            "Mistake__Layout__ApiKey": fixture["layout_api_key"],
            "Oss__InternalEndpoint": "http://" + fixture["containers"]["s3"] + ":8333",
            "Oss__AccessKey": fixture["s3_access_key"], "Oss__SecretKey": fixture["s3_secret_key"], "Oss__BucketName": fixture["bucket"],
            "Oss__PublicBaseUrl": "http://" + fixture["s3_endpoint"]}


def start_host(path, fixture, host_dir):
    name = fixture["containers"]["host"]
    config = host_env(fixture)
    env = {**os.environ, **config, "DOCKER_HOST": fixture["docker_host"]}
    env.pop("DOCKER_CONTEXT", None)
    argv = ["docker", "create", "--name", name, "--label", LABEL + "=" + fixture["owner"], "--network", fixture["network"],
            "-p", "127.0.0.1:" + str(fixture["ports"]["host"]) + ":5007", "--workdir", "/app"]
    for key in config:
        argv += ["--env", key]
    argv += [fixture["images"]["host"], "dotnet", "/app/Emenda.Host.dll"]
    command(argv, env=env)
    fixture["created"].append("host")
    private_json(path, fixture)
    docker(fixture, "cp", str(host_dir) + "/.", name + ":/app/")
    caller_path = path.parent / (fixture["owner"] + "-callers.json")
    private_json(caller_path, {"version": 1, "callers": []})
    docker(fixture, "cp", str(caller_path), name + ":/tmp/emenda-verification-callers.json")
    docker(fixture, "start", name)
    wait_until(lambda: api(fixture, "/health/live", caller=None)[0] == 200, "Actual dotnet Host liveness", seconds=120)
    wait_until(lambda: api(fixture, "/health/ready", caller=None)[0] == 200, "Actual dotnet Host readiness", seconds=120)


def remove_container(fixture, role):
    if role not in fixture["created"]:
        return
    name = fixture["containers"][role]
    owned(fixture, name)
    docker(fixture, "rm", "-fv", name)
    fixture["created"].remove(role)


def control_vl(fixture, mode):
    # Control endpoint is network-internal and requires a generated bearer secret.
    code = "import os,urllib.request; r=urllib.request.Request('http://127.0.0.1:8080/control', data=b'" + mode + "', headers={'Authorization':'Bearer '+os.environ['VL_CONTROL_KEY']}, method='POST'); urllib.request.urlopen(r).read()"
    owned(fixture, fixture["containers"]["vl"])
    docker(fixture, "exec", fixture["containers"]["vl"], "python", "-c", code)


def run(args):
    path, fixture = load_fixture(args.fixture)
    require(fixture["status"] == "ready", "Fixture is not prepared or was already used; prepare a fresh fixture")
    require(bool(fixture.get("tutor_api_key")) and bool(fixture.get("layout_api_key")),
            "Fixture was prepared before the extraction provider migration; prepare a fresh fixture")
    host_dir = Path(args.host_dir).expanduser().resolve()
    require(all((host_dir / name).is_file() for name in ("Emenda.Host.dll", "Emenda.Host.runtimeconfig.json", "Emenda.Host.deps.json")),
            "--host-dir must contain a prebuilt runnable Host (publish output recommended)")
    results_path = check_location(args.results) if args.results else path.parent / "results.json"
    require(results_path != path, "Results must not overwrite the private fixture")
    results = {"owner": fixture["owner"], "startedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
               "mode": "Standalone/Own", "database": "PostgreSQL 15", "storage": "real SeaweedFS/private S3",
               "providers": "deterministic local StructaDoc layout and AI Tutor protocol fixture, not a real model",
               "checks": [], "success": False}
    def passed(name, **evidence):
        results["checks"].append({"name": name, "passed": True, **evidence})
        private_json(results_path, results)
        print("PASS " + name)
    fixture["status"] = "running"
    private_json(path, fixture)
    try:
        require(sql(fixture, "SELECT count(*) FROM information_schema.tables WHERE table_schema='public';") == "0",
                "Own startup requires a genuinely empty database")
        start_host(path, fixture, host_dir)
        require(sql(fixture, "SELECT to_regclass('public.extraction_job') IS NOT NULL AND to_regclass('public.extraction_question') IS NOT NULL AND to_regclass('public.extraction_revision') IS NOT NULL AND to_regclass('public.mistake_item') IS NOT NULL;") == "t",
                "Own startup did not apply the extraction schema")
        require(int(sql(fixture, 'SELECT count(*) FROM "__EFMigrationsHistory";')) > 0,
                "Own startup recorded no applied migrations")
        passed("empty_database_own_startup_liveness_readiness")
        require(api(fixture, "/api/mistakes?page=1&size=10", caller=None)[0] == 401,
                "Missing caller key must return 401")
        require(api(fixture, "/api/intake/extractions", caller=None)[0] == 401,
                "Extraction route without caller key must return 401")
        passed("missing_caller_key_401")
        contract_status, contract_bytes = api(fixture, "/contracts/emenda-extraction-v27.json", caller=None)
        require(contract_status == 200, "Published extraction contract is unavailable")
        contract = json_body(contract_bytes)
        require("/api/intake/extractions" in contract.get("paths", {}) and "/api/intake/uploads" not in contract.get("paths", {}),
                "Published extraction contract does not describe the current intake route")
        mistake_status, mistake_bytes = api(fixture, "/contracts/mistake-http-v15.json", caller=None)
        require(mistake_status == 200 and "/api/mistakes/presigned-url" in json_body(mistake_bytes).get("paths", {}),
                "Published mistake contract is unavailable")
        passed("published_http_contract")
        student = secrets.token_hex(18)  # exactly 36 chars, the accepted boundary
        grade = 7
        key = "acceptance-" + secrets.token_hex(8)
        images = [(png((218, 232, 255)), "image/png"), (png((255, 229, 211)), "image/png")]
        admitted_first = admitted(submit(fixture, student, grade, key, images))
        first = wait_completed(fixture, admitted_first["id"], 2, 2)
        baseline = count_rows(fixture, "mistake_item")
        jobs_baseline = count_rows(fixture, "extraction_job")
        require(baseline == 2 and jobs_baseline == 1, "First batch created unexpected database rows")
        passed("real_png_batch_upload_student_id_36", items=2, images=2)
        too_long = submit(fixture, student + "x", grade, key + "-long", images)
        require(too_long[0] == 400 and too_long[1].get("success") is False, "studentId >36 must fail validation")
        require(count_rows(fixture, "mistake_item") == baseline and count_rows(fixture, "extraction_job") == jobs_baseline,
                "Rejected studentId created database rows")
        passed("student_id_37_rejected")
        uploaded_by_sha = {hashlib.sha256(data).hexdigest(): data for data, _media in images}
        for source in first["sources"]:
            require(source["sha256"] in uploaded_by_sha, "Stored source digest does not match an uploaded PNG")
            source_status, source_bytes = api(fixture, "/api/intake/extractions/" + str(first["id"]) + "/sources/" + str(source["id"]))
            require(source_status == 200 and source_bytes == uploaded_by_sha[source["sha256"]],
                    "Authenticated source read did not return the original uploaded PNG through real S3")
            unsigned = "http://" + fixture["s3_endpoint"] + "/" + fixture["bucket"] + "/" + urllib.parse.quote(source["path"], safe="/")
            require(request(unsigned)[0] == 403, "Private S3 bucket allowed an anonymous source read")
        for question in first["questions"]:
            item_id = question["itemId"]
            primary = question["primaryImage"]
            image_status, image_bytes = api(fixture, "/api/mistakes/" + str(item_id) + "/images/0")
            require(image_status == 200 and hashlib.sha256(image_bytes).hexdigest() == primary["sha256"],
                    "Mistake image read did not return the stored picture bytes")
            unsigned = "http://" + fixture["s3_endpoint"] + "/" + fixture["bucket"] + "/" + urllib.parse.quote(primary["path"], safe="/")
            require(request(unsigned)[0] == 403, "Private S3 bucket allowed an anonymous crop read")
        legacy_signer = api(fixture, "/api/mistakes/presigned-url", "POST",
                            {"objectPath": first["sources"][0]["path"], "expirySeconds": 60, "size": "full"})
        require(legacy_signer[0] == 403 and json_body(legacy_signer[1]).get("errorCode") == "extraction_read_endpoint_required",
                "Legacy signer must reject extraction originals")
        passed("private_real_s3_reads", objects=len(first["sources"]))
        replay = admitted(submit(fixture, student, grade, key, images))
        require(replay["id"] == first["id"] and identity(replay) == identity(first), "Same-key replay changed job identity")
        require(count_rows(fixture, "mistake_item") == baseline and count_rows(fixture, "extraction_job") == jobs_baseline,
                "Replay created duplicate database rows")
        passed("same_key_identical_replay")
        conflicts = [
            (secrets.token_hex(18), grade, key, images),
            (student, grade + 1, key, images),
            (student, grade, key, [images[1], images[0]]),
            (student, grade, key, [images[0], (png((177, 221, 188)), "image/png")]),
            (student, grade, key, [(images[0][0], "image/jpeg"), images[1]]),
        ]
        for changed_student, changed_grade, changed_key, changed_images in conflicts:
            conflict = submit(fixture, changed_student, changed_grade, changed_key, changed_images)
            require(conflict[0] == 409 and conflict[1].get("success") is False and conflict[1].get("errorCode") == "source_conflict",
                    "Changed student/grade/content/media type under the same key must return 409 source_conflict")
        require(count_rows(fixture, "mistake_item") == baseline and count_rows(fixture, "extraction_job") == jobs_baseline,
                "Conflicting replay changed database rows")
        passed("same_key_different_student_or_content_409")
        second_caller_job = admitted(submit(fixture, student, grade, key, images, caller=1))
        require(second_caller_job["id"] != first["id"], "Source key was not scoped to caller identity")
        second_caller_job = wait_completed(fixture, second_caller_job["id"], 2, 2, caller=1)
        require(identity(second_caller_job) != identity(first), "Second caller reused first caller item identity")
        require(count_rows(fixture, "mistake_item") == baseline + 2 and count_rows(fixture, "extraction_job") == jobs_baseline + 1,
                "Second caller should own an independent extraction")
        passed("source_key_scoped_to_trusted_backend_caller")
        parallel_key = key + "-parallel"
        before_items = count_rows(fixture, "mistake_item")
        before_jobs = count_rows(fixture, "extraction_job")
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            futures = [pool.submit(submit, fixture, student, grade, parallel_key, images) for _ in range(6)]
            concurrent_results = [future.result() for future in futures]
        require(all(result[0] == 202 for result in concurrent_results), "A concurrent identical request was not admitted as 202")
        concurrent_ids = {admitted(result)["id"] for result in concurrent_results}
        require(len(concurrent_ids) == 1, "Concurrent identical requests created different jobs")
        parallel_job = wait_completed(fixture, concurrent_ids.pop(), 2, 2)
        require(count_rows(fixture, "mistake_item") == before_items + 2 and count_rows(fixture, "extraction_job") == before_jobs + 1,
                "Concurrent identical requests created duplicates")
        require(identity(admitted(submit(fixture, student, grade, parallel_key, images))) == identity(parallel_job),
                "Concurrent intake replay changed identity")
        passed("six_concurrent_identical_requests", callers=6, uniqueItems=2)
        target = first["questions"][0]
        review_status, review_raw = api(fixture,
            "/api/intake/extractions/" + str(first["id"]) + "/questions/" + str(target["question"]["id"]) + "/review", "POST",
            {"expectedVersion": first["version"], "itemId": target["itemId"], "reviewStatus": 2,
             "reviewerId": "verification-reviewer", "returnReason": None})
        reviewed = envelope((review_status, review_raw))
        require(reviewed.get("success") is True and reviewed.get("jobArchived") is False,
                "Review of one of two pending items did not preserve the open job")
        require(reviewed.get("sourceUploadId") == "extract:" + str(first["id"]).replace("-", ""),
                "Review receipt has an unexpected source binding")
        item_data = envelope(api(fixture, "/api/mistakes/" + str(target["itemId"])))
        require(str(item_data.get("reviewStatus")) in ("2", "Confirmed") and item_data.get("reviewerId") == "verification-reviewer",
                "Reviewed mistake item did not retain the confirmation")
        passed("review_extraction_question_contract")
        before_items = count_rows(fixture, "mistake_item")
        before_jobs = count_rows(fixture, "extraction_job")
        owned(fixture, fixture["containers"]["host"])
        docker(fixture, "restart", fixture["containers"]["host"])
        wait_until(lambda: api(fixture, "/health/ready", caller=None)[0] == 200, "Host restart readiness", seconds=120)
        require(identity(admitted(submit(fixture, student, grade, key, images))) == identity(first),
                "Restart lost first intake identity")
        require(identity(admitted(submit(fixture, student, grade, parallel_key, images))) == identity(parallel_job),
                "Restart lost concurrent intake identity")
        require(count_rows(fixture, "mistake_item") == before_items and count_rows(fixture, "extraction_job") == before_jobs,
                "Restart/replay created or removed database rows")
        item_after_restart = envelope(api(fixture, "/api/mistakes/" + str(target["itemId"])))
        require(str(item_after_restart.get("reviewStatus")) in ("2", "Confirmed"),
                "Restart lost the confirmed review state")
        passed("host_restart_persisted_identity")
        recovery_key = key + "-s3-recovery"
        before_items = count_rows(fixture, "mistake_item")
        owned(fixture, fixture["containers"]["s3"])
        docker(fixture, "stop", fixture["containers"]["s3"])
        try:
            failed = submit(fixture, student, grade, recovery_key, images)
            require(failed[0] >= 400 and failed[1].get("success") is False, "Storage outage was reported as success")
            require(count_rows(fixture, "mistake_item") == before_items, "Failed storage upload created mistake items")
        finally:
            docker(fixture, "start", fixture["containers"]["s3"])
        wait_until(lambda: request("http://" + fixture["s3_endpoint"])[0] == 403, "S3 recovery")
        recovered = admitted(submit(fixture, student, grade, recovery_key, images))
        recovered = wait_completed(fixture, recovered["id"], 2, 2)
        require(identity(admitted(submit(fixture, student, grade, recovery_key, images))) == identity(recovered),
                "Recovered upload did not remain idempotent")
        require(count_rows(fixture, "mistake_item") == before_items + 2, "S3 recovery created duplicate or missing items")
        passed("real_s3_outage_same_key_same_content_recovery")
        analysis_key = key + "-analysis-recovery"
        before_items = count_rows(fixture, "mistake_item")
        control_vl(fixture, "fail")
        try:
            failed_job = admitted(submit(fixture, student, grade, analysis_key, images))
            failed_result = poll_job(fixture, failed_job["id"])
            require(failed_result.get("status") == "Failed" and failed_result.get("errorCode") == "analysis_provider_unavailable",
                    "Analysis failure was not recorded as a failed provider job")
            require(count_rows(fixture, "mistake_item") == before_items, "Failed analysis created mistake items")
        finally:
            control_vl(fixture, "ok")
        retried, _request_key = retry_job(fixture, failed_job["id"])
        recovered = wait_completed(fixture, retried["id"], 2, 2)
        require(identity(admitted(submit(fixture, student, grade, analysis_key, images))) == identity(recovered),
                "Analysis recovery replay changed identity")
        require(count_rows(fixture, "mistake_item") == before_items + 2, "Analysis recovery did not create the complete batch exactly once")
        passed("analysis_failure_same_key_same_content_recovery")
        # Inject a deterministic second-group persistence failure only into this owned database.
        # A nontransactional sequence makes this work even when the Host correctly uses one transaction.
        before_items = count_rows(fixture, "mistake_item")
        logs_before = count_rows(fixture, "process_log")
        sql(fixture, "CREATE SEQUENCE verification_insert_attempt; CREATE FUNCTION verification_fail_second() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF nextval('verification_insert_attempt')=2 THEN RAISE EXCEPTION 'isolated verification fault'; END IF; RETURN NEW; END $$; CREATE TRIGGER verification_fail_second BEFORE INSERT ON mistake_item FOR EACH ROW EXECUTE FUNCTION verification_fail_second();")
        recovery_key = key + "-batch-recovery"
        try:
            failed_job = admitted(submit(fixture, student, grade, recovery_key, images))
            failed_result = poll_job(fixture, failed_job["id"])
            require(failed_result.get("status") == "Failed" and failed_result.get("errorCode") == "processing_failed",
                    "Partial batch persistence failure was not recorded as a failed job")
            require(count_rows(fixture, "mistake_item") == before_items, "Failed batch partially committed mistake items")
            require(count_rows(fixture, "process_log") == logs_before, "Failed batch partially committed process logs")
        finally:
            sql(fixture, "DROP TRIGGER verification_fail_second ON mistake_item; DROP FUNCTION verification_fail_second(); DROP SEQUENCE verification_insert_attempt;")
        retried, _request_key = retry_job(fixture, failed_job["id"])
        recovered = wait_completed(fixture, retried["id"], 2, 2)
        require(count_rows(fixture, "mistake_item") == before_items + 2, "Partial batch recovery duplicated or omitted items")
        require(identity(admitted(submit(fixture, student, grade, recovery_key, images))) == identity(recovered),
                "Partial batch recovery was not stable on replay")
        passed("partial_batch_failure_not_success_and_same_key_recovery", recoveredItems=2)
        results["success"] = True
        fixture["status"] = "verified"
    except Failure as error:
        results["failure"] = str(error)
        fixture["status"] = "failed"
        raise
    except Exception:
        results["failure"] = "Unexpected verification error (sensitive details suppressed)"
        fixture["status"] = "failed"
        raise Failure(results["failure"]) from None
    finally:
        # The report never includes response bodies, logs, credentials or bearer URLs.
        cleanup_errors = []
        actions = [lambda: control_vl(fixture, "ok")]
        if results["success"]:
            actions.append(lambda: remove_container(fixture, "host"))
        for action in actions:
            try:
                action()
            except Failure:
                cleanup_errors.append("Owned resource reset failed; run cleanup with this fixture")
        if cleanup_errors:
            results["cleanupWarnings"] = cleanup_errors
        results["finishedUtc"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
        private_json(results_path, results)
        private_json(path, fixture)
        print("Redacted result: " + str(results_path))
    return 0


def cleanup(args):
    path, fixture = load_fixture(args.fixture)
    for role in ("host", "vl", "s3", "pg"):
        remove_container(fixture, role)
        private_json(path, fixture)
    if "network" in fixture["created"]:
        owned(fixture, fixture["network"], "network")
        docker(fixture, "network", "rm", fixture["network"])
        fixture["created"].remove("network")
        private_json(path, fixture)
    if fixture["owned_profile"]:
        require(fixture["colima_profile"] == fixture["owner"], "Colima profile owner mismatch")
        command(["colima", "delete", fixture["colima_profile"], "--force"], timeout=180)
        fixture["owned_profile"] = False
    fixture["status"] = "cleaned"
    private_json(path, fixture)
    print("Owned resources cleaned; private fixture retained: " + str(path))


def png_size(data):
    signature = b"\x89PNG\r\n\x1a\n"
    index = data.find(signature)
    if index >= 0 and len(data) >= index + 24:
        width, height = struct.unpack(">II", data[index + 16:index + 24])
        if width > 0 and height > 0:
            return width, height
    raise Failure("Deterministic provider fixture requires a PNG image")


def serve_vl():
    """Deterministic StructaDoc layout + AI Tutor protocol fixture; no model-quality claim is made."""
    state = {"fail": False}
    lock = threading.Lock()
    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, *_args):
            pass
        def reply(self, status, value):
            content = json.dumps(value).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(content)))
            self.end_headers()
            self.wfile.write(content)
        def read_body(self):
            if self.headers.get("Transfer-Encoding", "").lower() != "chunked":
                return self.rfile.read(int(self.headers.get("Content-Length", "0")))
            chunks = []
            while True:
                size = int(self.rfile.readline().split(b";", 1)[0].strip(), 16)
                if size == 0:
                    while self.rfile.readline().strip():
                        pass
                    return b"".join(chunks)
                chunk = self.rfile.read(size)
                if len(chunk) != size or self.rfile.read(2) != b"\r\n":
                    raise ValueError("Invalid chunk framing")
                chunks.append(chunk)
        def do_GET(self):
            self.reply(200, {"fixture": "deterministic-extraction-provider"})
        def do_POST(self):
            if self.path == "/control":
                if self.headers.get("Authorization") != "Bearer " + os.environ["VL_CONTROL_KEY"]:
                    self.reply(401, {"error": "unauthorized"})
                    return
                try:
                    body = self.read_body()
                except ValueError:
                    self.reply(400, {"error": "invalid provider fixture framing"})
                    return
                with lock:
                    state["fail"] = body == b"fail"
                self.reply(200, {"ok": True})
                return
            if self.path == "/api/v1/layout/detect":
                if self.headers.get("Authorization") != "ApiKey " + os.environ["LAYOUT_API_KEY"]:
                    self.reply(401, {"code": "layout-unauthorized"})
                    return
                try:
                    body = self.read_body()
                    width, height = png_size(body)
                except (ValueError, Failure):
                    self.reply(400, {"error": "invalid layout fixture request"})
                    return
                self.reply(200, {"requestId": "deterministic-layout", "width": width, "height": height,
                                 "coordinateFrame": "top-left-origin-normalized",
                                 "regions": [{"id": 0, "label": "question", "x0": 0.0, "y0": 0.0, "x1": 1.0, "y1": 1.0}]})
                return
            if self.path == "/api/v1/problems/analyze-images":
                if self.headers.get("X-Emenda-Analysis-Key") != os.environ["TUTOR_API_KEY"]:
                    self.reply(401, {"error": {"code": "INVALID_ANALYSIS_KEY"}})
                    return
                if not self.headers.get("Content-Type", "").lower().startswith("application/x-ndjson"):
                    self.reply(400, {"error": {"code": "INVALID_ANALYSIS_REQUEST"}})
                    return
                with lock:
                    fail = state["fail"]
                if fail:
                    self.reply(503, {"error": {"message": "isolated acceptance fault"}})
                    return
                try:
                    body = self.read_body()
                    lines = [line for line in body.decode("utf-8").splitlines() if line.strip()]
                    manifest = json.loads(lines[0])
                    pages = [json.loads(line) for line in lines[1:]]
                    require(len(pages) > 0 and all(page.get("sourceId") for page in pages),
                            "Analysis fixture requires actual page source ids")
                    grade = manifest.get("grade") if isinstance(manifest.get("grade"), int) and 1 <= manifest["grade"] <= 12 else 7
                    questions = []
                    for index, page in enumerate(pages):
                        questions.append({
                            "subject": 2, "grade": grade, "statement": "Question " + str(index + 1),
                            "studentAnswer": "Wrong answer " + str(index + 1),
                            "referenceAnswer": "Correct answer " + str(index + 1),
                            "explanation": "Deterministic acceptance explanation",
                            "evidence": "Deterministic acceptance evidence", "outcome": "incorrect",
                            "regions": [{"sourceId": page["sourceId"], "x0": 0.0, "y0": 0.0, "x1": 1.0, "y1": 1.0}],
                        })
                    self.reply(200, {"model": "deterministic-acceptance-model", "questions": questions})
                except (KeyError, ValueError, TypeError, Failure, IndexError):
                    self.reply(400, {"error": {"code": "INVALID_ANALYSIS_REQUEST"}})
                return
            self.reply(404, {"error": "unknown fixture path"})
    http.server.ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    p = sub.add_parser("prepare", help="Prepare a new owned PG15 + private real S3 + provider fixture; no Host/build/test")
    p.add_argument("--fixture", required=True)
    transport = p.add_mutually_exclusive_group()
    transport.add_argument("--docker-host", help="Explicit Docker daemon endpoint (no global context mutation)")
    transport.add_argument("--colima-profile", help="Reuse a separately created task-owned profile; never started/stopped/deleted here")
    p = sub.add_parser("run", help="Run extraction acceptance against a prebuilt actual dotnet Host")
    p.add_argument("--fixture", required=True)
    p.add_argument("--host-dir", required=True)
    p.add_argument("--results")
    p = sub.add_parser("cleanup", help="Remove only resources recorded and owner-labelled by this fixture")
    p.add_argument("--fixture", required=True)
    sub.add_parser("serve-vl", help=argparse.SUPPRESS)
    args = parser.parse_args()
    try:
        if args.action == "serve-vl":
            serve_vl()
        elif args.action == "prepare":
            prepare(args)
        elif args.action == "cleanup":
            cleanup(args)
        else:
            return run(args)
    except KeyboardInterrupt:
        print("Interrupted; use the private fixture to clean up owned resources", file=sys.stderr)
        return 130
    except Failure as error:
        print("FAIL " + str(error), file=sys.stderr)
        return 1
    except Exception:
        # Exception messages may embed credentials, connection strings or signed URLs.
        print("FAIL Unexpected verification error (details suppressed); inspect the redacted result and owned resources privately", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
