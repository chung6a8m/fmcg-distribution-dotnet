"""Hosted CI evidence for .NET servicing; no vulnerability suppressions."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "TestResults" / "issue244-nuget"
EXPECTED_SDK = "10.0.405"
EXPECTED_PATCH = "10.0.16"
PROTECTED = {
    "microsoft.aspnetcore.identity.entityframeworkcore",
    "microsoft.bcl.cryptography",
}
AFFECTED = PROTECTED | {
    "microsoft.extensions.identity.core",
    "system.formats.cbor",
    "system.text.json",
}
IDENTITY_PROJECTS = {
    "src/FmcgDms.Preprod.Identity/FmcgDms.Preprod.Identity.csproj",
    "src/FmcgDms.Preprod.Api/FmcgDms.Preprod.Api.csproj",
}

DEV_PROJECTS = {
    "src/FmcgDms.Api/FmcgDms.Api.csproj",
    "src/FmcgDms.Demo/FmcgDms.Demo.csproj",
    "tests/FmcgDms.Api.Tests/FmcgDms.Api.Tests.csproj",
    "tests/FmcgDms.B01B.Verifier/FmcgDms.B01B.Verifier.csproj",
    "tests/ci/ReceiptPredecessor/ReceiptPredecessor.csproj",
}
REQUIRED_PROJECTS = IDENTITY_PROJECTS | DEV_PROJECTS


def run(args, env=None):
    return subprocess.run(args, cwd=ROOT, env=env, text=True,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          check=False, encoding="utf-8", errors="replace")


def capture(args, output, env=None):
    result = run(args, env)
    output.write_text(result.stdout, encoding="utf-8")
    if result.returncode:
        raise RuntimeError(f"{args[0]} {args[1]} failed ({result.returncode}); see {output.name}")
    return result.stdout


def packages(report):
    if report.get("version") != 1 or not report.get("projects"):
        raise ValueError("Missing versioned NuGet project inventory")
    for project in report["projects"]:
        for framework in project.get("frameworks", []):
            for group in ("topLevelPackages", "transitivePackages"):
                for package in framework.get(group, []):
                    yield package


def verify_project(report, project):
    if report.get("problems"):
        raise ValueError("NuGet report contains problems")
    if report.get("version") != 1 or len(report.get("projects", [])) != 1:
        raise ValueError("Expected versioned report for exactly one project")
    listed = report["projects"][0]
    if Path(listed["path"]).resolve() != (ROOT / project).resolve():
        raise ValueError("Inventory refers to a different project")
    if listed.get("problems"):
        raise ValueError("NuGet project report contains problems")
    return listed


def verify_inventory(report, project):
    listed = verify_project(report, project)
    if not listed.get("frameworks"):
        raise ValueError("Expected inventory with resolved frameworks")
    observed = {}
    for package in packages(report):
        name = package["id"].lower()
        version = package["resolvedVersion"]
        observed.setdefault(name, set()).add(version)
        if name in AFFECTED:
            if (re.fullmatch(r"10\.0\.\d+", version) and int(version.split(".")[-1]) < 16) or version == "11.0.0":
                raise ValueError(f"Unserviced {name} {version}")
    required = PROTECTED if project in IDENTITY_PROJECTS else (
        {"microsoft.bcl.cryptography"} if project in DEV_PROJECTS else set())
    for name in required:
        if observed.get(name) != {EXPECTED_PATCH}:
            raise ValueError(f"Expected {name} {EXPECTED_PATCH} in {project}")


def verify_vulnerability_report(report, project):
    verify_project(report, project)
    for package in packages(report):
        if package.get("vulnerabilities"):
            raise ValueError(f"Vulnerable resolved package: {package['id']}")


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    receipt = {"schema": "ISSUE244_NUGET_V1", "status": "FAIL",
               "sourceHead": os.environ.get("ISSUE244_SOURCE_SHA"),
               "checkoutSha": None, "workflowRun": os.environ.get("GITHUB_RUN_ID"),
               "workflowAttempt": os.environ.get("GITHUB_RUN_ATTEMPT"), "projects": []}
    errors = []
    try:
        checkout = capture(["git", "rev-parse", "HEAD"], OUT / "checkout.txt").strip()
        receipt["checkoutSha"] = checkout
        if checkout != os.environ.get("GITHUB_SHA") or not re.fullmatch(
                r"[0-9a-f]{40}", receipt["sourceHead"] or ""):
            raise ValueError("Missing/mismatched CI provenance")
        env = dict(os.environ)
        for var in ("NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH"):
            cache = Path(env[var])
            if cache.exists() and any(cache.iterdir()):
                raise ValueError(f"{var} must be fresh for servicing evidence")
            cache.mkdir(parents=True, exist_ok=True)
        sdk = capture(["dotnet", "--version"], OUT / "sdk.txt", env).strip()
        if sdk != EXPECTED_SDK:
            raise ValueError(f"Unexpected SDK {sdk}")
        runtimes = capture(["dotnet", "--list-runtimes"], OUT / "runtimes.txt", env)
        for runtime in ("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"):
            if not any(line.startswith(f"{runtime} {EXPECTED_PATCH} ") for line in runtimes.splitlines()):
                raise ValueError(f"Missing serviced runtime {runtime}")
        projects = capture(["git", "ls-files", "-z", "--", "*.csproj"], OUT / "projects.txt").split("\0")
        projects = sorted(p for p in projects if p)
        if not projects or not REQUIRED_PROJECTS.issubset(projects):
            raise ValueError("Missing tracked project inventory")
        for i, project in enumerate(projects, 1):
            item = {"project": project, "status": "FAIL", "files": {}}
            receipt["projects"].append(item)
            directory = OUT / f"{i:03d}"
            directory.mkdir()
            # The bridge normally receives a historical checkout from its
            # integration harness. Audit the current graph here; the actual
            # predecessor test remains a separate required CI step.
            project_env = dict(env)
            if project == "tests/ci/ReceiptPredecessor/ReceiptPredecessor.csproj":
                project_env["ReceiptRuntimeRoot"] = str(ROOT)
            try:
                log = directory / "restore.log"
                capture(["dotnet", "restore", project, "--force-evaluate",
                         "-p:NuGetAudit=true", "-p:NuGetAuditMode=all",
                         "-p:NuGetAuditLevel=low", "-p:TreatWarningsAsErrors=true"], log, project_env)
                item["files"]["restore"] = str(log.relative_to(OUT))
                for filename, options in (("inventory.json", []), ("vulnerabilities.json", ["--vulnerable"])):
                    target = directory / filename
                    raw = capture(["dotnet", "package", "list", "--project", project,
                                   "--no-restore", "--include-transitive", "--format", "json",
                                   "--output-version", "1", *options], target, project_env)
                    item["files"][filename] = str(target.relative_to(OUT))
                    report = json.loads(raw)
                    if options:
                        verify_vulnerability_report(report, project)
                    else:
                        verify_inventory(report, project)
                item["status"] = "PASS"
                print(f"PASS {project}", flush=True)
            except (ValueError, RuntimeError, OSError, KeyError) as exc:
                errors.append(f"{project}: {exc}")
                print(errors[-1], file=sys.stderr, flush=True)
        if not errors:
            receipt["status"] = "PASS"
    except (ValueError, RuntimeError, OSError, KeyError) as exc:
        errors.append(str(exc))
        print(str(exc), file=sys.stderr)
    finally:
        receipt["errors"] = errors
        (OUT / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    return 0 if receipt["status"] == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main())
