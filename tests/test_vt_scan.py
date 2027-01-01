# SPDX-License-Identifier: Apache-2.0

"""Unit tests for tools/vt_scan.py (standard library only)."""

import hashlib
import importlib.util
import io
import json
import os
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("vt_scan", ROOT / "tools" / "vt_scan.py")
vt_scan = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(vt_scan)

ARTIFACT_BYTES = b"NetDiscTray release artifact\n"
ARTIFACT_SHA = hashlib.sha256(ARTIFACT_BYTES).hexdigest()


def counts_for(results):
    counts = {}
    for value in results.values():
        category = value["category"]
        counts[category] = counts.get(category, 0) + 1
    return counts


def make_document(results, stats=None, data_id=None):
    if stats is None:
        stats = counts_for(results)
    return {
        "data": {
            "id": ARTIFACT_SHA.upper() if data_id is None else data_id,
            "attributes": {
                "last_analysis_results": results,
                "last_analysis_stats": stats,
            },
        }
    }


class VtScanTestCase(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.artifact = self.root / "NetDiscTray.exe"
        self.artifact.write_bytes(ARTIFACT_BYTES)
        self.json_path = self.root / "vt-report.json"
        self.summary_path = self.root / "summary.md"
        self.allowlist_path = self.root / "allowlist.json"
        self.write_allowlist({"engines": []})

    def write_allowlist(self, document):
        self.allowlist_path.write_text(json.dumps(document), encoding="utf-8")

    def run_scan(self, document, upload=False, api_key="test-key"):
        args = [
            str(self.artifact),
            "--allowlist",
            str(self.allowlist_path),
            "--json",
            str(self.json_path),
            "--summary",
            str(self.summary_path),
        ]
        if upload:
            args.append("--upload")
        stdout = io.StringIO()
        stderr = io.StringIO()
        with mock.patch.dict(os.environ, {"VT_API_KEY": api_key}):
            with mock.patch.object(vt_scan, "request_json", return_value=document):
                with redirect_stdout(stdout), redirect_stderr(stderr):
                    code = vt_scan.main(args)
        report = None
        if self.json_path.exists():
            report = json.loads(self.json_path.read_text(encoding="utf-8"))
        summary = None
        if self.summary_path.exists():
            summary = self.summary_path.read_text(encoding="utf-8")
        return code, report, summary, stdout.getvalue(), stderr.getvalue()

    def assert_invalid(self, code, report, needle):
        self.assertEqual(1, code)
        self.assertIsNotNone(report)
        self.assertEqual("fail", report["result"])
        self.assertTrue(
            any(needle in problem for problem in report["invalid"]),
            "expected {0!r} in {1!r}".format(needle, report["invalid"]),
        )


class VtScanTests(VtScanTestCase):
    def test_clean_report_passes_with_case_insensitive_id(self):
        results = {
            "EngineA": {"category": "undetected", "result": None},
            "EngineB": {"category": "harmless", "result": None},
        }
        code, report, summary, stdout, _ = self.run_scan(make_document(results))

        self.assertEqual(0, code)
        self.assertEqual("pass", report["result"])
        self.assertEqual([], report["invalid"])
        self.assertEqual([], report["unexpected"])
        self.assertEqual(1, report["stats"]["undetected"])
        self.assertEqual(1, report["stats"]["harmless"])
        self.assertEqual(0, report["stats"]["timeout"])
        self.assertIn("PASS", summary)
        self.assertIn("result: PASS", stdout)

    def test_missing_results_fails_closed(self):
        document = {"data": {"id": ARTIFACT_SHA, "attributes": {"last_analysis_stats": {}}}}

        code, report, summary, _, _ = self.run_scan(document)

        self.assert_invalid(code, report, "results_missing_or_empty")
        self.assertIn("Invalid report", summary)

    def test_empty_results_fails_closed(self):
        code, report, _, _, _ = self.run_scan(make_document({}, stats={}))

        self.assert_invalid(code, report, "results_missing_or_empty")

    def test_non_dict_result_entry_is_invalid(self):
        results = {"EngineA": "undetected"}
        code, report, _, _, _ = self.run_scan(make_document(results, stats={"undetected": 1}))

        self.assert_invalid(code, report, "result_not_object:EngineA")

    def test_unknown_category_is_invalid(self):
        results = {"EngineA": {"category": "weird", "result": "x"}}
        code, report, _, _, _ = self.run_scan(make_document(results, stats={}))

        self.assert_invalid(code, report, "unknown_category:EngineA:weird")
        self.assertEqual([], report["unexpected"])

    def test_stats_mismatch_fails_closed(self):
        results = {"EngineA": {"category": "undetected", "result": None}}
        code, report, _, _, _ = self.run_scan(
            make_document(results, stats={"undetected": 2})
        )

        self.assert_invalid(code, report, "stats_mismatch:undetected:reported=2,counted=1")

    def test_stats_unknown_key_fails_closed(self):
        results = {"EngineA": {"category": "undetected", "result": None}}
        code, report, _, _, _ = self.run_scan(
            make_document(results, stats={"undetected": 1, "bogus": 0})
        )

        self.assert_invalid(code, report, "unknown_stats_key:bogus")

    def test_stats_invalid_value_fails_closed(self):
        results = {"EngineA": {"category": "undetected", "result": None}}
        for bad in (-1, True, "1"):
            with self.subTest(value=bad):
                if self.json_path.exists():
                    self.json_path.unlink()
                if self.summary_path.exists():
                    self.summary_path.unlink()
                code, report, _, _, _ = self.run_scan(
                    make_document(
                        results,
                        stats={"undetected": 1, "harmless": bad},
                    )
                )
                self.assert_invalid(code, report, "invalid_stats_value:harmless")

    def test_data_id_mismatch_fails_closed(self):
        results = {"EngineA": {"category": "undetected", "result": None}}
        code, report, _, _, _ = self.run_scan(
            make_document(results, data_id="0" * 64)
        )

        self.assert_invalid(code, report, "data_id_mismatch")

    def test_response_without_data_or_attributes_fails_closed(self):
        for document in ([], {}, {"data": {}}, {"data": {"id": ARTIFACT_SHA}}):
            with self.subTest(document=document):
                if self.json_path.exists():
                    self.json_path.unlink()
                if self.summary_path.exists():
                    self.summary_path.unlink()
                code, report, _, _, _ = self.run_scan(document)
                self.assertEqual(1, code)
                self.assertEqual("fail", report["result"])

    def test_allowlisted_detection_passes(self):
        self.write_allowlist(
            {
                "engines": [
                    {
                        "engine": "TestAV",
                        "names": ["TestAV", "Test Alias"],
                        "categories": ["malicious", "suspicious"],
                        "reason": "known false positive in the test fixture",
                    }
                ]
            }
        )
        results = {"Test Alias": {"category": "malicious", "result": "Trojan.Test"}}
        code, report, summary, _, _ = self.run_scan(make_document(results))

        self.assertEqual(0, code)
        self.assertEqual("pass", report["result"])
        self.assertEqual(1, len(report["allowed"]))
        self.assertEqual("TestAV", report["allowed"][0]["allowlist_engine"])
        self.assertIn("Allowlisted detections", summary)

    def test_allowlist_match_requires_both_engine_and_category(self):
        self.write_allowlist(
            {
                "engines": [
                    {
                        "engine": "TestAV",
                        "names": ["TestAV"],
                        "categories": ["malicious"],
                        "reason": "only malicious is accepted",
                    }
                ]
            }
        )
        results = {"TestAV": {"category": "suspicious", "result": "Heur.Suspicious"}}
        code, report, _, _, _ = self.run_scan(make_document(results))

        self.assertEqual(2, code)
        self.assertEqual("fail", report["result"])
        self.assertEqual([], report["allowed"])
        self.assertEqual(1, len(report["unexpected"]))

    def test_unallowlisted_detections_fail(self):
        for category in ("malicious", "suspicious"):
            with self.subTest(category=category):
                if self.json_path.exists():
                    self.json_path.unlink()
                results = {"BadAV": {"category": category, "result": "Bad.Detect"}}
                code, report, _, stdout, _ = self.run_scan(make_document(results))
                self.assertEqual(2, code)
                self.assertEqual("fail", report["result"])
                self.assertEqual(1, len(report["unexpected"]))
                self.assertIn("UNEXPECTED: BadAV", stdout)

    def test_non_detection_categories_pass(self):
        results = {
            "E1": {"category": "timeout", "result": None},
            "E2": {"category": "confirmed-timeout", "result": None},
            "E3": {"category": "failure", "result": None},
            "E4": {"category": "type-unsupported", "result": None},
            "E5": {"category": "undetected", "result": None},
            "E6": {"category": "harmless", "result": None},
        }
        code, report, summary, _, _ = self.run_scan(make_document(results))

        self.assertEqual(0, code)
        self.assertEqual("pass", report["result"])
        self.assertEqual([], report["unexpected"])
        self.assertEqual([], report["invalid"])
        self.assertEqual(1, report["stats"]["timeout"])
        self.assertEqual(1, report["stats"]["confirmed-timeout"])
        self.assertEqual(1, report["stats"]["failure"])
        self.assertEqual(1, report["stats"]["type-unsupported"])
        self.assertIn("timeout=1", summary)
        self.assertIn("type-unsupported=1", summary)

    def test_missing_stats_key_counts_as_zero_and_mismatch_fails(self):
        results = {"EngineA": {"category": "timeout", "result": None}}
        code, report, _, _, _ = self.run_scan(
            make_document(results, stats={"undetected": 1})
        )

        self.assert_invalid(
            code, report, "stats_mismatch:timeout:reported=0,counted=1"
        )

    def test_invalid_allowlists_are_rejected(self):
        cases = [
            "not json",
            "[]",
            "{}",
            '{"engines": "x"}',
            '{"engines": [{}]}',
            '{"engines": [{"names": [], "categories": ["malicious"]}]}',
            '{"engines": [{"names": ["A"], "categories": ["clean"]}]}',
            '{"engines": [{"names": [1], "categories": ["malicious"]}]}',
            '{"engines": [{"names": ["A"], "categories": "malicious"}]}',
            '{"engines": [{"names": ["A"], "categories": ["malicious"], "reason": 5}]}',
        ]
        for index, text in enumerate(cases):
            with self.subTest(case=index):
                path = self.root / "bad-allowlist-{0}.json".format(index)
                path.write_text(text, encoding="utf-8")
                with self.assertRaises(RuntimeError):
                    vt_scan.load_allowlist(path)

    def test_summary_escapes_pipes_and_newlines(self):
        report = {
            "artifact": "a|b.exe",
            "sha256": "0" * 64,
            "link": "https://www.virustotal.com/gui/file/" + "0" * 64,
            "source": "existing",
            "stats": {key: 0 for key in vt_scan.STAT_KEYS},
            "invalid": ["bad\nreason"],
            "allowed": [
                {
                    "engine": "Ev|il",
                    "category": "malicious",
                    "result": "Bad\nLine",
                    "allowlist_engine": "Ev|il",
                    "allowlist_reason": "why|now",
                }
            ],
            "unexpected": [
                {
                    "engine": "Oth|er",
                    "category": "suspicious",
                    "result": "x\r\ny",
                }
            ],
            "result": "fail",
        }

        text = vt_scan.render_summary(report)

        self.assertIn("| Ev\\|il | malicious | Bad<br>Line | Ev\\|il | why\\|now |", text)
        self.assertIn("| Oth\\|er | suspicious | x<br>y |", text)
        self.assertIn("- bad<br>reason", text)

    def test_missing_api_key_fails(self):
        code, report, _, _, stderr = self.run_scan(
            make_document({"A": {"category": "undetected", "result": None}}),
            api_key="   ",
        )

        self.assertEqual(1, code)
        self.assertIsNone(report)
        self.assertIn("VT_API_KEY is not set", stderr)

    def test_missing_artifact_fails(self):
        stdout = io.StringIO()
        stderr = io.StringIO()
        args = [str(self.root / "missing.exe")]
        with mock.patch.dict(os.environ, {"VT_API_KEY": "test-key"}):
            with redirect_stdout(stdout), redirect_stderr(stderr):
                code = vt_scan.main(args)

        self.assertEqual(1, code)
        self.assertIn("Artifact not found", stderr.getvalue())

    def test_missing_report_without_upload_returns_three(self):
        stdout = io.StringIO()
        stderr = io.StringIO()
        args = [
            str(self.artifact),
            "--allowlist",
            str(self.allowlist_path),
        ]
        with mock.patch.dict(os.environ, {"VT_API_KEY": "test-key"}):
            with mock.patch.object(vt_scan, "request_json", return_value=None):
                with redirect_stdout(stdout), redirect_stderr(stderr):
                    code = vt_scan.main(args)

        self.assertEqual(3, code)
        self.assertIn("rerun with --upload", stderr.getvalue())

    def test_upload_flow_uses_the_uploaded_report(self):
        results = {"EngineA": {"category": "undetected", "result": None}}
        document = make_document(results)
        calls = []

        def fake_request_json(url, api_key, body=None, content_type=None):
            calls.append(url)
            if len(calls) == 1:
                return None
            if url.endswith("/files") and body is not None:
                return {"data": {"id": "analysis-1"}}
            if "/analyses/" in url:
                return {"data": {"attributes": {"status": "completed"}}}
            return document

        args = [
            str(self.artifact),
            "--allowlist",
            str(self.allowlist_path),
            "--upload",
            "--json",
            str(self.json_path),
        ]
        stdout = io.StringIO()
        with mock.patch.dict(os.environ, {"VT_API_KEY": "test-key"}):
            with mock.patch.object(vt_scan, "request_json", side_effect=fake_request_json):
                with redirect_stdout(stdout):
                    code = vt_scan.main(args)

        self.assertEqual(0, code)
        report = json.loads(self.json_path.read_text(encoding="utf-8"))
        self.assertEqual("uploaded", report["source"])
        self.assertEqual("pass", report["result"])
        self.assertIn("uploading", stdout.getvalue())


if __name__ == "__main__":
    unittest.main()
