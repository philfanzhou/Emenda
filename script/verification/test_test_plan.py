#!/usr/bin/env python3
"""Counterexample tests for script/verification/test_plan.py.

Uses only temporary directories and synthetic TRX reports.  Each test proves a
specific omission or falsification is rejected while a complete, correct run is
accepted.
"""
from __future__ import annotations

import datetime
import json
import sys
import tempfile
import unittest
import uuid
from pathlib import Path
from xml.sax.saxutils import quoteattr

sys.path.insert(0, str(Path(__file__).resolve().parent))
import test_plan as tp  # noqa: E402

TRX_NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


def trx_xml(results, creation, counters=None, omit_closing=False):
    if counters is None:
        passed = sum(1 for _, outcome in results if outcome == "Passed")
        failed = sum(1 for _, outcome in results if outcome == "Failed")
        not_executed = len(results) - passed - failed
        counters = {"total": len(results), "executed": passed + failed, "passed": passed,
                    "failed": failed, "notExecuted": not_executed}
    rows = []
    for name, outcome in results:
        rows.append(
            '<UnitTestResult executionId="' + str(uuid.uuid4()) + '" testId="' + str(uuid.uuid4()) +
            '" testName=' + quoteattr(name) + ' outcome="' + outcome + '" />')
    instant = tp.iso(creation)
    counter_attr = " ".join(f'{key}="{value}"' for key, value in counters.items())
    closing = "" if omit_closing else "</TestRun>"
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<TestRun id="' + str(uuid.uuid4()) + '" name="synthetic" xmlns="' + TRX_NS + '">\n'
        '  <Times creation="' + instant + '" queuing="' + instant + '" start="' + instant +
        '" finish="' + instant + '" />\n'
        '  <Results>\n    ' + "\n    ".join(rows) + "\n  </Results>\n"
        '  <ResultSummary outcome="Completed">\n'
        '    <Counters ' + counter_attr + ' />\n'
        '  </ResultSummary>\n' + closing + "\n")


def write_trx(path: Path, results, creation=None, counters=None, omit_closing=False):
    creation = creation or tp.utc_now()
    path.write_text(trx_xml(results, creation, counters, omit_closing), encoding="utf-8")
    return path


class SyntheticRepo:
    def __init__(self, root: Path):
        self.root = root
        for template in tp.KEY_BUILD_ARTIFACTS:
            path = root / template.format(configuration="Release")
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"synthetic-build-" + template.encode())

    def plan(self, suites, created_at=None, run_token="run-token-1"):
        artifacts = []
        for template in tp.KEY_BUILD_ARTIFACTS:
            relative = template.format(configuration="Release")
            artifacts.append({"path": relative, "sha256": tp.sha256_file(self.root / relative)})
        return {
            "schemaVersion": tp.SCHEMA_VERSION,
            "runToken": run_token,
            "createdAt": tp.iso(created_at or (tp.utc_now() - datetime.timedelta(seconds=5))),
            "configuration": "Release",
            "classifications": {},
            "buildArtifacts": artifacts,
            "suites": suites,
        }


def suite(suite_id, expected, methods=None, allowed_skips=None, kind="service", project="service"):
    return {
        "id": suite_id,
        "title": suite_id,
        "kind": kind,
        "project": project,
        "configuration": "Release",
        "assembly": tp.PROJECTS[project]["assembly"].format(configuration="Release"),
        "filter": "FullyQualifiedName~" + (expected[0].split("(")[0].rsplit(".", 1)[0] + ".") if expected else "x",
        "expected": list(expected),
        "expectedCases": len(expected),
        "expectedMethods": len(methods or expected),
        "expectedClasses": 1,
        "methods": list(methods or expected),
        "classes": ["Emenda.Service.Tests.SyntheticTests"],
        "requiredEnv": [],
        "requiresContainer": False,
        "allowedSkips": list(allowed_skips or []),
    }


