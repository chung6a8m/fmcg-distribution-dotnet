import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_rel755c5_cell import preparation, CONTROLLED, EARLY, SCOPES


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

    def test_inventory(self):
        self.assertEqual(len(EARLY), 14)
        self.assertEqual(len(CONTROLLED), 18)
        self.assertEqual(len(SCOPES), 27)


if __name__ == "__main__":
    unittest.main()
