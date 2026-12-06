"""Independent raw W2 gate. A PENDING proposal is not authorization to verify or post."""
import base64
import hashlib
import json
import os
import re
from collections import Counter
from pathlib import Path
from uuid import UUID
from xml.etree import ElementTree as ET

TENANTS = {"tenant-a", "tenant-b"}
PHASES = {"propose", "resume"}
STAGES = {"proposed", "resumed"}
API = "/api/synthetic/app03/b-cash"
UNCHANGED = {"SaleDelivery", "ReceivableOpenItem", "CashReceipt", "LedgerEffect",
             "BusinessSource", "PhysicalStockBalance", "StockRight", "StockPool"}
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
    address = dict(commandId=first["addressCommand"], tripId=first["trip"],
                   customerId=first["customer"], selectionId=first["selection"], outletId=None)
    address_raw = json.dumps(address, separators=(",", ":"), ensure_ascii=False)
    address_hash = hashlib.sha256(("B01E3_ADDRESS_BIND\n" + address_raw).encode("utf8")).digest()
    assert len(rows) == 2 and {r["phase"] for r in rows} == STAGES
    for row in rows:
        for key in ("tenant", "trip", "customer", "selection", "snapshot", "addressCommand"):
            assert row[key] == first[key], key
        assert row["proposalCommand"] == first["proposalCommand"]
        assert row["actor"] == subject["actor"] and isinstance(row["actor"], str)
        assert row["amount"] == 20000 and row["currency"] == "VND"
        assert row["verificationStatus"] == "PENDING" and row["verifiedBy"] is None
        assert row["verifiedAtUtc"] is None and row["paymentMethod"] == "CASH"
        assert row["reference"] == "B01E3-CASH-" + UUID(first["proposalCommand"]).hex
        assert row["hashMatches"] is True
        assert base64.b64decode(row["requestHashBase64"], validate=True) == expected_hash
        assert base64.b64decode(row["addressHashBase64"], validate=True) == address_hash
        assert row["proposalRows"] == row["appliedProposals"] == 1
        assert all(row[k] == 0 for k in (
            "verificationCommands", "cashReceipts", "arRows", "sales", "peerRows"
        ))
    return True


def validate(report, head, workflow_sha, run, attempt):
    assert report["schema"] == "B01E3_W2_PENDING_V2"
    assert report["sourceHeadSha"] == head and report["source"] == workflow_sha
    assert report["workflowRunId"] == run and report["workflowAttempt"] == attempt
    assert report["status"] == "COMPLETE" and report["removed"] is True
    assert report["noEffects"] is True
    before, after = report["tableStatesBefore"], report["tableStatesAfter"]
    assert before == after, "stock/ledger/source table state changed"
    assert Counter((s["tenant"], s["table"]) for s in before) == Counter(
        {(t, table): 1 for t in TENANTS for table in UNCHANGED}
    ), "missing or duplicate no-effect table state"
    for state in before:
        assert type(state["rows"]) is int and state["rows"] >= 0
        assert isinstance(state["sha256"], str) and re.fullmatch(r"[0-9a-fA-F]{64}", state["sha256"])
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

    replays = report["replays"]
    assert Counter(r["tenant"] for r in replays) == Counter({t: 1 for t in TENANTS})
    for replay in replays:
        first = next(b for b in browsers if b["tenant"] == replay["tenant"] and b["phase"] == "propose")
        assert replay["commandId"] == first["proposalCommand"]
        assert replay["originalAmount"] == 20000 and replay["changedAmount"] == 21000
        assert replay["replayStatus"] == 200 and replay["conflictStatus"] == 409
        body, conflict = replay["replayBody"], replay["conflictBody"]
        assert body["httpStatus"] == 200 and body["code"] == "APPLIED"
        assert body["id"] == first["proposalCommand"] and body["replayed"] is True
        assert conflict["httpStatus"] == 409 and conflict["code"] == "COMMAND_PAYLOAD_CONFLICT"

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
    expected_scopes = Counter({
        (kind, tenant, 1 if kind in ("default-off", "no-verify-default") else 2, None): 1
        for kind, _, _ in DENIALS if kind != "old-host-token" for tenant in TENANTS
    })
    for stage in (2, 3):
        for tenant, role in (("tenant-a", "sales"), ("tenant-b", "sales"), ("tenant-a", "warehouse")):
            expected_scopes[("old-host-token", tenant, stage, role)] = 1
    assert Counter((d["kind"], d["tenant"], d["stage"], d["credentialRole"]) for d in denials) == expected_scopes
    for d in denials:
        kind, path = d["kind"], d["path"]
        subject = next(s for s in subjects if s["tenant"] == d["tenant"])
        assert d["expected"] == d["actual"]
        # Route absence needs direct Kestrel POST, not Vite's SPA fallback.
        if kind in ("ordinary-checker-absent", "isolated-checker-absent"):
            assert d["method"] == "POST" and d["transport"] == "API_DIRECT"
            assert path == ("/__b01e3-witness/verify" if kind == "isolated-checker-absent" else API + "/verify")
            continue
        assert d["transport"] == "VITE_PROXY"
        if kind == "default-off":
            assert (d["method"], path) == ("GET", API + "/trips")
        elif kind == "no-verify-default":
            assert (d["method"], path) == ("GET", API + "/verify")
        elif kind == "old-host-token":
            assert (d["method"], path) == ("GET", "/api/synthetic/app03/session")
        elif kind == "warehouse-read-not-writer":
            assert (d["method"], path) == ("GET", API + "/trips/" + subject["trip"])
        elif kind == "wrong-trip-original-outcome":
            first = next(b for b in browsers if b["tenant"] == d["tenant"] and b["phase"] == "propose")
            parts = path.removeprefix(API + "/trips/").split("/")
            assert d["method"] == "GET" and len(parts) == 3
            wrong_trip, commands, command = parts
            uid(wrong_trip)
            assert wrong_trip != subject["trip"] and commands == "commands" and command == first["proposalCommand"]
            assert path == API + "/trips/" + wrong_trip + "/commands/" + command
        else:
            assert (d["method"], path) == ("POST", API + "/proposals")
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
