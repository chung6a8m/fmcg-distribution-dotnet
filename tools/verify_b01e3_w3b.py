"""Independent raw W3B gate: exact two-tenant product/physical persistence inventory."""
import hashlib
import json
import os
from pathlib import Path

def check(condition, label):
    if not condition:
        raise SystemExit("W3B raw gate: " + label)

def keyed(rows, key, expected):
    result = {key(x): x for x in rows}
    check(len(result) == len(rows) == len(expected) and set(result) == set(expected), "inventory " + str(expected))
    return result

def states(rows, tenants):
    tables = {"StockPool","StockRight","BQuota","PhysicalStockOpening","PhysicalStockBalance",
        "PhysicalStockMovement","BusinessCommand","BusinessSource","BusinessSourceLine","LedgerEffect",
        "TripManifest","TripManifestLine","F03Lot","F03LotHold","F03LotLoad","F03LotIssue",
        "SaleDelivery","DeliveryStockIssue","ReceivableOpenItem","CashReceipt","ReceiptAllocation",
        "CashHandoverAcceptance","D2ShipToBinding","VerifiedCashEvidence"}
    result = keyed(rows, lambda x: (x["tenant"],x["table"]), {(t,k) for t in tenants for k in tables})
    check(all(len(x["sha256"]) == 64 and x["rows"] >= 0 for x in result.values()), "table digests")
    return result

