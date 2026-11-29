import copy
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_rel755c3_cell import verify_identity, verify, sql_bracket
from verify_dev_http_evidence import utc


class CellIdentityTests(unittest.TestCase):
    expected = dict(sourceHead="a"*40, baseSha="b"*40, checkout="c"*40, run="123", attempt="1",
                    scenario="D2", arm="instrumented", os="windows-2025")

    def row(self):
        return dict(self.expected, schema="REL755C3_CELL_V1", scope="NONOFFICIAL_DIAGNOSTIC_ONLY",
                    build=26100, policy="Win2025LocalDb17", imageVersion="20261123.321.1",
                    startedUtc="2026-11-29T01:00:00Z", endedUtc="2026-11-29T01:01:00Z",
                    bootstrapOutcome="failure", scenarioOutcome="skipped")

    def test_exact_identity_and_setup_failure_retained(self):
        row = self.row()
        verify_identity(row, self.expected)
        result = verify(Path("."), row, self.expected)
        self.assertEqual(result["status"], "BOOTSTRAP_NOT_READY")
        self.assertFalse(result["officialEligible"])

    def test_bracket_rejects_missing_truncated_and_gap(self):
        def sample(time, truncated=False):
            return dict(event="sample", utc="2026-11-29T01:00:" + time + "Z", truncated=truncated)
        rows = [sample("00.000"), sample("00.500"), sample("01.000"), sample("01.500")]
        start = utc("2026-11-29T01:00:00.250Z")
        end = utc("2026-11-29T01:00:01.250Z")
        self.assertTrue(sql_bracket(rows, start, end))
        self.assertFalse(sql_bracket(rows[:-1], start, end))
        self.assertFalse(sql_bracket([rows[0], sample("00.500", True), *rows[2:]], start, end))
        self.assertFalse(sql_bracket([rows[0], rows[-1]], start, end))

    def test_wrong_source_arm_runner_and_attempt_rejected(self):
        for key, value in (("sourceHead", "d"*40), ("checkout", "d"*40), ("attempt", "2"),
                           ("arm", "baseline"), ("os", "windows-2022"), ("build", 20348),
                           ("policy", "Legacy15"), ("scope", "OFFICIAL"), ("scenarioOutcome", "passed")):
            row = self.row()
            row[key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                verify_identity(row, self.expected)


if __name__ == "__main__":
    unittest.main()
