import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_rel755c4_cell import sql_bracket, verify_identity
from verify_dev_http_evidence import utc


class EarlyCellTests(unittest.TestCase):
    def test_bracket_rejects_missing_unavailable_or_truncated_samples(self):
        start = utc("2026-11-29T12:00:00.300Z")
        end = utc("2026-11-29T12:00:00.500Z")
        rows = [{"event": "sample", "utc": "2026-11-29T12:00:00.200Z", "truncated": False},
                {"event": "sample", "utc": "2026-11-29T12:00:00.600Z", "truncated": False}]
        self.assertTrue(sql_bracket(rows, start, end))
        self.assertFalse(sql_bracket([], start, end))
        self.assertFalse(sql_bracket([rows[0], {"event": "sampleUnavailable",
            "utc": "2026-11-29T12:00:00.400Z"}, rows[1]], start, end))
        self.assertFalse(sql_bracket([dict(rows[0], truncated=True), rows[1]], start, end))

    def test_identity_is_bound_to_source_and_attempt(self):
        row = {"schema": "REL755C4_CELL_V1", "scope": "NONOFFICIAL_DIAGNOSTIC_ONLY",
               "sourceHead": "a"*40, "baseSha": "b"*40, "checkout": "c"*40,
               "run": "123", "attempt": "1", "scenario": "D2", "arm": "instrumented",
               "os": "windows-2025", "build": 26100, "policy": "Win2025LocalDb17",
               "imageVersion": "20261123.1.1", "startedUtc": "2026-11-29T12:00:00Z",
               "endedUtc": "2026-11-29T12:00:01Z", "bootstrapOutcome": "success",
               "scenarioOutcome": "failure"}
        verify_identity(row, {"sourceHead": "a"*40, "attempt": "1"})
        with self.assertRaises(ValueError):
            verify_identity(row, {"sourceHead": "d"*40})
        with self.assertRaises(ValueError):
            verify_identity(row, {"attempt": "2"})


if __name__ == "__main__":
    unittest.main()
