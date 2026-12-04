"""Verify actual cold/warm compatibility receipts without accepting substituted runs."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re

from verify_app00a_jobs import load_json


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def read_receipt(root, leaf):
    require(isinstance(leaf, str) and re.fullmatch(r"bootstrap-[0-9a-f]{32}\.json", leaf),
            "RECEIPT_NAME")
    path = root / leaf
    require(path.is_file() and not path.is_symlink() and path.stat().st_size <= 256 * 1024,
            "RECEIPT_FILE")
    data = path.read_bytes()
    return load_json(data.decode("utf-8-sig")), hashlib.sha256(data).hexdigest()


def verify(cold, warm, policy, identity):
    require(policy in ("Legacy15", "Win2025LocalDb17"), "POLICY")
    family = "17.0" if policy == "Win2025LocalDb17" else "15.0"
    version = cold.get("engineVersion")
    require(isinstance(version, str) and re.fullmatch(re.escape(family) + r"\.[0-9]+\.[0-9]+", version),
            "ENGINE_VERSION")
    require(cold.get("selectedVersion") == version and cold.get("installedVersions") == [version],
            "COLD_INVENTORY")
    for row, mode in ((cold, "COLD"), (warm, "WARM")):
        require(all(row.get(k) == v for k, v in identity.items()), "IDENTITY")
        require(row.get("schemaVersion") == "CI_LOCALDB_BOOTSTRAP_V1" and
                row.get("status") == "READY" and row.get("failure") is None and
                row.get("mode") == mode and row.get("instance") == "MSSQLLocalDB" and
                row.get("engineVersion") == version and row.get("expectedVersion") == family and
                row.get("requireWarm") is (mode == "WARM") and row.get("deadlineSeconds") == 60,
                "BOOTSTRAP_CONTRACT")
        require(type(row.get("elapsedMilliseconds")) is int and 0 <= row["elapsedMilliseconds"] < 60000,
                "DEADLINE")
        stages = row["attempts"]
        verbs = [s["stage"] for s in stages]
        require(verbs.count("create") == (mode == "COLD") and verbs.count("start") <= (mode == "COLD"),
                "MUTATION_COUNT")
        require(type(row["readinessAttempts"]) is int and 1 <= row["readinessAttempts"] <= 3 and
                verbs.count("readiness") == row["readinessAttempts"] and verbs[-1] == "readiness",
                "READINESS_COUNT")
        # A READY receipt cannot omit inventory/info or reorder native stages.
        prefix = (["versions", "info"] if policy == "Win2025LocalDb17" else
                  (["info", "versions"] if mode == "COLD" else ["info"]))
        if mode == "COLD":
            prefix += ["create", "info"]
            if "start" in verbs:
                prefix += ["start", "info"]
        expected = prefix + ["readiness", "info", "info"] * (row["readinessAttempts"] - 1) + ["readiness"]
        require(verbs == expected, "STAGE_SEQUENCE")
        for index, s in enumerate(stages):
            required_error = "None"
            if mode == "COLD" and index == (1 if policy == "Win2025LocalDb17" else 0):
                required_error = "AutomaticInstanceNotCreated"
            elif s["stage"] == "readiness" and index != len(stages) - 1:
                required_error = "LoginTimeout"
            require(s["error"] == required_error, "STAGE_DISPOSITION")
            require(s["truncated"] is False and s["deadlineExpired"] is False, "NATIVE_INCOMPLETE")
            if s["error"] == "None":
                require(s["status"] == "OK" and s["exitCode"] == 0, "NATIVE_FAILURE")
            else:
                require((s["stage"] == "info" and mode == "COLD" and s["error"] == "AutomaticInstanceNotCreated") or
                        (s["stage"] == "readiness" and s["error"] == "LoginTimeout"), "UNEXPECTED_ERROR")
        require(stages[-1]["error"] == "None", "FINAL_READINESS")
        tools = row.get("tools")
        require(isinstance(tools, dict) and set(tools) == {"SqlLocalDB.exe", "SQLCMD.EXE"} and
                all(isinstance(tool, dict) and tool.get("status") == "OK" and tool.get("executable") == name
                    for name, tool in tools.items()), "TOOL_IDENTITY")
        launcher = tools["SqlLocalDB.exe"].get("version")
        aliases = ("2025.170", "17.0") if policy == "Win2025LocalDb17" else ("2019.150", "15.0")
        require(launcher in [alias + version[len(family):] for alias in aliases], "LAUNCHER_VERSION")
        if policy == "Win2025LocalDb17":
            require(row.get("runnerBuild") == 26100 and row.get("compatibilityPolicy") == policy and
                    row.get("selectedVersion") == version and row.get("installedVersions") == [version],
                    "CANDIDATE_INVENTORY")
        else:
            require("compatibilityPolicy" not in row, "LEGACY_POLICY_CHANGED")
    require(cold.get("imageVersion") and cold["imageVersion"] == warm.get("imageVersion"),
            "IMAGE_IDENTITY")
    return version


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    identity = dict(zip(("sourceHeadSha", "workflowSha", "runId", "runAttempt", "job"),
                        (os.environ[k] for k in ("CI_LOCALDB_SOURCE_HEAD_SHA", "GITHUB_SHA", "GITHUB_RUN_ID",
                                                 "GITHUB_RUN_ATTEMPT", "GITHUB_JOB"))))
    require(all(re.fullmatch(r"[0-9a-f]{40}", identity[k]) for k in ("sourceHeadSha", "workflowSha")),
            "SOURCE_CONTEXT")
    require(all(re.fullmatch(r"[0-9]{1,20}", identity[k]) for k in ("runId", "runAttempt")),
            "RUN_CONTEXT")
    cold_leaf, warm_leaf = os.environ["COLD_RECEIPT"], os.environ["WARM_RECEIPT"]
    require(cold_leaf != warm_leaf, "REUSED_RECEIPT")
    cold, cold_digest = read_receipt(args.root, cold_leaf)
    warm, warm_digest = read_receipt(args.root, warm_leaf)
    policy = os.environ["ENGINE_POLICY"]
    version = verify(cold, warm, policy, identity)
    result = {"schema": "REL755C2_BOOTSTRAP_COMPATIBILITY_V1", **identity,
              "scope": "NONOFFICIAL_COMPATIBILITY_ONLY", "officialEligible": False,
              "policy": policy, "engineVersion": version, "imageVersion": cold["imageVersion"],
              "cold": {"file": cold_leaf, "sha256": cold_digest, "elapsedMs": cold["elapsedMilliseconds"]},
              "warm": {"file": warm_leaf, "sha256": warm_digest, "elapsedMs": warm["elapsedMilliseconds"]},
              "status": "VERIFIED"}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf-8") as out:
        json.dump(result, out, indent=2)
        out.write("\n")
    print("REL755C2 cold/warm compatibility verified", policy, version)


if __name__ == "__main__":
    main()
