import copy
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_rel755c2_bootstrap import verify


class BootstrapReceiptTests(unittest.TestCase):
    identity = {"sourceHeadSha": "a"*40, "workflowSha": "b"*40,
                "runId": "123", "runAttempt": "1", "job": "bootstrap"}

    def receipts(self, policy="Win2025LocalDb17"):
        family = "17.0" if policy == "Win2025LocalDb17" else "15.0"
        version = family + ".4025.3"
        def make(mode):
            prefix = (["versions", "info"] if policy == "Win2025LocalDb17" else
                      (["info", "versions"] if mode == "COLD" else ["info"]))
            verbs = prefix + (["create", "info", "start", "info"] if mode == "COLD" else []) + ["readiness"]
            row = {**self.identity, "schemaVersion": "CI_LOCALDB_BOOTSTRAP_V1", "status": "READY",
                   "failure": None, "mode": mode, "instance": "MSSQLLocalDB", "engineVersion": version,
                   "expectedVersion": family, "selectedVersion": version, "installedVersions": [version],
                   "requireWarm": mode == "WARM", "deadlineSeconds": 60, "elapsedMilliseconds": 500,
                   "imageVersion": "20261123.321.1", "readinessAttempts": 1,
                   "tools": {"SqlLocalDB.exe": {"executable": "SqlLocalDB.exe", "status": "OK", "version": version},
                             "SQLCMD.EXE": {"executable": "SQLCMD.EXE", "status": "OK", "version": "2019.150.1300.359"}},
                   "attempts": [{"stage": stage, "truncated": False, "deadlineExpired": False,
                                 "error": "None", "status": "OK", "exitCode": 0} for stage in verbs]}
            if mode == "COLD":
                row["attempts"][1 if policy == "Win2025LocalDb17" else 0]["error"] = "AutomaticInstanceNotCreated"
            if policy == "Win2025LocalDb17":
                row.update(runnerBuild=26100, compatibilityPolicy=policy)
            else:
                if mode == "WARM":
                    row.update(selectedVersion=None, installedVersions=[])
            return row
        return make("COLD"), make("WARM")

    def test_positive_both_policies(self):
        for policy in ("Legacy15", "Win2025LocalDb17"):
            cold, warm = self.receipts(policy)
            self.assertEqual(verify(cold, warm, policy, self.identity), cold["engineVersion"])

    def test_inconsistent_receipts_fail_closed(self):
        for key, value in (("sourceHeadSha", "c"*40), ("runAttempt", "2"),
                           ("mode", "COLD"), ("engineVersion", "17.0.4026.3"),
                           ("status", "FAILED"), ("imageVersion", "20261124.1.1"),
                           ("runnerBuild", 20348), ("installedVersions", ["15.0.4382.1"]),
                           ("elapsedMilliseconds", 60000)):
            with self.subTest(key=key):
                cold, warm = self.receipts()
                warm[key] = value
                with self.assertRaises(ValueError):
                    verify(cold, warm, "Win2025LocalDb17", self.identity)

    def test_extra_mutation_or_failed_readiness_is_not_verified(self):
        cold, warm = self.receipts()
        for verb in ("create", "start"):
            bad = copy.deepcopy(warm)
            bad["attempts"].insert(2, dict(warm["attempts"][0], stage=verb))
            with self.assertRaises(ValueError):
                verify(cold, bad, "Win2025LocalDb17", self.identity)
        warm["attempts"][-1]["error"] = "LoginTimeout"
        with self.assertRaises(ValueError):
            verify(cold, warm, "Win2025LocalDb17", self.identity)

    def test_stage_order_missing_and_launcher_mismatch(self):
        for policy in ("Legacy15", "Win2025LocalDb17"):
            cold, warm = self.receipts(policy)
            for index in range(len(cold["attempts"])):
                bad = copy.deepcopy(cold)
                del bad["attempts"][index]
                with self.assertRaises(ValueError):
                    verify(bad, warm, policy, self.identity)
            bad = copy.deepcopy(warm)
            bad["tools"]["SqlLocalDB.exe"]["version"] = "17.0.9999.1"
            with self.assertRaises(ValueError):
                verify(cold, bad, policy, self.identity)


if __name__ == "__main__":
    unittest.main()