def verify(d):
    tenants = {"tenant-a", "tenant-b"}
    check(d["schema"] == "B01E3_W3B_PRODUCT_V1" and d["status"] == "COMPLETE" and d["removed"], "completion")
    check(d["source"] == os.environ["GITHUB_SHA"] and d["sourceHeadSha"] == os.environ["APP03_SOURCE_HEAD_SHA"]
          and str(d["workflowRunId"]) == os.environ["GITHUB_RUN_ID"]
          and str(d["workflowAttempt"]) == os.environ["GITHUB_RUN_ATTEMPT"], "source/run/attempt")
    subjects = keyed(d["subjects"], lambda x:x["tenant"], tenants)
    browsers = keyed(d["browsers"], lambda x:(x["tenant"],x["phase"]), {(t,p) for t in tenants for p in ("sell","resume")})
    sql = keyed(d["sql"], lambda x:(x["tenant"],x["phase"]), {(t,p) for t in tenants for p in ("before","posted","resumed")})
    replays = keyed(d["replays"], lambda x:x["tenant"], tenants)
    peers = keyed(d["peerComparisons"], lambda x:x["tenant"], tenants)
    check(len(d["processes"]) == len(d["stops"]) == len(d["databases"]) == 3, "process stages")
    check([p["action"] for p in d["processes"]] == ["Start","Resume","Resume"]
          and [p["qualified"] for p in d["processes"]] == [False,True,True], "ordinary profile stages")
    for proc, stop in zip(d["processes"], d["stops"]):
        check(proc["apiPid"] == stop["apiPid"] and proc["vitePid"] == stop["vitePid"] and
              stop["apiExited"] and stop["viteExited"], "stop exits")
    check(d["databases"][0] == d["databases"][1] == d["databases"][2], "persistent DB identity")
    db = keyed(d["databases"][0], lambda x:x["boundTenant"], tenants)
    check(len({x["databaseId"] for x in db.values()}) == 2 and
          all(x["owner"] == x["nonce"] == d["runId"] for x in db.values()), "physical tenant ownership")
    check(states(d["tableStatesBefore"], tenants) == states(d["tableStatesAfter"], tenants) and d["noEffects"], "resume no writes")
    amounts = {"sold":2,"collected":40000,"applied":40000,"outstanding":0,"custody":40000,
        "issued":2,"early":2,"late":0,"counted":1,"pending":1,"fund":0,"fundEffects":0,
        "cashierAcceptances":0,"quotaConsumed":2,"ledgerQuotaConsumed":2,"ledgerCogs":24000}
    before = {k: 1 if k == "pending" else 0 for k in amounts}
    for t, s in subjects.items():
        original = browsers[t,"sell"]
        resumed = browsers[t,"resume"]
        body = json.loads(original["requestJson"])
        check(body == {"producerId":s["actor"],"commandId":original["commandId"],
              "sourceNumber":"W3B-"+original["commandId"],"tripId":s["trip"],"customerId":s["customer"],
              "shipToSnapshotId":s["snapshot"],"selectionId":s["selection"],"outletId":None,
              "tripManifestLineId":s["manifest"],"skuId":s["sku"],"baseQuantity":2,
              "countedCashAmount":40000,"currency":"VND","counted":True}, "original input "+t)
        for b, posts in [(original,1),(resumed,0)]:
            check(b["status"] == "PASS" and b["runId"] == d["runId"] and b["posts"] == posts and b["lookups"] == 1
                  and all(b[k] == s[k] for k in ("trip","customer","selection","snapshot","sku","manifest"))
                  and all(b[k] == original[k] for k in ("sourceId","commandId","requestJson")), "browser scope "+t)
            for k, replayed in [("outcome",False),("lookup",True)]:
                o=b[k]
                check(o["sourceId"] == b["sourceId"] and o["status"] == "APPLIED" and
                      o["outcomeCode"] == "B01E3_W3A_POSTED" and o["replayed"] is replayed, "browser result "+t)
        check(sql[t,"before"]["values"] == before and sql[t,"before"]["stock"] == {"quantity":4,"value":48000}
              and sql[t,"before"]["rows"] == [], "pre-sale SQL "+t)
        for phase in ("posted","resumed"):
            a=sql[t,phase]
            check(a["values"] == amounts and a["stock"] == {"quantity":2,"value":24000} and len(a["rows"]) == 1
                  and a["trip"] == s["trip"] and a["right"] == s["right"], "literal SQL "+t+" "+phase)
            row=a["rows"][0]
            ref="B01E3-W3A-"+hashlib.sha256((t+"\0"+s["actor"]+"\0"+original["commandId"]).encode()).hexdigest().upper()
            check(row == {"sourceId":original["sourceId"],"producerId":s["actor"],"commandId":original["commandId"],
                  "actorId":s["actor"],"commandStatus":"APPLIED","outcomeCode":"B01E3_W3A_POSTED",
                  "evidenceRef":ref,"verifiedBy":s["actor"],"verificationStatus":"VERIFIED","verifiedAmount":40000,
                  "receivedAmount":40000,"appliedAmount":40000,"payableAmount":40000,"baseQuantity":2,"costAmount":24000,
                  "tripId":s["trip"],"customerId":s["customer"],"shipToSnapshotId":s["snapshot"]}, "source linkage "+t)
        check(sql[t,"posted"]["rows"] == sql[t,"resumed"]["rows"], "original preserved")
        replay = replays[t]
        check(replay["commandId"] == original["commandId"] and replay["sourceId"] == original["sourceId"]
              and replay["replayStatus"] == 200 and replay["replayBody"]["replayed"]
              and replay["replayBody"]["sourceId"] == original["sourceId"]
              and replay["conflictStatus"] == 409 and replay["conflictBody"]["status"] == "CONFLICT"
              and states(replay["before"],tenants) == states(replay["after"],tenants), "replay/conflict "+t)
        peer = peers[t]
        check(peer["peer"] == next(x for x in tenants if x != t) and
              states(peer["before"],{peer["peer"]}) == states(peer["after"],{peer["peer"]}), "peer digest "+t)
    check(len({b["sourceId"] for b in browsers.values()}) == 2 and
          len({b["commandId"] for b in browsers.values()}) == 2, "distinct originals")
    denial_keys={(t,k) for t in tenants for k in ("default-off","peer-trip","warehouse-not-sales")}
    other=[x for x in d["denials"] if x["kind"]!="old-host-token"]
    denials=keyed(other,lambda x:(x["tenant"],x["kind"]),denial_keys)
    check(all(x["actual"]==x["expected"]==(404 if x["kind"]=="default-off" else 403) for x in denials.values()),"containment")
    old=[x for x in d["denials"] if x["kind"]=="old-host-token"]
    check(len(old)==6 and all(x["actual"]==401 for x in old),"old credentials")
    print("W3B: 4/4 Chromium receipts, 6/6 independent SQL checkpoints, two physical tenant databases, original replay and persistent session verified.")

if __name__ == "__main__":
    files=list(Path("TestResults/b01e3-w3b").glob("*/w3b-review.json"))
    check(len(files)==1, "exactly one complete run receipt")
    verify(json.loads(files[0].read_text(encoding="utf-8-sig")))
