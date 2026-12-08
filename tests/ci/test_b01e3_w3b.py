import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_b01e3_w3b import verify_browser_files


class BrowserFilesTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.folder = Path(self.temp.name)
        self.rows = []
        for tenant in ("tenant-a", "tenant-b"):
            for phase in ("sell", "resume"):
                name = phase + "-" + tenant
                row = {"tenant": tenant, "phase": phase, "status": "PASS"}
                self.rows.append(row)
                (self.folder / (name + ".json")).write_text(json.dumps(row), encoding="utf-8")
                (self.folder / name).mkdir()
                (self.folder / name / "junit.xml").write_text(
                    '<testsuites><testsuite><testcase name="W3B actual cash sale"/></testsuite></testsuites>', encoding="utf-8")

    def verify(self):
        verify_browser_files({"browsers": self.rows}, self.folder)

    def test_complete_raw_inventory(self):
        self.verify()

    def test_missing_raw_receipt(self):
        (self.folder / "sell-tenant-b.json").unlink()
        with self.assertRaises(SystemExit):
            self.verify()

    def test_summary_cannot_replace_raw(self):
        self.rows[0]["status"] = "INCOMPLETE_OR_FAILED"
        with self.assertRaises(SystemExit):
            self.verify()

    def test_failed_or_skipped_junit(self):
        for tag in ("failure", "error", "skipped"):
            with self.subTest(tag=tag):
                (self.folder / "resume-tenant-b" / "junit.xml").write_text(
                    '<testsuite><testcase name="W3B actual cash sale"><' + tag + '/></testcase></testsuite>', encoding="utf-8")
                with self.assertRaises(SystemExit):
                    self.verify()
