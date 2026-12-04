"""Validate ordinary-host warehouse receipts, independently of their PASS marker."""
import json
import os
from collections import Counter
from uuid import UUID
from pathlib import Path
from xml.etree import ElementTree as ET

TENANTS = {"tenant-a", "tenant-b"}
STAGES = {
    "preparation": 6, "prepared": 1, "loaded": 1, "after-replay": 1,
    "resumed": 1, "returned": 1, "load-peer": 1, "return-peer": 1,
    "load-lookup": 3, "resume-lookup": 3, "same-id-replay": 3,
    "sale-containment": 1, "unload": 1,
}
PREPARATION = Counter({"/skus/create": 1, "/warehouses/save": 1,
    "/goods-receipts/readiness": 1, "/goods-receipts/post": 2, "/goods-receipts/sales-readiness": 1})
CODES = {"quota": "B_QUOTA_GRANTED", "open": "B_VEHICLE_OPENED", "load": "MANIFEST_LOADED"}
API = "/api/synthetic/app03/b-lot-warehouse"


def nonzero_uuid(value):
    assert UUID(value).int != 0


def validate_observations(r):
    observations = r["observations"]
    inventory = Counter((x["tenant"], x["stage"]) for x in observations)
    required = Counter({(t, s): n for t in TENANTS for s, n in STAGES.items()})
    required[("both", "finance-containment")] = 1
    assert inventory == required, f"unexpected observation inventory: {inventory}"
    pairs = {p["tenant"]: p for p in r["pairs"]}
    for tenant in TENANTS:
        rows = [x for x in observations if x["tenant"] == tenant]
        prep = [x for x in rows if x["stage"] == "preparation"]
        assert Counter(x["path"] for x in prep) == PREPARATION
        assert all(x["outcome"]["code"] == "APPLIED" for x in prep)
        sale = next(x for x in rows if x["stage"] == "sale-containment")
        assert sale["tripId"] == pairs[tenant]["trip"] and sale["httpStatus"] == 200
        assert type(sale["lotLines"]) is int and sale["lotLines"] == 0
        unload = next(x for x in rows if x["stage"] == "unload")
        request = unload["input"]
        assert request == unload["replayInput"] and request["tripId"] == pairs[tenant]["trip"]
        nonzero_uuid(request["commandId"])
        assert request["producerId"] and request["sourceNumber"] == "B01W-U-" + request["commandId"]
        assert unload["httpStatus"] == unload["replayHttpStatus"] == 200
        outcome, replay = unload["outcome"], unload["replay"]
        assert outcome["status"] == replay["status"] == "APPLIED"
        assert outcome["replayed"] is False and replay["replayed"] is True
        nonzero_uuid(outcome["sourceId"])
        assert outcome["sourceId"] == replay["sourceId"]
        assert {k:v for k,v in outcome.items() if k != "replayed"} == {k:v for k,v in replay.items() if k != "replayed"}


def validate_browser(original, resumed, pair, run_id):
    for receipt in (original, resumed):
        assert receipt["status"] == "PASS" and receipt["runId"] == run_id
        assert all(receipt[k] == pair[k] for k in ("tenant", "trip", "warehouse", "sku"))
        nonzero_uuid(receipt["rightId"])
        for c in receipt["commands"]:
            nonzero_uuid(c["commandId"])
            if c["kind"] == "open":
                assert c["sourceId"] is None
            else:
                nonzero_uuid(c["sourceId"])
            body = json.loads(c["requestJson"])
            assert body["commandId"] == c["commandId"] and body["tripId"] == pair["trip"]
    assert original["originalPosts"] == 3 and original["replayPosts"] == 1
    assert resumed["originalPosts"] == resumed["replayPosts"] == 0
    assert resumed["requestRecords"] == resumed["uiRecovery"] == []
    commands = original["commands"]
    assert [c["kind"] for c in commands] == ["quota", "open", "load"]
    expected = [{k:c[k] for k in ("kind", "commandId", "requestJson")} for c in commands]
    assert original["requestRecords"] == expected + [expected[-1]]
    proofs = original["uiRecovery"]
    assert [(p["kind"], p["method"]) for p in proofs] == [("quota", "lookup"), ("load", "replay")]
    for proof, command in zip(proofs, (commands[0], commands[2])):
        kind = command["kind"]
        assert proof["commandId"] == command["commandId"]
        assert proof["originalHttpStatus"] == proof["recoveryHttpStatus"] == 200
        for key, replayed in (("originalOutcome", False), ("recoveryOutcome", True)):
            o = proof[key]
            assert o["status"] == "APPLIED" and o["outcomeCode"] == CODES[kind]
            assert o["sourceId"] == command["sourceId"] and o["replayed"] is replayed
        if proof["method"] == "lookup":
            assert proof["recoveryPath"] == API + "/trips/" + pair["trip"] + "/grants/" + command["commandId"]
            assert proof["recoveryRequestJson"] is None
        else:
            assert proof["recoveryPath"] == API + "/load"
            assert proof["recoveryRequestJson"] == command["requestJson"]


def main():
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
    assert Counter((x["tenant"], x["phase"]) for x in r["receipts"]) == Counter({(t,p): 1 for t in tenants for p in ("load", "resume")})
    validate_observations(r)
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
        assert original["posts"] == 4 and resumed["posts"] == 0 and resumed["lookups"] == [200]*3
        validate_browser(original, resumed, next(p for p in r["pairs"] if p["tenant"] == tenant), r["runId"])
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


if __name__ == "__main__":
    main()
