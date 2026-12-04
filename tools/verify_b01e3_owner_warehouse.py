"""Validate ordinary-host warehouse receipts, independently of their PASS marker."""
import json
import os
from pathlib import Path
from xml.etree import ElementTree as ET

root = Path("TestResults/b01e3-owner-warehouse")
reports = list(root.glob("*/warehouse-review.json"))
assert len(reports) == 1, f"expected one owned report, got {len(reports)}"
report_path = reports[0]
r = json.loads(report_path.read_text(encoding="utf-8-sig"))
assert r["schema"] == "B01E3_OWNER_WAREHOUSE_V1"
assert r["runId"] == report_path.parent.name
assert r["sourceHeadSha"] == os.environ["APP03_SOURCE_HEAD_SHA"]
assert r["source"] == os.environ["GITHUB_SHA"]
assert r["workflowRunId"] == os.environ["GITHUB_RUN_ID"]
assert r["workflowAttempt"] == os.environ["GITHUB_RUN_ATTEMPT"]
assert r["status"] == "WAREHOUSE_VERIFIED" and r["removed"] is True
assert r["ordinaryOwnerDefault"] == r["lotSaleAdmission"] == "DISABLED"
assert r["paymentWitness"] == "AUTHORITY_CONTRACT_ONLY" and r["integratedLotJourney"] == "NOT_VERIFIED"
assert len(r["processIds"]) == len(r["databaseStages"]) == 3
assert [p["capability"] for p in r["processIds"]] == [False, True, True]
assert len({p["apiPid"] for p in r["processIds"]}) == len({p["vitePid"] for p in r["processIds"]}) == 3
assert len({p["webUrl"] for p in r["processIds"]}) == 1
assert r["databaseStages"][0] == r["databaseStages"][1] == r["databaseStages"][2]
assert len({d["databaseId"] for d in r["databaseStages"][0]}) == 2
for d in r["databaseStages"][0]:
    assert d["nonce"] == d["owner"] == r["runId"]
tenants = {"tenant-a", "tenant-b"}
assert {p["tenant"] for p in r["pairs"]} == tenants and len(r["pairs"]) == 2
assert len(r["receipts"]) == 4
metrics = ["mainQ", "mainV", "vehicleQ", "vehicleV", "poolQ", "allocated", "granted",
           "heldEarly", "heldLate", "loadedEarly", "loadedLate", "returnEarly", "returnLate",
           "released", "neverLoaded", "rights", "manifests", "sales"]
expected = {
    "prepared": [10,120000,None,None,10,0,0,0,0,0,0,0,0,0,0,0,0,0],
    "loaded": [6,72000,4,48000,6,1,5,4,1,4,0,0,0,0,0,1,1,0],
    "after-replay": [6,72000,4,48000,6,1,5,4,1,4,0,0,0,0,0,1,1,0],
    "resumed": [6,72000,4,48000,6,1,5,4,1,4,0,0,0,0,0,1,1,0],
    "returned": [10,120000,0,0,10,0,5,4,1,4,0,4,0,5,1,1,1,0],
}
for tenant in tenants:
    rows = [x for x in r["observations"] if x["tenant"] == tenant and x["stage"] in expected]
    assert len(rows) == len(expected) and {x["stage"] for x in rows} == set(expected)
    for x in rows:
        assert x["actual"] == x["expected"] == dict(zip(metrics, expected[x["stage"]]))
    original, resumed = [next(x for x in r["receipts"] if x["tenant"] == tenant and x["phase"] == phase)
                         for phase in ("load", "resume")]
    assert original["commands"] == resumed["commands"] and original["rightId"] == resumed["rightId"]
    assert [c["kind"] for c in original["commands"]] == ["quota", "open", "load"]
    assert len({c["commandId"] for c in original["commands"]}) == 3
    assert original["posts"] == 3 and resumed["posts"] == 0 and resumed["lookups"] == [200]*3
    for name in ("load-peer", "return-peer"):
        proof = [x for x in r["observations"] if x["tenant"] == tenant and x["stage"] == name]
        assert len(proof) == 1 and proof[0]["before"] and proof[0]["before"] == proof[0]["after"]
        assert all(x["tenant"] != tenant for x in proof[0]["before"])
    for name in ("load-lookup", "resume-lookup", "same-id-replay"):
        proof = [x for x in r["observations"] if x["tenant"] == tenant and x["stage"] == name]
        assert [x["command"] for x in proof] == original["commands"]
        assert all(x["outcome"]["status"] == "APPLIED" and x["outcome"]["replayed"] is True
                   and x["outcome"]["sourceId"] == x["command"]["sourceId"] for x in proof)
    for phase, receipt in (("load", original), ("resume", resumed)):
        assert receipt == json.loads((report_path.parent / f"{phase}-{tenant}.json").read_text())
        suite = ET.parse(report_path.parent / f"{phase}-{tenant}" / "junit.xml")
        cases = suite.findall(".//testcase")
        assert len(cases) == 1 and not any(c.find(tag) is not None for c in cases for tag in ("failure", "error", "skipped"))
    assert any(d["tenant"] == tenant and d["scope"] == "default" and d["status"] == 404 for d in r["denials"])
    assert any(d["tenant"] == tenant and d["scope"] == "warehouse-role" and d["status"] == 403 for d in r["denials"])
    assert any(d["tenant"] == tenant and d["scope"] == "peer-trip" and d["status"] in (403,404) for d in r["denials"])
    assert any(d["tenant"] == tenant and d["scope"] == "sale-verifier" and d["status"] == 404 for d in r["denials"])
    assert sum(d["tenant"] == tenant and d["scope"] == "witness-verifier" and d["status"] == 404 for d in r["denials"]) == 3
assert sum(d["scope"] == "old-credential" and d["status"] == 401 for d in r["denials"]) == 4
finance = [x for x in r["observations"] if x["stage"] == "finance-containment"]
assert len(finance) == 1 and finance[0]["before"] == finance[0]["after"] and len(finance[0]["before"]) == 10
print("B01E.3 warehouse: 2 tenants, 4 Chromium receipts, 10 SQL snapshots; no sale admission.")
