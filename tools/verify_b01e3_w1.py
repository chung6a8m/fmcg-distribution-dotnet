"""B01E.3-W1: fail closed on *raw* ordinary-host two-tenant address receipts."""
import base64
import hashlib
import json
import os
from collections import Counter
from xml.etree import ElementTree as ET
from pathlib import Path
from uuid import UUID

TENANTS = {"tenant-a", "tenant-b"}
PHASES = {"bind", "resume"}
STAGES = {"bound", "replayed", "resumed"}
API = "/api/synthetic/app03/b-address"


def uid(value):
    assert isinstance(value, str) and UUID(value).int != 0, f"invalid identity: {value!r}"


def verify_binding(original, resumed, facts, subject):
    for prop in ("tenant", "trip", "customer", "selection"):
        assert original[prop] == resumed[prop] == subject[prop], prop
    assert original["status"] == resumed["status"] == "PASS"
    assert original["phase"] == "bind" and resumed["phase"] == "resume"
    assert (original["posts"], original["lookups"]) == (1, 1)
    assert (resumed["posts"], resumed["lookups"]) == (0, 1)
    assert original["commandId"] == resumed["commandId"]
    assert original["snapshotId"] == resumed["snapshotId"]
    assert original["requestJson"] == resumed["requestJson"]
    for key in ("trip", "customer", "selection", "commandId", "snapshotId"):
        uid(original[key])
    request = json.loads(original["requestJson"])
    assert list(request) == ["commandId", "tripId", "customerId", "selectionId", "outletId"]
    assert request == {
        "commandId": original["commandId"], "tripId": original["trip"],
        "customerId": original["customer"], "selectionId": original["selection"], "outletId": None
    }, "browser request did not originate from one owned C1 selection"
    assert original["requestJson"] == json.dumps(request, separators=(",", ":"), ensure_ascii=False), "browser body is not canonical"
    original_hash = hashlib.sha256(("B01E3_ADDRESS_BIND\n" + original["requestJson"]).encode("utf8")).digest()
    assert len(facts) == 3 and {f["phase"] for f in facts} == STAGES
    expected = {"bound", "replayed", "resumed"}
    for f in facts:
        assert f["phase"] in expected
        assert (f["tenant"], f["trip"], f["customer"], f["selection"], f["command"], f["snapshot"]) == (
            original["tenant"], original["trip"], original["customer"], original["selection"],
            original["commandId"], original["snapshotId"])
        assert f["actor"] == subject["actor"]
        assert f["bindingCount"] == f["snapshotCount"] == f["commandCount"] == 1
        assert all(f[k] == 0 for k in ("sales", "cashWitnesses", "receivables", "cashReceipts", "crossTenantCount"))
        assert f["hashMatches"] is True and base64.b64decode(f["requestHashBase64"], validate=True) == original_hash
        assert isinstance(f["recipient"], str) and f["recipient"].strip()
        assert isinstance(f["address"], str) and f["address"].strip()
    assert len({(f["recipient"], f["address"]) for f in facts}) == 1
    return True


