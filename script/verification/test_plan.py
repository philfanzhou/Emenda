#!/usr/bin/env python3
"""Generate and verify Emenda's test plan from real .NET discovery.

The plan is generated fresh from the compiled test assemblies (dotnet test
--list-tests).  PostgreSQL tests are discovered from verifiable source evidence
(PostgreSQL test infrastructure or MISTAKE_*_TEST_CONNECTION gating) instead of
a hand-maintained FullyQualifiedName list.  Test suites run with dotnet vstest
from build artifacts produced once by the build job, and every report is
checked against the independently generated expected set.

Only the Python standard library is used.
"""
from __future__ import annotations

import argparse
import collections
import datetime
import hashlib
import json
import os
import re
import subprocess
import sys
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path

SCHEMA_VERSION = 1
DEFAULT_POSTGRES_SHARDS = 4
PROOF_SCHEMA_VERSION = 1
MAX_REPORT_SKEW_SECONDS = 5
MARKER_SKEW_SECONDS = 2

PROJECTS = {
    "domain": {
        "project": "src/Tests/Emenda.Domain.Tests/Emenda.Domain.Tests.csproj",
        "assembly": "src/Tests/Emenda.Domain.Tests/bin/{configuration}/net10.0/Emenda.Domain.Tests.dll",
        "namespace": "Emenda.Domain.Tests.",
    },
    "service": {
        "project": "src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj",
        "assembly": "src/Tests/Emenda.Service.Tests/bin/{configuration}/net10.0/Emenda.Service.Tests.dll",
        "namespace": "Emenda.Service.Tests.",
    },
}

KEY_BUILD_ARTIFACTS = [
    "src/Tests/Emenda.Domain.Tests/bin/{configuration}/net10.0/Emenda.Domain.Tests.dll",
    "src/Tests/Emenda.Service.Tests/bin/{configuration}/net10.0/Emenda.Service.Tests.dll",
    "src/Host/bin/{configuration}/net10.0/Emenda.Host.dll",
    "src/Host/bin/{configuration}/net10.0/Emenda.Service.dll",
    "src/Host/bin/{configuration}/net10.0/Emenda.Database.dll",
]

SERVICE_SOURCE_DIR = "src/Tests/Emenda.Service.Tests"

# Tests that must execute in a process that has not initialized ImageMagick yet.
# The planner fails if a configured isolation no longer exists instead of
# silently dropping it.
FRESH_PROCESS_METHODS = {
    "Emenda.Service.Tests.ExtractionImageTests.CrossPageCompositionFlattensTransparentRegionsOntoWhite":
        "Native ImageMagick decoder policy must take effect before any fixture initializes ImageMagick.",
}

KNOWN_POSTGRES_ENV = {
    "MISTAKE_MIGRATION_TEST_CONNECTION",
    "MISTAKE_READONLY_TEST_CONNECTION",
    "MISTAKE_LEGACY_GUARD_TEST_CONNECTION",
    "MISTAKE_BACKUP_TEST_CONNECTION",
    "MISTAKE_BACKUP_TEST_PG_CONTAINER",
}

BACKUP_CONTAINER_ENV = "MISTAKE_BACKUP_TEST_PG_CONTAINER"
CONNECTION_ENV_SUFFIX = "_TEST_CONNECTION"


class PlanError(Exception):
    pass


class VerifyError(Exception):
    pass


def utc_now() -> datetime.datetime:
    return datetime.datetime.now(datetime.timezone.utc)


def iso(value: datetime.datetime) -> str:
    return value.astimezone(datetime.timezone.utc).isoformat().replace("+00:00", "Z")


def parse_iso(value: str) -> datetime.datetime:
    if not isinstance(value, str) or not value:
        raise ValueError("missing timestamp")
    text = value.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    parsed = datetime.datetime.fromisoformat(text)
    if parsed.tzinfo is None:
        raise ValueError("timestamp must include a timezone")
    return parsed.astimezone(datetime.timezone.utc)


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def decode_output(data: bytes) -> str:
    for encoding in ("utf-8-sig", "utf-8", "cp936"):
        try:
            return data.decode(encoding)
        except UnicodeDecodeError:
            continue
    return data.decode("utf-8", errors="replace")


def split_display_name(display: str) -> dict:
    paren = display.find("(")
    head = display[:paren] if paren >= 0 else display
    last = head.rfind(".")
    if last < 0:
        raise PlanError("Cannot parse test display name: " + display)
    method_key = head
    method = head[last + 1:]
    class_fqn = head[:last]
    class_last = class_fqn.rfind(".")
    if class_last < 0:
        raise PlanError("Cannot parse test method name: " + display)
    cls = class_fqn[class_last + 1:]
    if not method or not cls or "+" in class_fqn:
        raise PlanError("Unsupported test display name shape: " + display)
    return {
        "display": display,
        "class_fqn": class_fqn,
        "class": cls,
        "method": method,
        "method_key": method_key,
    }


def run_command(command: list[str], cwd: Path, capture: bool = True) -> subprocess.CompletedProcess:
    try:
        if capture:
            return subprocess.run(command, cwd=str(cwd), stdout=subprocess.PIPE,
                                  stderr=subprocess.STDOUT, timeout=1200)
        return subprocess.run(command, cwd=str(cwd), timeout=3600)
    except FileNotFoundError as error:
        raise PlanError("Required executable not found: " + command[0]) from error
    except subprocess.TimeoutExpired as error:
        raise PlanError("Command timed out: " + " ".join(command[:3])) from error


