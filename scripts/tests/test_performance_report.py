import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

REPORT = Path(__file__).resolve().parents[1] / "performance-report.py"


class PerformanceReportTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def fixture(self, name, contents):
        path = self.root / name
        path.write_text(contents, encoding="utf-8")
        return path

    def report(self, *args):
        return subprocess.run([sys.executable, REPORT, *args], capture_output=True, text=True)

    def test_fps_can_improve_as_tail_latency_worsens(self):
        base = self.fixture("baseline.txt", "10\n" * 1000)
        candidate = self.fixture("candidate.txt", "7.5\n" * 980 + "45\n" * 20)
        result = self.report("frames", "--baseline", base, "--candidate", candidate)
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        self.assertGreater(report["delta_candidate_minus_baseline"]["fps"], 0)
        self.assertEqual(report["delta_candidate_minus_baseline"]["p99_ms"], 35)
        self.assertGreater(report["runs"]["candidate"][0]["hitches_per_minute"], 0)
        self.assertTrue(report["single_run_arm"])

    def test_bad_trace_refuses_without_partial_output(self):
        base = self.fixture("baseline.txt", "10\n")
        for bad in ("0", "-1", "nan", "inf", "wrong"):
            with self.subTest(bad=bad):
                candidate = self.fixture("candidate.txt", f"10\n{bad}\n")
                result = self.report("frames", "--baseline", base, "--candidate", candidate)
                self.assertEqual(result.returncode, 2)
                self.assertIn("candidate.txt:2", result.stderr)
                self.assertEqual(result.stdout, "")

    def test_custom_toml_false_overrides_true_and_debug_duplicates_are_reported(self):
        ini = self.fixture("FPInertia.ini", "[A]\nbDebugLogging=1\n[B]\nbDebugLogging=0\n")
        key = "bBSLightingShaderForceAlphaTest"
        base = self.fixture("EngineFixes.toml", f"[Fixes]\n{key}=true\n")
        custom = self.fixture("EngineFixesCustom.toml", f"[Fixes]\n{key}=false\n")
        result = self.report("skse", "--fp-inertia", ini, "--engine-fixes", base, "--engine-fixes-custom", custom)
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        self.assertEqual(report["fp_inertia_debug_logging"]["status"], "ambiguous")
        effective = report["engine_fixes_alpha_test"]["effective_in_supplied_files"]
        self.assertEqual(effective, {"file": str(custom), "value": False})

    def test_custom_without_key_preserves_base_and_missing_does_not_infer_default(self):
        base = self.fixture("EngineFixes.toml", "[Fixes]\nbBSLightingShaderForceAlphaTest=true\n")
        custom = self.fixture("EngineFixesCustom.toml", "[Fixes]\nOther=false\n")
        result = self.report("skse", "--engine-fixes", base, "--engine-fixes-custom", custom)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads(result.stdout)["engine_fixes_alpha_test"]["effective_in_supplied_files"],
                         {"file": str(base), "value": True})
        result = self.report("skse", "--engine-fixes-custom", custom)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone(json.loads(result.stdout)["engine_fixes_alpha_test"]["effective_in_supplied_files"])

    def test_fp_inertia_preserves_and_validates_quoted_values(self):
        for value, status in (('"true"', "on"), ('"true', "unrecognized")):
            with self.subTest(value=value):
                ini = self.fixture("FPInertia.ini", f"[General]\nbDebugLogging={value}\n")
                result = self.report("skse", "--fp-inertia", ini)
                self.assertEqual(result.returncode, 0, result.stderr)
                report = json.loads(result.stdout)["fp_inertia_debug_logging"]
                self.assertEqual(report["status"], status)
                self.assertEqual(report["entries"], [{"line": 2, "value": value}])