def validate(report, source, workflow_sha, run_id, attempt):
    assert report["schema"] == "B01E3_W1_ADDRESS_V1"
    assert report["sourceHeadSha"] == source and report["source"] == workflow_sha
    assert report["workflowRunId"] == run_id and report["workflowAttempt"] == attempt
    assert report["status"] == "COMPLETE" and report["cleanEffects"] is True and report["removed"] is True
    assert report["ordinaryDefault"] == report["cashWitness"] == report["lotSale"] == "DISABLED"
    uid(report["runId"])
    subjects = report["subjects"]
    assert len(subjects) == 2 and {x["tenant"] for x in subjects} == TENANTS
    # Same actor name across two physically isolated tenants is allowed.
    # The namespace is (TenantId, ActorId), never ActorId alone.
    assert all(isinstance(x["actor"], str) and x["actor"].strip() for x in subjects)
    browsers = report["browsers"]
    assert len(browsers) == 4
    assert Counter((b["tenant"], b["phase"]) for b in browsers) == Counter(
        {(t, p): 1 for t in TENANTS for p in PHASES})
    assert all(b["runId"] == report["runId"] for b in browsers)
    facts = report["facts"]
    assert len(facts) == 6
    assert Counter((f["tenant"], f["phase"]) for f in facts) == Counter(
        {(t, p): 1 for t in TENANTS for p in STAGES})
    for subject in subjects:
        tenant = subject["tenant"]
        original = next(x for x in browsers if x["tenant"] == tenant and x["phase"] == "bind")
        resume = next(x for x in browsers if x["tenant"] == tenant and x["phase"] == "resume")
        verify_binding(original, resume, [x for x in facts if x["tenant"] == tenant], subject)
    stages = report["databases"]
    assert len(stages) == 3 and stages[0] == stages[1] == stages[2]
    for stage in stages:
        assert len(stage) == 2 and {x["boundTenant"] for x in stage} == TENANTS
        assert len({x["databaseId"] for x in stage}) == 2
        for row in stage:
            assert row["owner"] == row["nonce"] == report["runId"]
            assert row["name"].startswith("Fmcg_App00_" + report["runId"] + "_")
    processes = report["processes"]
    assert len(processes) == 3
    assert [x["action"] for x in processes] == ["Start", "Resume", "Resume"]
    assert [x["qualified"] for x in processes] == [False, True, True]
    assert len({x["apiPid"] for x in processes}) == len({x["vitePid"] for x in processes}) == 3
    assert len({x["webUrl"] for x in processes}) == 1
    denials = report["denials"]
    assert len(denials) == 12
    assert Counter((x["kind"], x["expected"], x["actual"]) for x in denials) == Counter({
        ("default-off", 404, 404): 2,
        ("revoked-host-token", 401, 401): 6,
        ("warehouse-not-trip-writer", 403, 403): 2,
        ("foreign-selection", 404, 404): 2,
    })
    for d in denials:
        assert d["expected"] == d["actual"]
        assert d["path"].startswith(API) or d["path"] == "/api/synthetic/app03/session"
    return True


def verify_junit(raw):
    root = ET.fromstring(raw)
    assert root.tag == 'testsuites', 'unexpected JUnit root'
    suites = root.findall('testsuite')
    assert len(suites) == 1, 'expected exactly one W1 browser suite'
    for node in (root, suites[0]):
        assert all(node.get(k) == v for k, v in (('tests', '1'), ('failures', '0'),
            ('errors', '0'), ('skipped', '0'))), 'JUnit did not complete successfully'
    cases = suites[0].findall('testcase')
    assert len(cases) == 1 and cases[0].get('name') == (
        'ordinary writer binds immutable C1 selection and recovers after new host'), 'wrong W1 test case'
    assert not any(node.tag in ('failure', 'error', 'skipped') for node in cases[0]), 'JUnit has a failed case'
    return True

def main():
    root = Path("TestResults/b01e3-w1")
    found = list(root.glob("*/w1-review.json"))
    assert len(found) == 1, f"W1 requires exactly one raw report, got {len(found)}"
    path = found[0]
    report = json.loads(path.read_text(encoding="utf-8-sig"))
    assert report["runId"] == path.parent.name
    validate(report, os.environ["APP03_SOURCE_HEAD_SHA"], os.environ["GITHUB_SHA"],
             os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"])
    for receipt in report["browsers"]:
        receipt_path = path.parent / (receipt["phase"] + "-" + receipt["tenant"] + ".json")
        assert receipt_path.is_file(), f"missing raw browser file: {receipt_path}"
        raw = json.loads(receipt_path.read_text(encoding="utf-8-sig"))
        assert raw == receipt, "browser report differs from saved checkpoint"
    for tenant in TENANTS:
        for phase in PHASES:
            junit_path = path.parent / (phase + "-" + tenant) / "junit.xml"
            assert junit_path.is_file(), "missing Chromium JUnit"
            verify_junit(junit_path.read_text(encoding="utf-8-sig"))
    print("B01E3-W1 two tenants, four Chromium receipts, six SQL facts, twelve denials: VERIFIED")


if __name__ == "__main__":
    main()