def discover_tests(repo_root: Path, project_key: str, configuration: str) -> list[str]:
    project = PROJECTS[project_key]
    project_path = repo_root / project["project"]
    assembly_path = repo_root / project["assembly"].format(configuration=configuration)
    if not project_path.is_file():
        raise PlanError(f"Missing test project: {project['project']}")
    if not assembly_path.is_file():
        raise PlanError(f"Built test assembly is missing: {assembly_path}; build before planning.")
    result = run_command(
        ["dotnet", "test", str(project_path), "--configuration", configuration,
         "--no-build", "--list-tests"],
        cwd=repo_root)
    if result.returncode != 0:
        output = decode_output(result.stdout or b"")
        raise PlanError("dotnet test --list-tests failed for "
                        + project_key + ":\n" + "\n".join(output.splitlines()[-20:]))
    names: list[str] = []
    prefix = project["namespace"]
    for raw in decode_output(result.stdout or b"").splitlines():
        line = raw.strip()
        if line.startswith(prefix):
            names.append(line)
    if not names:
        raise PlanError(f"Discovery found no tests for project {project_key}.")
    return names


def mask_csharp(text: str) -> str:
    """Replace comments and string/char literal contents with spaces, preserving offsets.

    Braces inside strings or comments must not disturb class body extraction.
    """
    out = list(text)
    length = len(text)
    i = 0

    def blank(start: int, end: int) -> None:
        stop = min(end, length)
        for index in range(start, stop):
            if out[index] not in "\r\n":
                out[index] = " "

    while i < length:
        c = text[i]
        nxt = text[i + 1] if i + 1 < length else ""
        if c == "/" and nxt == "/":
            end = text.find("\n", i)
            end = length if end < 0 else end
            blank(i, end)
            i = end
            continue
        if c == "/" and nxt == "*":
            end = text.find("*/", i + 2)
            end = length if end < 0 else end + 2
            blank(i, end)
            i = end
            continue
        if c in '$@"':
            match = re.match(r'(\$+@?|@\$+|@)?"', text[i:])
            if match:
                prefix = match.group(1) or ""
                quote_start = i + match.end() - 1
                quote_end = quote_start
                while quote_end < length and text[quote_end] == '"':
                    quote_end += 1
                quote_count = quote_end - quote_start
                if quote_count >= 3:
                    closing = '"' * quote_count
                    found = text.find(closing, quote_end)
                    end = length if found < 0 else found + quote_count
                    blank(i, end)
                    i = end
                    continue
                verbatim = "@" in prefix
                k = quote_start + 1
                if verbatim:
                    while k < length:
                        if text[k] == '"':
                            if k + 1 < length and text[k + 1] == '"':
                                k += 2
                                continue
                            k += 1
                            break
                        k += 1
                else:
                    while k < length:
                        if text[k] == "\\":
                            k += 2
                            continue
                        if text[k] == '"':
                            k += 1
                            break
                        k += 1
                blank(i, k)
                i = k
                continue
        if c == "'":
            k = i + 1
            while k < length:
                if text[k] == "\\":
                    k += 2
                    continue
                if text[k] == "'":
                    k += 1
                    break
                k += 1
            blank(i, k)
            i = k
            continue
        i += 1
    return "".join(out)


CLASS_DECLARATION = re.compile(r"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)")


def extract_class_bodies(text: str) -> dict[str, list[str]]:
    masked = mask_csharp(text)
    bodies: dict[str, list[str]] = collections.defaultdict(list)
    for match in CLASS_DECLARATION.finditer(masked):
        name = match.group(1)
        if not name[0].isupper():
            continue
        brace = masked.find("{", match.end())
        if brace < 0:
            continue
        between = masked[match.end():brace]
        if ";" in between:
            continue
        depth = 0
        end = None
        for index in range(brace, len(masked)):
            char = masked[index]
            if char == "{":
                depth += 1
            elif char == "}":
                depth -= 1
                if depth == 0:
                    end = index + 1
                    break
        if end is not None:
            bodies[name].append(text[match.start():end])
    return bodies


def classify_service_class(class_fqn: str, body: str) -> dict:
    env_names = sorted(set(re.findall(r"\b(MISTAKE_[A-Z0-9_]+)\b", body)))
    connection_envs = [name for name in env_names
                       if name.endswith(CONNECTION_ENV_SUFFIX) or name == BACKUP_CONTAINER_ENV]
    uses_postgres_helper = bool(re.search(r"\b(PostgresTestDatabase|ScratchDatabase)\b", body))
    uses_postgres = bool(connection_envs) or uses_postgres_helper
    if not uses_postgres:
        if re.search(r"\bSkipException\b", body):
            raise PlanError(
                f"Portable test class {class_fqn} throws SkipException; explicit environment gating "
                "must be classified as a PostgreSQL dependency instead of being skipped.")
        if [name for name in env_names if name.endswith(CONNECTION_ENV_SUFFIX)]:
            raise PlanError(f"Unclassified connection gate in {class_fqn}.")
        return {
            "dependencies": [],
            "requiredEnv": [],
            "requiresContainer": False,
        }
    required = set(connection_envs)
    if "PostgresTestDatabase" in body:
        required.add("MISTAKE_MIGRATION_TEST_CONNECTION")
    if "ScratchDatabase" in body and not any(name.endswith(CONNECTION_ENV_SUFFIX) for name in env_names):
        raise PlanError(
            f"{class_fqn} uses ScratchDatabase without a discoverable MISTAKE_*_TEST_CONNECTION; "
            "map the connection source explicitly.")
    unknown = sorted(name for name in env_names if name not in KNOWN_POSTGRES_ENV)
    if unknown:
        raise PlanError(
            f"{class_fqn} references unsupported MISTAKE_* variables {unknown}; add them to the CI "
            "suite environment mapping instead of allowing an unexecuted/skipped database test.")
    unsupported = sorted(name for name in required if name not in KNOWN_POSTGRES_ENV)
    if unsupported:
        raise PlanError(f"{class_fqn} requires unsupported PostgreSQL environment: {unsupported}")
    return {
        "dependencies": ["postgres"],
        "requiredEnv": sorted(required),
        "requiresContainer": BACKUP_CONTAINER_ENV in required,
    }


