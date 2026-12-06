"""Independent raw W2 gate. A PENDING proposal is not authorization to verify or post."""
import base64
import hashlib
import json
import os
from collections import Counter
from pathlib import Path
from uuid import UUID
from xml.etree import ElementTree as ET

TENANTS = {"tenant-a", "tenant-b"}
PHASES = {"propose", "resume"}
STAGES = {"proposed", "resumed"}
DENIALS = {
    ("default-off", 404, 404): 2,
    ("no-verify-default", 404, 404): 2,
    ("old-host-token", 401, 401): 6,
    ("warehouse-read-not-writer", 403, 403): 2,
    ("warehouse-write-not-writer", 403, 403): 2,
    ("uncounted", 400, 400): 2,
    ("currency-not-authorized", 400, 400): 2,
    ("nonpositive", 400, 400): 2,
    ("peer-binding", 404, 404): 2,
    ("ordinary-checker-absent", 404, 404): 2,
    ("isolated-checker-absent", 404, 404): 2,
    ("wrong-trip-original-outcome", 403, 403): 2,
}


def uid(value):
    assert isinstance(value, str) and UUID(value).int != 0, "missing/invalid GUID"


def verify_proposal(first, resumed, rows, subject):
    assert first["status"] == resumed["status"] == "PASS"
    assert first["phase"] == "propose" and resumed["phase"] == "resume"
    assert (first["posts"], first["lookups"]) == (1, 1)
    assert (resumed["posts"], resumed["lookups"]) == (0, 1)
    for key in ("runId", "tenant", "trip", "customer", "selection", "snapshot",
                "addressCommand", "proposalCommand", "requestJson"):
        assert first[key] == resumed[key], key
    for key in ("tenant", "trip", "customer", "selection", "snapshot", "addressCommand"):
        assert first[key] == subject[key], key
    for key in ("trip", "customer", "selection", "snapshot", "addressCommand", "proposalCommand"):
        uid(first[key])

    raw = first["requestJson"]
    request = json.loads(raw)
    assert list(request) == [
        "commandId", "tripId", "customerId", "selectionId", "shipToSnapshotId",
        "outletId", "currency", "amount", "counted"
    ], "unexpected proposal authority fields"
    assert request == {
        "commandId": first["proposalCommand"], "tripId": first["trip"],
        "customerId": first["customer"], "selectionId": first["selection"],
        "shipToSnapshotId": first["snapshot"], "outletId": None,
        "currency": "VND", "amount": 20000, "counted": True
    }
    assert raw == json.dumps(request, separators=(",", ":"), ensure_ascii=False), "non-canonical original JSON"
    expected_hash = hashlib.sha256(("B01E3_CASH_PROPOSE\n" + raw).encode("utf8")).digest()
    assert len(rows) == 2 and {r["phase"] for r in rows} == STAGES
    for row in rows:
        for key in ("tenant", "trip", "customer", "selection", "snapshot", "addressCommand"):
            assert row[key] == first[key], key
        assert row["proposalCommand"] == first["proposalCommand"]
        assert row["actor"] == subject["actor"] and isinstance(row["actor"], str)
        assert row["amount"] == 20000 and row["currency"] == "VND"
        assert row["verificationStatus"] == "PENDING" and row["verifiedBy"] is None
        assert row["reference"] == "B01E3-CASH-" + UUID(first["proposalCommand"]).hex
        assert row["hashMatches"] is True
        assert base64.b64decode(row["requestHashBase64"], validate=True) == expected_hash
        assert row["proposalRows"] == 1
        assert all(row[k] == 0 for k in (
            "verificationCommands", "cashReceipts", "arRows", "sales", "peerRows"
        ))
    return True


