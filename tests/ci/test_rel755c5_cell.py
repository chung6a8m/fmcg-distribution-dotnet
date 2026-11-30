import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_rel755c5_cell import preparation, read_trace_complete, READ_STAGES, CONTROLLED, EARLY, SCOPES


class MatchedCellTests(unittest.TestCase):
    def row(self):
        return dict(schema="REL755C5_PREPARATION_V1", source="a"*40, runId="b"*32,
                    scope="pre-upgrade-A", arm="observer", targetMs=12000, observerRequested=True,
                    disposition="PREPARED", elapsedMs=12010, setupMs=900,
                    startedUtc="2026-11-29T12:00:00Z", endedUtc="2026-11-29T12:00:12.010Z", withinWindow=True)

    def test_preparation_rejects_arm_and_source_mismatch(self):
        row = self.row()
        self.assertTrue(preparation(row, "observer", "pre-upgrade-A", "a"*40, "b"*32))
        for update in (dict(observerRequested=False), dict(source="c"*40), dict(targetMs=0)):
            with self.assertRaises(ValueError):
                preparation(dict(row, **update), "observer", "pre-upgrade-A", "a"*40, "b"*32)

    def test_overrun_retained_not_matched(self):
        row = dict(self.row(), elapsedMs=12800, withinWindow=False)
        self.assertFalse(preparation(row, "observer", "pre-upgrade-A", "a"*40, "b"*32))
        with self.assertRaises(ValueError):
            preparation(dict(row, withinWindow=True), "observer", "pre-upgrade-A", "a"*40, "b"*32)

    def test_prepared_requires_measured_setup(self):
        for update in (dict(setupMs=None), dict(elapsedMs=float("inf")), dict(setupMs=float("nan"))):
            with self.assertRaises(ValueError):
                preparation(dict(self.row(), **update), "observer", "pre-upgrade-A", "a"*40, "b"*32)

    def test_read_requires_all_setup_phases(self):
        rows = [dict(kind="phase", stage=stage, startedUtc="2026-11-29T12:00:00Z",
                     utc="2026-11-29T12:00:00Z", elapsedMs=i) for i, stage in enumerate(READ_STAGES)]
        end = dict(rows[-1], kind="end")
        self.assertTrue(read_trace_complete(rows + [end]))
        self.assertFalse(read_trace_complete(rows[:1] + [dict(rows[0], kind="end")]))
        self.assertFalse(read_trace_complete(rows + [dict(end, kind="end-failed")]))
        with self.assertRaises(ValueError):
            read_trace_complete(rows[:1] + rows[2:] + [end])

    def test_inventory(self):
        self.assertEqual(len(EARLY), 14)
        self.assertEqual(len(CONTROLLED), 18)
        self.assertEqual(len(SCOPES), 27)


if __name__ == "__main__":
    unittest.main()