def class_source_bodies(repo_root: Path, source_dir: str) -> dict[str, str]:
    root = repo_root / source_dir
    if not root.is_dir():
        raise PlanError(f"Missing test source directory: {source_dir}")
    merged: dict[str, list[str]] = collections.defaultdict(list)
    for path in sorted(root.rglob("*.cs")):
        if any(part in {"bin", "obj"} for part in path.parts):
            continue
        text = path.read_text(encoding="utf-8-sig")
        for name, bodies in extract_class_bodies(text).items():
            merged[name].extend(bodies)
    return {name: "\n".join(bodies) for name, bodies in merged.items()}


def classify_service_classes(repo_root: Path, service_displays: list[str]) -> tuple[dict[str, dict], dict[str, str]]:
    parsed = [split_display_name(name) for name in service_displays]
    class_names = sorted({entry["class"] for entry in parsed})
    bodies = class_source_bodies(repo_root, SERVICE_SOURCE_DIR)
    classifications: dict[str, dict] = {}
    for class_fqn in sorted({entry["class_fqn"] for entry in parsed}):
        cls = class_fqn.rsplit(".", 1)[-1]
        body = bodies.get(cls)
        if body is None:
            raise PlanError(
                f"Discovered test class {class_fqn} has no source class declaration; "
                "cannot classify it. Update the test planner rather than silently omitting tests.")
        if not re.search(r"\[(Fact|Theory)\b", body):
            raise PlanError(
                f"Discovered test class {class_fqn} does not contain [Fact] or [Theory] in its body; "
                "the class body scanner may be stale.")
        classifications[class_fqn] = classify_service_class(class_fqn, body)
        classifications[class_fqn]["class"] = cls
    missing = [name for name in class_names if not any(c.endswith("." + name) for c in classifications)]
    if missing:
        raise PlanError("Unclassified test classes: " + ", ".join(missing))
    return classifications, {name: name for name in class_names}


def build_filter(entries: list[dict], all_methods_by_class: dict[str, set[str]]) -> str:
    methods_by_class: dict[str, set[str]] = collections.defaultdict(set)
    for entry in entries:
        methods_by_class[entry["class_fqn"]].add(entry["method_key"])
    clauses: list[str] = []
    for class_fqn in sorted(methods_by_class):
        owned = methods_by_class[class_fqn]
        if owned == all_methods_by_class.get(class_fqn, set()):
            clauses.append("FullyQualifiedName~" + class_fqn + ".")
        else:
            clauses.extend("FullyQualifiedName=" + key for key in sorted(owned))
    if not clauses:
        raise PlanError("A test suite has an empty filter; refusing to create an empty suite.")
    return "|".join(clauses)


def make_suite(suite_id: str, title: str, kind: str, project: str, configuration: str,
               entries: list[dict], all_methods_by_class: dict[str, set[str]],
               required_env: list[str] | None = None,
               requires_container: bool = False) -> dict:
    if not entries:
        raise PlanError(f"Suite {suite_id} has no tests.")
    displays = sorted(entry["display"] for entry in entries)
    methods = sorted({entry["method_key"] for entry in entries})
    classes = sorted({entry["class_fqn"] for entry in entries})
    return {
        "id": suite_id,
        "title": title,
        "kind": kind,
        "project": project,
        "configuration": configuration,
        "assembly": PROJECTS[project]["assembly"].format(configuration=configuration),
        "filter": build_filter(entries, all_methods_by_class),
        "expected": displays,
        "expectedCases": len(displays),
        "expectedMethods": len(methods),
        "expectedClasses": len(classes),
        "methods": methods,
        "classes": classes,
        "requiredEnv": sorted(required_env or []),
        "requiresContainer": requires_container,
        "allowedSkips": [],
    }