class VerifierCounterexampleTests(unittest.TestCase):
    def setUp(self):
        self._temp = tempfile.TemporaryDirectory()
        self.root = Path(self._temp.name)
        self.repo = SyntheticRepo(self.root)
        self.results = self.root / "results"
        self.results.mkdir()

    def tearDown(self):
        self._temp.cleanup()

    def write_marker(self, plan, suite_id, created_at=None):
        path = self.results / ("marker-" + suite_id + ".json")
        path.write_text(json.dumps({
            "runToken": plan["runToken"], "suite": suite_id,
            "createdAt": tp.iso(created_at or tp.utc_now()),
        }), encoding="utf-8")
        return path

    def write_proof(self, plan, suite_id, trx_path):
        proofs = self.results / "proofs"
        proofs.mkdir(exist_ok=True)
        (proofs / (suite_id + ".proof.json")).write_text(json.dumps({
            "schemaVersion": tp.PROOF_SCHEMA_VERSION, "runToken": plan["runToken"],
            "suite": suite_id, "ok": True, "trx": trx_path.name,
            "trxSha256": tp.sha256_file(trx_path), "expectedCases": 1,
            "verifiedAt": tp.iso(tp.utc_now()),
        }), encoding="utf-8")

    def assert_verify_error(self, fragment, action):
        with self.assertRaises(tp.VerifyError) as context:
            action()
        self.assertIn(fragment, str(context.exception), str(context.exception))
        return str(context.exception)

    # 1. A complete, correct result passes (parameterized cases are distinct names, not duplicates).
    def test_complete_correct_result_passes_including_parameterized_cases(self):
        expected = ["Emenda.Service.Tests.C.Method", "Emenda.Service.Tests.C.Method(a: 1)",
                    "Emenda.Service.Tests.C.Method(a: 2)"]
        plan = self.repo.plan([suite("a", expected, methods=["Emenda.Service.Tests.C.Method"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [(name, "Passed") for name in expected])
        summary = tp.verify_suite_report(plan, plan["suites"][0], trx, marker, self.root, self.results / "proofs")
        self.assertEqual(3, summary["cases"])
        self.assertEqual(1, summary["methods"])

    # 2. An empty report is rejected.
    def test_empty_report_file_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.Method"])])
        path = self.results / "a.trx"
        path.write_bytes(b"")
        self.assert_verify_error("empty", lambda: tp.parse_trx(path))

    # 3. A report with zero executed tests is rejected.
    def test_no_test_executed_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.Method"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [])
        self.assert_verify_error("missing 1", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))

    # 4. Missing one expected test is rejected.
    def test_missing_one_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A", "Emenda.Service.Tests.C.B"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [("Emenda.Service.Tests.C.A", "Passed")])
        self.assert_verify_error("missing 1", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))

    # 5. A duplicate result row is rejected.
    def test_duplicate_result_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A", "Emenda.Service.Tests.C.B"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [
            ("Emenda.Service.Tests.C.A", "Passed"),
            ("Emenda.Service.Tests.C.B", "Passed"),
            ("Emenda.Service.Tests.C.B", "Passed"),
        ])
        self.assert_verify_error("duplicate 1", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))

    # 6. Same total count but a different test object is rejected.
    def test_same_total_different_object_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A", "Emenda.Service.Tests.C.B"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [
            ("Emenda.Service.Tests.C.A", "Passed"),
            ("Emenda.Service.Tests.C.WRONG", "Passed"),
        ])
        error = self.assert_verify_error("Expected/executed test sets differ", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))
        self.assertIn("missing 1", error)
        self.assertIn("unexpected 1", error)

    # 7. Missing shard/suite report is rejected by the aggregate verifier.
    def test_missing_shard_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"]),
                               suite("b", ["Emenda.Service.Tests.C.B"])])
        trx_a = write_trx(self.results / "a.trx", [("Emenda.Service.Tests.C.A", "Passed")])
        trx_b = write_trx(self.results / "b.trx", [("Emenda.Service.Tests.C.B", "Passed")])
        self.write_proof(plan, "a", trx_a)
        self.write_proof(plan, "b", trx_b)
        (self.results / "b.trx").unlink()
        self.assert_verify_error("Missing shard", lambda: tp.verify_run(plan, self.results, None))

    # 8. Corrupt reports are rejected: truncated XML, counter mismatch, malformed row.
    def test_corrupted_report_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])])
        marker = self.write_marker(plan, "a")
        truncated = self.results / "truncated.trx"
        truncated.write_text(trx_xml([("Emenda.Service.Tests.C.A", "Passed")], tp.utc_now(), omit_closing=True),
                             encoding="utf-8")
        self.assert_verify_error("truncated", lambda: tp.parse_trx(truncated))
        mismatch = self.results / "mismatch.trx"
        write_trx(mismatch, [("Emenda.Service.Tests.C.A", "Passed")],
                  counters={"total": 2, "executed": 2, "passed": 2, "failed": 0, "notExecuted": 0})
        self.assert_verify_error("counters disagree", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], mismatch, marker, self.root))
        malformed = self.results / "malformed.trx"
        malformed.write_text(
            '<?xml version="1.0" encoding="utf-8"?><TestRun id="x" xmlns="' + TRX_NS + '">'
            '<Times creation="' + tp.iso(tp.utc_now()) + '" /><Results>'
            '<UnitTestResult testName="Emenda.Service.Tests.C.A" outcome="Passed" />'
            '</Results><ResultSummary><Counters total="1" passed="1" failed="0" notExecuted="0" />'
            '</ResultSummary></TestRun>', encoding="utf-8")
        self.assert_verify_error("malformed", lambda: tp.parse_trx(malformed))

    # 9. A failed test is rejected.
    def test_failed_test_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [("Emenda.Service.Tests.C.A", "Failed")])
        self.assert_verify_error("Failed tests", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))

    # 10. An unexpected skipped/not-executed test is rejected.
    def test_unexpected_skip_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [("Emenda.Service.Tests.C.A", "NotExecuted")])
        self.assert_verify_error("Unexpected skipped", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))

    # 11. Allowed skip passes only when the required specialty suite actually executed.
    def test_allowed_skip_requires_specialty_execution(self):
        main = suite("main", ["Emenda.Service.Tests.C.A"],
                     allowed_skips=[{"test": "Emenda.Service.Tests.C.A", "requiresSuite": "special"}])
        special = suite("special", ["Emenda.Service.Tests.C.S"])
        plan = self.repo.plan([main, special])
        marker = self.write_marker(plan, "main")
        main_trx = write_trx(self.results / "main.trx", [("Emenda.Service.Tests.C.A", "NotExecuted")])
        self.assert_verify_error("specialty suite special was not executed", lambda: tp.verify_suite_report(
            plan, main, main_trx, marker, self.root, self.results / "proofs"))
        special_trx = write_trx(self.results / "special.trx", [("Emenda.Service.Tests.C.S", "Passed")])
        self.write_proof(plan, "special", special_trx)
        summary = tp.verify_suite_report(plan, main, main_trx, marker, self.root, self.results / "proofs")
        self.assertEqual(1, summary["skipped"])
        # Aggregate verification passes when both suites and proofs exist, and fails without the specialty suite.
        self.write_proof(plan, "main", main_trx)
        reports = tp.verify_run(plan, self.results, None)
        self.assertEqual({"main", "special"}, set(reports))
        (self.results / "special.trx").unlink()
        self.assert_verify_error("Missing shard", lambda: tp.verify_run(plan, self.results, None))

    # 12. Old plan schema version cannot be verified.
    def test_old_plan_schema_version_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])])
        plan["schemaVersion"] = 0
        self.assert_verify_error("schemaVersion", lambda: tp.validate_plan(plan))

    # 13. Old/different build artifacts cannot masquerade as the planned build.
    def test_old_build_artifact_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [("Emenda.Service.Tests.C.A", "Passed")])
        artifact = self.root / tp.KEY_BUILD_ARTIFACTS[0].format(configuration="Release")
        artifact.write_bytes(b"older-build-artifact")
        self.assert_verify_error("Build artifact mismatch", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))

    # 14. Stale reports and tokens from another run are rejected.
    def test_stale_report_and_wrong_token_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])],
                              created_at=tp.utc_now() - datetime.timedelta(seconds=30))
        stale_trx = write_trx(self.results / "stale.trx", [("Emenda.Service.Tests.C.A", "Passed")],
                              creation=tp.utc_now() - datetime.timedelta(hours=1))
        self.assert_verify_error("predates the plan", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], stale_trx, None, self.root))
        # Creation after the plan but before this execution marker is also stale.
        marker = self.write_marker(plan, "a", created_at=tp.utc_now() - datetime.timedelta(seconds=5))
        older = write_trx(self.results / "older.trx", [("Emenda.Service.Tests.C.A", "Passed")],
                          creation=tp.utc_now() - datetime.timedelta(seconds=8))
        self.assert_verify_error("predates this execution", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], older, marker, self.root))
        wrong_marker = self.results / "wrong-marker.json"
        wrong_marker.write_text(json.dumps({
            "runToken": "other-run", "suite": "a", "createdAt": tp.iso(tp.utc_now()),
        }), encoding="utf-8")
        fresh = write_trx(self.results / "fresh.trx", [("Emenda.Service.Tests.C.A", "Passed")])
        self.assert_verify_error("does not belong", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], fresh, wrong_marker, self.root))

    # 15. A proof with another token or report hash is rejected by aggregate verification.
    def test_proof_token_or_trx_hash_mismatch_rejected(self):
        plan = self.repo.plan([suite("a", ["Emenda.Service.Tests.C.A"])])
        trx = write_trx(self.results / "a.trx", [("Emenda.Service.Tests.C.A", "Passed")])
        self.write_proof(plan, "a", trx)
        proof_path = self.results / "proofs" / "a.proof.json"
        proof = json.loads(proof_path.read_text(encoding="utf-8"))
        proof["trxSha256"] = "0" * 64
        proof_path.write_text(json.dumps(proof), encoding="utf-8")
        self.assert_verify_error("does not match its verification proof hash",
                                 lambda: tp.verify_run(plan, self.results, None))
        proof["trxSha256"] = tp.sha256_file(trx)
        proof["runToken"] = "another-run"
        proof_path.write_text(json.dumps(proof), encoding="utf-8")
        self.assert_verify_error("different run", lambda: tp.verify_run(plan, self.results, None))

    # 16. A newly added PostgreSQL test is automatically classified into a PostgreSQL shard.
    def test_new_postgres_test_is_automatically_partitioned(self):
        source_dir = self.root / "src/Tests/Emenda.Service.Tests"
        source_dir.mkdir(parents=True, exist_ok=True)
        (source_dir / "PortableTests.cs").write_text(
            "public sealed class PortableTests { [Fact] public void A() { } }", encoding="utf-8")
        (source_dir / "ExtractionImageTests.cs").write_text(
            "public sealed class ExtractionImageTests { [Fact] public void "
            "CrossPageCompositionFlattensTransparentRegionsOntoWhite() { } }", encoding="utf-8")
        discovered = {
            "domain": ["Emenda.Domain.Tests.DomainTests.D"],
            "service": ["Emenda.Service.Tests.PortableTests.A",
                        "Emenda.Service.Tests.ExtractionImageTests.CrossPageCompositionFlattensTransparentRegionsOntoWhite"],
        }
        plan = tp.build_plan(self.root, "Release", discovered, postgres_shards=2)
        self.assertEqual({"PortableTests"}, {s["classes"][0].split(".")[-1]
                                             for s in plan["suites"] if s["id"] == "service-portable"})
        (source_dir / "NewPgTests.cs").write_text(
            "public sealed class NewPgTests { [Fact] public async Task B() { "
            "await using var database = await PostgresTestDatabase.CreateAsync(); } }", encoding="utf-8")
        discovered["service"].append("Emenda.Service.Tests.NewPgTests.B")
        plan = tp.build_plan(self.root, "Release", discovered, postgres_shards=2)
        portable = next(s for s in plan["suites"] if s["id"] == "service-portable")
        postgres = next(s for s in plan["suites"] if s["id"].startswith("postgres-"))
        self.assertNotIn("Emenda.Service.Tests.NewPgTests.B", portable["expected"])
        self.assertIn("Emenda.Service.Tests.NewPgTests.B", postgres["expected"])
        self.assertIn("FullyQualifiedName~Emenda.Service.Tests.NewPgTests.", postgres["filter"])
        # A new method in the existing class is included by the regenerated plan and class filter.
        discovered["service"].append("Emenda.Service.Tests.NewPgTests.C")
        plan = tp.build_plan(self.root, "Release", discovered, postgres_shards=2)
        postgres = next(s for s in plan["suites"] if s["id"].startswith("postgres-"))
        self.assertIn("Emenda.Service.Tests.NewPgTests.C", postgres["expected"])
        self.assertTrue(any(m.endswith(".NewPgTests.C") for m in postgres["methods"]))

    # 17. An unmapped database connection variable blocks planning instead of silently skipping.
    def test_unknown_connection_env_blocks_plan(self):
        source_dir = self.root / "src/Tests/Emenda.Service.Tests"
        source_dir.mkdir(parents=True, exist_ok=True)
        (source_dir / "NewEnvTests.cs").write_text(
            'public sealed class NewEnvTests { [Fact] public void A() { var c = '
            'Environment.GetEnvironmentVariable("MISTAKE_NEW_TEST_CONNECTION"); } }', encoding="utf-8")
        discovered = {"domain": ["Emenda.Domain.Tests.DomainTests.D"],
                      "service": ["Emenda.Service.Tests.NewEnvTests.A"]}
        with self.assertRaises(tp.PlanError) as context:
            tp.build_plan(self.root, "Release", discovered, postgres_shards=2)
        self.assertIn("unsupported MISTAKE", str(context.exception))

    # 18. A discovered test class the planner cannot classify blocks planning.
    def test_unclassified_source_blocks_plan(self):
        source_dir = self.root / "src/Tests/Emenda.Service.Tests"
        source_dir.mkdir(parents=True, exist_ok=True)
        (source_dir / "KnownTests.cs").write_text(
            "public sealed class KnownTests { [Fact] public void A() { } }", encoding="utf-8")
        discovered = {"domain": ["Emenda.Domain.Tests.DomainTests.D"],
                      "service": ["Emenda.Service.Tests.KnownTests.A",
                                  "Emenda.Service.Tests.MissingTests.B"]}
        with self.assertRaises(tp.PlanError) as context:
            tp.build_plan(self.root, "Release", discovered, postgres_shards=2)
        self.assertIn("no source class declaration", str(context.exception))

    # 19. Parameterized cases with identical truncated display names keep their multiplicity.
    def test_parameterized_multiplicity_not_misjudged_as_duplicate(self):
        display = 'Emenda.Service.Tests.C.Method(json: "{\\"version\\":1,"··)'
        plan = self.repo.plan([suite("a", [display, display], methods=["Emenda.Service.Tests.C.Method"])])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", [(display, "Passed"), (display, "Passed")])
        summary = tp.verify_suite_report(plan, plan["suites"][0], trx, marker, self.root)
        self.assertEqual(2, summary["cases"])
        missing = write_trx(self.results / "missing.trx", [(display, "Passed")])
        self.assert_verify_error("missing 1", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], missing, marker, self.root))
        duplicated = write_trx(self.results / "dup.trx",
                               [(display, "Passed"), (display, "Passed"), (display, "Passed")])
        self.assert_verify_error("duplicate 1", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], duplicated, marker, self.root))

    # 20. Demonstrate that the former exit-code-only check accepted an incomplete report,
    #     while the new verifier rejects it.
    def test_legacy_exit_code_check_accepted_omission_then_fixed_checker_rejects(self):
        expected = ["Emenda.Service.Tests.C.A", "Emenda.Service.Tests.C.B"]

        def legacy_exit_code_accepts(rows):
            # Old CI relied on dotnet test --filter exiting 0 once the selected subset passed.
            return any(outcome == "Passed" for _, outcome in rows)

        incomplete_rows = [("Emenda.Service.Tests.C.A", "Passed")]
        self.assertTrue(legacy_exit_code_accepts(incomplete_rows))
        plan = self.repo.plan([suite("a", expected)])
        marker = self.write_marker(plan, "a")
        trx = write_trx(self.results / "a.trx", incomplete_rows)
        error = self.assert_verify_error("missing 1", lambda: tp.verify_suite_report(
            plan, plan["suites"][0], trx, marker, self.root))
        self.assertIn("Emenda.Service.Tests.C.B", error)


if __name__ == "__main__":
    unittest.main(verbosity=2)
