"""Focused, offline regression checks for Issue #244 audit receipts."""
import importlib.util
from pathlib import Path
import unittest

path = Path(__file__).resolve().parents[2] / "tools" / "audit_dotnet_servicing.py"
spec = importlib.util.spec_from_file_location("audit_dotnet_servicing", path)
audit = importlib.util.module_from_spec(spec)
spec.loader.exec_module(audit)


def report(project, packages=(), **extra):
    return {"version": 1, "projects": [{"path": str(audit.ROOT / project),
            "frameworks": [{"framework": "net10.0", "transitivePackages": [
                {"id": name, "resolvedVersion": version} for name, version in packages]}]}],
            **extra}


class ServicingAuditTests(unittest.TestCase):
    def test_all_dev_graphs_require_resolved_bcl(self):
        for project in sorted(audit.DEV_PROJECTS):
            with self.subTest(project=project):
                audit.verify_inventory(report(project, [("Microsoft.Bcl.Cryptography", "10.0.16")]), project)
                for packages in ([], [("Microsoft.Bcl.Cryptography", "10.0.2")],
                                 [("Microsoft.Bcl.Cryptography", "10.0.17")]):
                    with self.assertRaises(ValueError):
                        audit.verify_inventory(report(project, packages), project)

    def test_identity_requires_both_fixed_packages(self):
        for project in sorted(audit.IDENTITY_PROJECTS):
            with self.subTest(project=project):
                names = sorted(audit.PROTECTED)
                audit.verify_inventory(report(project, [(n, "10.0.16") for n in names]), project)
                for name in names:
                    with self.assertRaises(ValueError):
                        audit.verify_inventory(report(project, [(name, "10.0.16")]), project)

    def test_reject_wrong_project_for_both_reports(self):
        a, b = sorted(audit.DEV_PROJECTS)[:2]
        for check in (audit.verify_inventory, audit.verify_vulnerability_report):
            with self.assertRaises(ValueError):
                check(report(b, [("Microsoft.Bcl.Cryptography", "10.0.16")]), a)

    def test_reject_report_problems_and_vulnerabilities(self):
        project = sorted(audit.DEV_PROJECTS)[0]
        for check in (audit.verify_inventory, audit.verify_vulnerability_report):
            with self.assertRaises(ValueError):
                check(report(project, [("Microsoft.Bcl.Cryptography", "10.0.16")],
                             problems=[{"text": "audit failed"}]), project)
        raw = report(project, [("Microsoft.Bcl.Cryptography", "10.0.2")])
        raw["projects"][0]["frameworks"][0]["transitivePackages"][0]["vulnerabilities"] = [
            {"severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-jhxf-6qff-p2jg"}]
        with self.assertRaises(ValueError):
            audit.verify_vulnerability_report(raw, project)


if __name__ == "__main__":
    unittest.main()