def build_plan(repo_root: Path, configuration: str, discovered: dict[str, list[str]],
               postgres_shards: int = DEFAULT_POSTGRES_SHARDS, run_token: str | None = None) -> dict:
    if postgres_shards < 1:
        raise PlanError("PostgreSQL shard count must be at least 1.")
    for project_key, names in discovered.items():
        prefix = PROJECTS[project_key]["namespace"]
        for name in names:
            if not name.startswith(prefix):
                raise PlanError(f"{name} does not belong to project {project_key}")

    service_parsed = [split_display_name(name) for name in discovered["service"]]
    domain_parsed = [split_display_name(name) for name in discovered["domain"]]
    classifications, _ = classify_service_classes(repo_root, discovered["service"])

    all_service_methods: dict[str, set[str]] = collections.defaultdict(set)
    for entry in service_parsed:
        all_service_methods[entry["class_fqn"]].add(entry["method_key"])
    all_domain_methods: dict[str, set[str]] = collections.defaultdict(set)
    for entry in domain_parsed:
        all_domain_methods[entry["class_fqn"]].add(entry["method_key"])

    domain_entries = domain_parsed
    domain_classes = sorted({entry["class_fqn"] for entry in domain_entries})
    domain_clean_methods = {cls: all_domain_methods[cls] for cls in domain_classes}

    isolated_keys = set(FRESH_PROCESS_METHODS)
    discovered_service_methods = {entry["method_key"] for entry in service_parsed}
    missing_isolated = sorted(isolated_keys - discovered_service_methods)
    if missing_isolated:
        raise PlanError("Configured fresh-process tests were not discovered: " + ", ".join(missing_isolated))

    isolated_entries = [entry for entry in service_parsed if entry["method_key"] in isolated_keys]
    portable_entries: list[dict] = []
    postgres_by_class: dict[str, list[dict]] = collections.defaultdict(list)
    for entry in service_parsed:
        if entry["method_key"] in isolated_keys:
            continue
        info = classifications[entry["class_fqn"]]
        if info["dependencies"]:
            postgres_by_class[entry["class_fqn"]].append(entry)
        else:
            portable_entries.append(entry)

    suites: list[dict] = []
    suites.append(make_suite("domain", "Domain", "domain", "domain", configuration,
                             domain_entries, domain_clean_methods))
    suites.append(make_suite("service-fresh-process", "Service fresh process", "service", "service",
                             configuration, isolated_entries, all_service_methods))
    suites.append(make_suite("service-portable", "Service without PostgreSQL", "service", "service",
                             configuration, portable_entries, all_service_methods))

    backup_classes = sorted(cls for cls in postgres_by_class
                            if classifications[cls]["requiresContainer"])
    regular_classes = sorted(cls for cls in postgres_by_class if cls not in backup_classes)
    class_cases = {cls: len(entries) for cls, entries in postgres_by_class.items()}

    shard_count = min(postgres_shards, max(1, len(regular_classes)))
    shards: list[dict] = [{"classes": [], "cases": 0} for _ in range(shard_count)]
    for cls in sorted(regular_classes, key=lambda name: (-class_cases[name], name)):
        index = min(range(len(shards)), key=lambda i: (shards[i]["cases"], i))
        shards[index]["classes"].append(cls)
        shards[index]["cases"] += class_cases[cls]
    for index, shard in enumerate(shards):
        entries = [entry for cls in sorted(shard["classes"]) for entry in postgres_by_class[cls]]
        if not entries:
            continue
        required = sorted({env for cls in shard["classes"]
                           for env in classifications[cls]["requiredEnv"]})
        suites.append(make_suite(
            f"postgres-{index + 1}", f"PostgreSQL {index + 1}/{len(shards)}", "postgres", "service",
            configuration, entries, all_service_methods,
            required_env=required,
            requires_container=any(classifications[cls]["requiresContainer"] for cls in shard["classes"])))
    if backup_classes:
        entries = [entry for cls in backup_classes for entry in postgres_by_class[cls]]
        required = sorted({env for cls in backup_classes
                           for env in classifications[cls]["requiredEnv"]})
        suites.append(make_suite(
            "postgres-backup", "PostgreSQL backup/restore", "postgres", "service", configuration,
            entries, all_service_methods, required_env=required, requires_container=True))

    assigned = [name for suite in suites for name in suite["expected"]]
    expected_all = sorted(discovered["domain"] + discovered["service"])
    if collections.Counter(assigned) != collections.Counter(expected_all):
        raise PlanError("Plan does not partition all discovered tests exactly once.")
    method_owner: dict[str, str] = {}
    for suite in suites:
        for method in suite["methods"]:
            if method in method_owner:
                raise PlanError(f"Method {method} assigned to both {method_owner[method]} and {suite['id']}")
            method_owner[method] = suite["id"]

    artifacts = []
    for template in KEY_BUILD_ARTIFACTS:
        relative = template.format(configuration=configuration)
        path = repo_root / relative
        if not path.is_file():
            raise PlanError(f"Missing build artifact for plan verification: {relative}")
        artifacts.append({"path": relative, "sha256": sha256_file(path)})

    return {
        "schemaVersion": SCHEMA_VERSION,
        "runToken": run_token or uuid.uuid4().hex,
        "createdAt": iso(utc_now()),
        "configuration": configuration,
        "classifications": classifications,
        "buildArtifacts": artifacts,
        "suites": suites,
        "summary": {
            "domain": _summary(domain_parsed),
            "service": _summary(service_parsed),
            "servicePostgres": _summary([entry for entries in postgres_by_class.values() for entry in entries]),
            "servicePortable": _summary(portable_entries),
            "serviceIsolated": _summary(isolated_entries),
        },
    }


def _summary(entries: list[dict]) -> dict:
    return {
        "cases": len(entries),
        "methods": len({entry["method_key"] for entry in entries}),
        "classes": len({entry["class_fqn"] for entry in entries}),
    }