def validate(report, head, workflow_sha, run, attempt):
    assert report["schema"] == "B01E3_W2_PENDING_V1"
    assert report["sourceHeadSha"] == head and report["source"] == workflow_sha
    assert report["workflowRunId"] == run and report["workflowAttempt"] == attempt
    assert report["status"] == "COMPLETE" and report["removed"] is True
    assert report["noEffects"] is True
    assert report["checkerAuthority"] == "OWNER_DECISION_REQUIRED"
    assert report["verificationAllowed"] is False and report["saleAllowed"] is False
    uid(report["runId"])
    subjects = report["subjects"]
    assert len(subjects) == 2 and {s["tenant"] for s in subjects} == TENANTS
    assert all(isinstance(s["actor"], str) and s["actor"].strip() for s in subjects)
    browsers = report["browsers"]
    assert len(browsers) == 4 and Counter((b["tenant"], b["phase"]) for b in browsers) == Counter(
        {(t, p): 1 for t in TENANTS for p in PHASES}
    )
    assert all(b["runId"] == report["runId"] for b in browsers)
    sql = report["sql"]
    assert len(sql) == 4 and Counter((s["tenant"], s["phase"]) for s in sql) == Counter(
        {(t, p): 1 for t in TENANTS for p in STAGES}
    )
    for subject in subjects:
        tenant = subject["tenant"]
        first = next(b for b in browsers if b["tenant"] == tenant and b["phase"] == "propose")
        resumed = next(b for b in browsers if b["tenant"] == tenant and b["phase"] == "resume")
        verify_proposal(first, resumed, [s for s in sql if s["tenant"] == tenant], subject)

    databases = report["databases"]
    assert len(databases) == 3 and databases[0] == databases[1] == databases[2]
    for stage in databases:
        assert len(stage) == 2 and {s["boundTenant"] for s in stage} == TENANTS
        assert len({s["databaseId"] for s in stage}) == 2
        for s in stage:
            assert s["owner"] == s["nonce"] == report["runId"]
            assert s["name"].startswith("Fmcg_App00_" + report["runId"] + "_")
    processes = report["processes"]
    assert len(processes) == 3
    assert [p["action"] for p in processes] == ["Start", "Resume", "Resume"]
    assert [p["qualified"] for p in processes] == [False, True, True]
    assert len({p["apiPid"] for p in processes}) == 3
    assert len({p["vitePid"] for p in processes}) == 3
    denials = report["denials"]
    assert len(denials) == sum(DENIALS.values())
    assert Counter((d["kind"], d["expected"], d["actual"]) for d in denials) == Counter(DENIALS)
    for d in denials:
        assert d["expected"] == d["actual"]
        assert d["path"].startswith((
            "/api/synthetic/app03/b-cash", "/__b01e3-witness/verify",
            "/api/synthetic/app03/session"
        ))
        # A 404 from a business handler is not proof that a route is absent.
        # Unproxied GETs through Vite can also return SPA index.html (HTTP 200).
        # Checker routes must be probed as malformed POSTs against Kestrel itself.
        if d["kind"] in ("ordinary-checker-absent", "isolated-checker-absent"):
            assert d["method"] == "POST" and d["transport"] == "API_DIRECT"
            assert d["path"] == ("/__b01e3-witness/verify"
                                  if d["kind"] == "isolated-checker-absent"
                                  else "/api/synthetic/app03/b-cash/verify")
        else:
            assert d["transport"] == "VITE_PROXY"
            assert d["method"] == ("GET" if d["kind"] in (
                "default-off", "no-verify-default", "old-host-token",
                "warehouse-read-not-writer", "wrong-trip-original-outcome"
            ) else "POST")
    return True


def verify_junit(content):
    root = ET.fromstring(content)
    assert root.tag == "testsuites"
    suites = root.findall("testsuite")
    assert len(suites) == 1
    for node in (root, suites[0]):
        assert all(node.get(k) == v for k, v in (
            ("tests", "1"), ("failures", "0"), ("errors", "0"), ("skipped", "0")
        )), "W2 Chromium suite failed or was skipped"
    cases = suites[0].findall("testcase")
    assert len(cases) == 1 and cases[0].get("name") == (
        "cash proposal remains PENDING after lost ACK and new ordinary Owner host"
    )
    assert not any(c.tag in ("failure", "error", "skipped") for c in cases[0])
    return True


def main():
    paths = list(Path("TestResults/b01e3-w2").glob("*/w2-review.json"))
    assert len(paths) == 1, f"W2 requires one raw receipt, got {len(paths)}"
    path = paths[0]
    report = json.loads(path.read_text(encoding="utf-8-sig"))
    assert report["runId"] == path.parent.name
    validate(report, os.environ["APP03_SOURCE_HEAD_SHA"], os.environ["GITHUB_SHA"],
             os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"])
    for b in report["browsers"]:
        file = path.parent / (b["phase"] + "-" + b["tenant"] + ".json")
        assert file.is_file(), "missing original W2 browser receipt"
        assert json.loads(file.read_text(encoding="utf-8-sig")) == b
        junit = path.parent / (b["phase"] + "-" + b["tenant"]) / "junit.xml"
        assert junit.is_file(), "missing original Chromium result"
        verify_junit(junit.read_text(encoding="utf-8-sig"))
    print("B01E3-W2: two tenants, 4 browser, 4 SQL, 28 denials, no checker delegation: VERIFIED")


if __name__ == "__main__":
    main()