def write_json(path: Path, value: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def load_plan(path: Path) -> dict:
    if not path.is_file():
        raise VerifyError(f"Plan file is missing: {path}")
    try:
        plan = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise VerifyError(f"Plan file is unreadable or corrupt: {error}") from error
    validate_plan(plan)
    return plan


def validate_plan(plan: dict) -> None:
    if not isinstance(plan, dict):
        raise VerifyError("Plan must be a JSON object.")
    if plan.get("schemaVersion") != SCHEMA_VERSION:
        raise VerifyError(
            f"Unsupported plan schemaVersion {plan.get('schemaVersion')!r}; expected {SCHEMA_VERSION}. "
            "An old planner or stale plan cannot verify this run.")
    if not isinstance(plan.get("runToken"), str) or not plan["runToken"]:
        raise VerifyError("Plan is missing a run token.")
    try:
        parse_iso(plan.get("createdAt", ""))
    except ValueError as error:
        raise VerifyError(f"Plan createdAt is invalid: {error}") from error
    suites = plan.get("suites")
    if not isinstance(suites, list) or not suites:
        raise VerifyError("Plan contains no suites.")
    seen_ids = set()
    seen_methods = set()
    for suite in suites:
        suite_id = suite.get("id")
        if not isinstance(suite_id, str) or not suite_id or suite_id in seen_ids:
            raise VerifyError(f"Invalid or duplicate suite id in plan: {suite_id!r}")
        seen_ids.add(suite_id)
        expected = suite.get("expected")
        if not isinstance(expected, list) or not expected:
            raise VerifyError(f"Suite {suite_id} has an empty expected test list.")
        if suite.get("expectedCases") != len(expected):
            raise VerifyError(f"Suite {suite_id} expectedCases does not match its expected list.")
        methods = suite.get("methods")
        if not isinstance(methods, list) or not methods:
            raise VerifyError(f"Suite {suite_id} has no expected methods.")
        for method in methods:
            if method in seen_methods:
                raise VerifyError(f"Method {method} is listed in more than one suite.")
            seen_methods.add(method)
        if not isinstance(suite.get("filter"), str) or not suite["filter"]:
            raise VerifyError(f"Suite {suite_id} has no generated filter.")
    artifacts = plan.get("buildArtifacts")
    if not isinstance(artifacts, list) or not artifacts:
        raise VerifyError("Plan has no build artifact hashes.")
    for artifact in artifacts:
        if not isinstance(artifact.get("path"), str) or not isinstance(artifact.get("sha256"), str):
            raise VerifyError("Plan build artifact entry is malformed.")


def suite_by_id(plan: dict, suite_id: str) -> dict:
    for suite in plan["suites"]:
        if suite.get("id") == suite_id:
            return suite
    raise VerifyError(f"Suite {suite_id!r} is not in the plan.")


def verify_artifacts(plan: dict, repo_root: Path) -> None:
    for artifact in plan["buildArtifacts"]:
        path = repo_root / artifact["path"]
        if not path.is_file():
            raise VerifyError(f"Build artifact is missing: {artifact['path']}")
        actual = sha256_file(path)
        if actual != artifact["sha256"]:
            raise VerifyError(
                f"Build artifact mismatch for {artifact['path']}: the test run uses a different or stale "
                "build than the plan recorded.")


def _local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def parse_trx(path: Path) -> dict:
    if not path.is_file():
        raise VerifyError(f"Test report is missing: {path}")
    data = path.read_bytes()
    if not data.strip():
        raise VerifyError("Test report is empty.")
    try:
        text = data.decode("utf-8-sig")
    except UnicodeDecodeError as error:
        raise VerifyError("Test report is not valid UTF-8 XML.") from error
    if "<TestRun" not in text or "</TestRun>" not in text:
        raise VerifyError("Test report is truncated or not a TRX document.")
    try:
        root = ET.fromstring(text)
    except ET.ParseError as error:
        raise VerifyError(f"Test report XML is corrupt: {error}") from error
    if _local_name(root.tag) != "TestRun" or not root.attrib.get("id"):
        raise VerifyError("Test report lacks a TestRun root or run id.")

    times_node = None
    results_node = None
    counters_node = None
    summary_node = None
    for element in root:
        name = _local_name(element.tag)
        if name == "Times":
            times_node = element
        elif name == "Results":
            results_node = element
        elif name == "ResultSummary":
            summary_node = element
    if times_node is None:
        raise VerifyError("Test report has no Times element.")
    if summary_node is None:
        raise VerifyError("Test report has no ResultSummary element.")
    for element in summary_node.iter():
        if _local_name(element.tag) == "Counters":
            counters_node = element
            break
    if counters_node is None:
        raise VerifyError("Test report has no Counters element.")
    try:
        creation = parse_iso(times_node.attrib.get("creation", ""))
    except ValueError as error:
        raise VerifyError(f"Test report creation time is invalid: {error}") from error

    results: list[tuple[str, str]] = []
    execution_ids = set()
    if results_node is not None:
        for element in results_node:
            if _local_name(element.tag) != "UnitTestResult":
                continue
            test_name = element.attrib.get("testName")
            outcome = element.attrib.get("outcome")
            execution_id = element.attrib.get("executionId")
            if not test_name or not outcome or not element.attrib.get("testId"):
                raise VerifyError("Test report contains a malformed test result row.")
            if execution_id:
                if execution_id in execution_ids:
                    raise VerifyError("Test report repeats an execution id.")
                execution_ids.add(execution_id)
            results.append((test_name, outcome))

    def counter(name: str) -> int:
        raw = counters_node.attrib.get(name)
        if raw is None or not raw.isdigit():
            raise VerifyError(f"Test report counter {name} is missing or invalid.")
        return int(raw)

    total = counter("total")
    passed = counter("passed")
    failed = counter("failed")
    not_executed = counter("notExecuted")
    if total != len(results):
        raise VerifyError(
            f"Test report counters disagree with its results: counters.total={total}, rows={len(results)}.")
    if passed != sum(1 for _, outcome in results if outcome == "Passed"):
        raise VerifyError("Test report passed counter disagrees with passed rows.")
    if failed != sum(1 for _, outcome in results if outcome == "Failed"):
        raise VerifyError("Test report failed counter disagrees with failed rows.")
    other = sum(1 for _, outcome in results if outcome not in ("Passed", "Failed"))
    if not_executed != other:
        raise VerifyError("Test report notExecuted counter disagrees with skipped rows.")
    return {
        "run_id": root.attrib["id"],
        "creation": creation,
        "results": results,
        "counters": {
            "total": total, "passed": passed, "failed": failed, "notExecuted": not_executed,
        },
    }


def load_proof(proofs_dir: Path | None, suite_id: str, run_token: str) -> dict:
    if proofs_dir is None:
        raise VerifyError("No proofs directory is available for the required specialty suite.")
    path = proofs_dir / (suite_id + ".proof.json")
    if not path.is_file():
        raise VerifyError(f"Required specialty suite {suite_id} was not executed (missing proof {path.name}).")
    try:
        proof = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise VerifyError(f"Proof for specialty suite {suite_id} is corrupt: {error}") from error
    if proof.get("schemaVersion") != PROOF_SCHEMA_VERSION or proof.get("ok") is not True:
        raise VerifyError(f"Proof for specialty suite {suite_id} is invalid or not successful.")
    if proof.get("runToken") != run_token or proof.get("suite") != suite_id:
        raise VerifyError(f"Proof for specialty suite {suite_id} belongs to a different run.")
    return proof


def verify_suite_report(plan: dict, suite: dict, trx_path: Path, marker_path: Path | None = None,
                        repo_root: Path | None = None, proofs_dir: Path | None = None,
                        verified_not_before: datetime.datetime | None = None) -> dict:
    if repo_root is not None:
        verify_artifacts(plan, repo_root)
    trx = parse_trx(trx_path)
    creation = trx["creation"]
    plan_created = parse_iso(plan["createdAt"])
    now = utc_now()
    if creation < plan_created - datetime.timedelta(seconds=MAX_REPORT_SKEW_SECONDS):
        raise VerifyError(
            "Test report predates the plan; it is a stale report from an older run or build.")
    if creation > now + datetime.timedelta(minutes=10):
        raise VerifyError("Test report carries an implausible future creation time.")

    if marker_path is not None:
        if not marker_path.is_file():
            raise VerifyError(f"Run marker is missing: {marker_path}")
        try:
            marker = json.loads(marker_path.read_text(encoding="utf-8"))
        except (OSError, ValueError) as error:
            raise VerifyError(f"Run marker is corrupt: {error}") from error
        if marker.get("runToken") != plan["runToken"] or marker.get("suite") != suite["id"]:
            raise VerifyError("Run marker does not belong to this plan run and suite.")
        try:
            marker_time = parse_iso(marker.get("createdAt", ""))
        except ValueError as error:
            raise VerifyError(f"Run marker time is invalid: {error}") from error
        if trx_path.stat().st_mtime < marker_time.timestamp() - MARKER_SKEW_SECONDS:
            raise VerifyError("Test report file is older than the marker; refusing a stale report.")
        if creation < marker_time - datetime.timedelta(seconds=MARKER_SKEW_SECONDS):
            raise VerifyError("Test report creation predates this execution; refusing a stale report.")

    if verified_not_before is not None and verified_not_before < creation - datetime.timedelta(seconds=MAX_REPORT_SKEW_SECONDS):
        raise VerifyError("Verification proof predates the test report.")

    expected = collections.Counter(suite["expected"])
    actual = collections.Counter(name for name, _ in trx["results"])
    missing = expected - actual
    extra = actual - expected
    if missing or extra:
        details = []
        if missing:
            details.append("missing " + str(sum(missing.values())) + " (" +
                           ", ".join(f"{name} x{count}" for name, count in list(missing.items())[:5]) + ")")
        duplicated = {name: count for name, count in extra.items() if name in expected}
        unexpected = {name: count for name, count in extra.items() if name not in expected}
        if duplicated:
            details.append("duplicate " + str(sum(duplicated.values())) + " (" +
                           ", ".join(f"{name} x{count}" for name, count in list(duplicated.items())[:5]) + ")")
        if unexpected:
            details.append("unexpected " + str(sum(unexpected.values())) + " (" +
                           ", ".join(f"{name} x{count}" for name, count in list(unexpected.items())[:5]) + ")")
        raise VerifyError("Expected/executed test sets differ: " + "; ".join(details))

    failures = [name for name, outcome in trx["results"] if outcome == "Failed"]
    if failures:
        raise VerifyError("Failed tests: " + ", ".join(failures[:10]))

    allowed_skips = {entry["test"]: entry for entry in suite.get("allowedSkips", [])}
    skipped = [(name, outcome) for name, outcome in trx["results"] if outcome not in ("Passed", "Failed")]
    unexpected_skips = [(name, outcome) for name, outcome in skipped if name not in allowed_skips]
    if unexpected_skips:
        raise VerifyError("Unexpected skipped/not executed tests: " +
                          ", ".join(f"{name} ({outcome})" for name, outcome in unexpected_skips[:10]))
    for name, _outcome in skipped:
        requirement = allowed_skips[name].get("requiresSuite")
        if requirement:
            load_proof(proofs_dir, requirement, plan["runToken"])
    return {
        "suite": suite["id"],
        "cases": len(trx["results"]),
        "passed": trx["counters"]["passed"],
        "skipped": len(skipped),
        "methods": len(suite["methods"]),
        "classes": len(suite["classes"]),
        "creation": iso(creation),
    }


def write_marker(results_dir: Path, plan: dict, suite_id: str) -> Path:
    marker_path = results_dir / ("marker-" + suite_id + ".json")
    write_json(marker_path, {
        "runToken": plan["runToken"],
        "suite": suite_id,
        "createdAt": iso(utc_now()),
    })
    return marker_path


def write_proof(results_dir: Path, plan: dict, suite: dict, trx_path: Path) -> Path:
    proofs_dir = results_dir / "proofs"
    proofs_dir.mkdir(parents=True, exist_ok=True)
    proof_path = proofs_dir / (suite["id"] + ".proof.json")
    write_json(proof_path, {
        "schemaVersion": PROOF_SCHEMA_VERSION,
        "runToken": plan["runToken"],
        "suite": suite["id"],
        "ok": True,
        "trx": trx_path.name,
        "trxSha256": sha256_file(trx_path),
        "expectedCases": suite["expectedCases"],
        "verifiedAt": iso(utc_now()),
    })
    return proof_path


def command_plan(args: argparse.Namespace) -> int:
    repo_root = Path(args.repo_root).resolve()
    discovered = {
        "domain": discover_tests(repo_root, "domain", args.configuration),
        "service": discover_tests(repo_root, "service", args.configuration),
    }
    token = (os.environ.get("GITHUB_RUN_ID", "local") + "-" +
             os.environ.get("GITHUB_RUN_ATTEMPT", "0") + "-" + uuid.uuid4().hex[:12])
    plan = build_plan(repo_root, args.configuration, discovered, args.postgres_shards, token)
    output = Path(args.output)
    if not output.is_absolute():
        output = repo_root / output
    write_json(output, plan)
    postgres = [{"id": suite["id"], "title": suite["title"]}
                for suite in plan["suites"] if suite["kind"] == "postgres"]
    summary = plan["summary"]
    print(f"Discovered domain: {summary['domain']['cases']} cases / {summary['domain']['methods']} methods / "
          f"{summary['domain']['classes']} classes")
    print(f"Discovered service: {summary['service']['cases']} cases / {summary['service']['methods']} methods / "
          f"{summary['service']['classes']} classes")
    print(f"Classified service PostgreSQL: {summary['servicePostgres']['cases']} cases / "
          f"{summary['servicePostgres']['methods']} methods / {summary['servicePostgres']['classes']} classes")
    print(f"Classified service portable: {summary['servicePortable']['cases']} cases / "
          f"{summary['servicePortable']['methods']} methods / {summary['servicePortable']['classes']} classes")
    for suite in plan["suites"]:
        env_note = (" env=" + ",".join(suite["requiredEnv"])) if suite["requiredEnv"] else ""
        print(f"Suite {suite['id']}: {suite['expectedCases']} cases / {suite['expectedMethods']} methods / "
              f"{suite['expectedClasses']} classes{env_note}")
    print(f"Wrote plan: {output}")
    if args.github_output:
        with open(args.github_output, "a", encoding="utf-8") as stream:
            stream.write("postgres-suites=" + json.dumps(postgres, separators=(",", ":")) + "\n")
    return 0


def command_run_suite(args: argparse.Namespace) -> int:
    repo_root = Path(args.repo_root).resolve()
    plan = load_plan(Path(args.plan))
    suite = suite_by_id(plan, args.suite)
    verify_artifacts(plan, repo_root)
    missing_env = [name for name in suite.get("requiredEnv", []) if not os.environ.get(name)]
    if missing_env:
        print("BLOCKED suite " + suite["id"] + " is missing required environment: " + ", ".join(missing_env),
              file=sys.stderr)
        return 2
    results_dir = Path(args.results_dir)
    if not results_dir.is_absolute():
        results_dir = repo_root / results_dir
    results_dir.mkdir(parents=True, exist_ok=True)
    proofs_dir = results_dir / "proofs"
    marker_path = write_marker(results_dir, plan, suite["id"])
    assembly = repo_root / suite["assembly"]
    if not assembly.is_file():
        print("BLOCKED missing built test assembly: " + str(assembly), file=sys.stderr)
        return 2
    trx_path = results_dir / (suite["id"] + ".trx")
    command = [
        args.dotnet,
        "vstest",
        str(assembly),
        "--TestCaseFilter:" + suite["filter"],
        "--logger:trx;LogFileName=" + suite["id"] + ".trx",
        "--ResultsDirectory:" + str(results_dir),
    ]
    print("Running suite " + suite["id"] + f" ({suite['expectedCases']} expected cases, "
          f"{suite['expectedMethods']} methods, {suite['expectedClasses']} classes)")
    process = run_command(command, cwd=repo_root, capture=False)
    verification_error: str | None = None
    try:
        summary = verify_suite_report(plan, suite, trx_path, marker_path, repo_root, proofs_dir)
        write_proof(results_dir, plan, suite, trx_path)
    except VerifyError as error:
        verification_error = str(error)
        summary = None
    if process.returncode != 0 or verification_error is not None:
        if verification_error:
            print("VERIFY FAILED suite " + suite["id"] + ": " + verification_error, file=sys.stderr)
        if process.returncode != 0:
            print("Test command exited with code " + str(process.returncode), file=sys.stderr)
        return 1
    print(f"VERIFIED suite {summary['suite']}: {summary['cases']} passed, {summary['methods']} methods, "
          f"{summary['classes']} classes, {summary['skipped']} skipped")
    return 0


def command_verify(args: argparse.Namespace) -> int:
    repo_root = Path(args.repo_root).resolve()
    plan = load_plan(Path(args.plan))
    suite = suite_by_id(plan, args.suite)
    trx_path = Path(args.trx)
    marker_path = Path(args.marker) if args.marker else None
    proofs_dir = Path(args.proofs_dir) if args.proofs_dir else None
    try:
        summary = verify_suite_report(plan, suite, trx_path, marker_path, repo_root, proofs_dir)
    except VerifyError as error:
        print("VERIFY FAILED suite " + suite["id"] + ": " + str(error), file=sys.stderr)
        return 1
    print(f"VERIFIED suite {summary['suite']}: {summary['cases']} passed, {summary['methods']} methods, "
          f"{summary['skipped']} skipped")
    return 0


def verify_run(plan: dict, results_dir: Path, repo_root: Path | None = None) -> dict[str, dict]:
    validate_plan(plan)
    if not results_dir.is_dir():
        raise VerifyError("Results directory is missing: " + str(results_dir))
    plan_suites = {suite["id"]: suite for suite in plan["suites"]}
    missing: list[str] = []
    proofs_dir = results_dir / "proofs"
    parsed_reports: dict[str, dict] = {}
    if repo_root is not None:
        verify_artifacts(plan, repo_root)
    found_trx = sorted(path.name for path in results_dir.glob("*.trx"))
    expected_trx = {suite_id + ".trx" for suite_id in plan_suites}
    unexpected_trx = [name for name in found_trx if name not in expected_trx]
    if unexpected_trx:
        raise VerifyError("Unexpected test reports not present in the plan: " + ", ".join(unexpected_trx))
    for suite_id, suite in plan_suites.items():
        trx_path = results_dir / (suite_id + ".trx")
        if not trx_path.is_file():
            missing.append(suite_id)
            continue
        proof = load_proof(proofs_dir, suite_id, plan["runToken"])
        if proof.get("trxSha256") != sha256_file(trx_path):
            raise VerifyError(f"Report {suite_id}.trx does not match its verification proof hash.")
        try:
            proof_time = parse_iso(proof.get("verifiedAt", ""))
        except ValueError as error:
            raise VerifyError(f"Proof time for {suite_id} is invalid: {error}") from error
        if proof_time < parse_iso(plan["createdAt"]) - datetime.timedelta(seconds=MAX_REPORT_SKEW_SECONDS):
            raise VerifyError(f"Proof for {suite_id} predates the plan run.")
        parsed_reports[suite_id] = verify_suite_report(
            plan, suite, trx_path, None, None, proofs_dir, proof_time)
    if missing:
        raise VerifyError("Missing shard/test suite reports: " + ", ".join(sorted(missing)))
    return parsed_reports


def command_verify_run(args: argparse.Namespace) -> int:
    repo_root = Path(args.repo_root).resolve() if args.repo_root else None
    plan_path = Path(args.plan)
    plan = load_plan(plan_path)
    results_dir = Path(args.results_dir)
    if not results_dir.is_absolute():
        results_dir = repo_root / results_dir if repo_root else results_dir.resolve()
    try:
        parsed_reports = verify_run(plan, results_dir, repo_root)
    except VerifyError as error:
        print("VERIFY RUN FAILED: " + str(error), file=sys.stderr)
        return 1
    total_cases = sum(summary["cases"] for summary in parsed_reports.values())
    total_methods = sum(summary["methods"] for summary in parsed_reports.values())
    print(f"VERIFIED RUN: {len(parsed_reports)} suites, {total_cases} cases, {total_methods} methods, "
          f"token {plan['runToken'][:12]}...")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)

    plan = sub.add_parser("plan", help="Discover tests and generate the run plan")
    plan.add_argument("--repo-root", default=".")
    plan.add_argument("--configuration", default="Release")
    plan.add_argument("--postgres-shards", type=int, default=DEFAULT_POSTGRES_SHARDS)
    plan.add_argument("--output", required=True)
    plan.add_argument("--github-output")
    plan.set_defaults(func=command_plan)

    run = sub.add_parser("run-suite", help="Run one planned suite with dotnet vstest and verify its TRX")
    run.add_argument("--plan", required=True)
    run.add_argument("--suite", required=True)
    run.add_argument("--results-dir", required=True)
    run.add_argument("--repo-root", default=".")
    run.add_argument("--dotnet", default="dotnet")
    run.set_defaults(func=command_run_suite)

    verify = sub.add_parser("verify", help="Verify one TRX report against a plan suite")
    verify.add_argument("--plan", required=True)
    verify.add_argument("--suite", required=True)
    verify.add_argument("--trx", required=True)
    verify.add_argument("--marker")
    verify.add_argument("--repo-root", default=".")
    verify.add_argument("--proofs-dir")
    verify.set_defaults(func=command_verify)

    verify_run = sub.add_parser("verify-run", help="Verify all suite reports and proofs for a run")
    verify_run.add_argument("--plan", required=True)
    verify_run.add_argument("--results-dir", required=True)
    verify_run.add_argument("--repo-root")
    verify_run.set_defaults(func=command_verify_run)
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    try:
        return args.func(args)
    except PlanError as error:
        print("PLAN FAILED: " + str(error), file=sys.stderr)
        return 1
    except VerifyError as error:
        print("VERIFY FAILED: " + str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
