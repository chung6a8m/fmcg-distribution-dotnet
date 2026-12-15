"""Independent raw W3B gate: exact two-tenant product/physical persistence inventory."""
import hashlib
import json
import os
from pathlib import Path
from xml.etree import ElementTree

def check(condition, label):
    if not condition:
        raise SystemExit("W3B raw gate: " + label)

def verify_process_instances(processes, stops):
    """Each observed child must be stopped before the next host starts.
    Windows can reuse a numeric PID after exit; identity includes creation time.
    """
    check(len(processes) == len(stops) and len(processes) > 0, "process instance inventory")
    seen = set()
    previous_exit = 0
    for proc, stop in zip(processes, stops):
        check(proc["apiPid"] != proc["vitePid"], "simultaneous host PIDs")
        exits = []
        for kind in ("api", "vite"):
            pid = proc[kind + "Pid"]
            start = proc[kind + "StartUtcTicks"]
            end = stop[kind + "ExitUtcTicks"]
            check(type(pid) is int and pid > 0 and type(start) is int and start > 0
                  and type(end) is int and end >= start and start >= previous_exit,
                  "fresh nonoverlapping process instance")
            check((pid, start) not in seen, "reused process instance")
            check(stop[kind + "Pid"] == pid and stop[kind + "StartUtcTicks"] == start
                  and stop[kind + "Exited"] is True, "stop instance linkage")
            seen.add((pid, start))
            exits.append(end)
        previous_exit = max(exits)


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

def verify_browser_files(d, folder):
    expected = {(t, p) for t in ("tenant-a", "tenant-b") for p in ("sell", "resume")}
    rows = keyed(d["browsers"], lambda b: (b["tenant"], b["phase"]), expected)
    names = {p + "-" + t for t, p in expected}
    check({p.stem for p in folder.glob("sell-*.json")} | {p.stem for p in folder.glob("resume-*.json")} == names,
          "standalone Chromium receipt inventory")
    check({p.parent.name for p in folder.glob("*/junit.xml")} == names, "JUnit inventory")
    for t, p in expected:
        name = p + "-" + t
        raw = json.loads((folder / (name + ".json")).read_text(encoding="utf-8-sig"))
        check(raw == rows[t, p], "standalone receipt mismatch " + name)
        tree = ElementTree.parse(folder / name / "junit.xml")
        cases = tree.findall(".//testcase")
        check(len(cases) == 1 and "W3B actual cash sale" in cases[0].get("name", "")
              and not any(cases[0].find(tag) is not None for tag in ("failure", "error", "skipped")),
              "real Chromium JUnit case " + name)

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
    verify_process_instances(d["processes"], d["stops"])
    check(d["databases"][0] == d["databases"][1] == d["databases"][2], "persistent DB identity")
    db = keyed(d["databases"][0], lambda x:x["boundTenant"], tenants)
    check(len({x["databaseId"] for x in db.values()}) == 2 and
          all(x["owner"] == x["nonce"] == d["runId"] for x in db.values()), "physical tenant ownership")
    check(states(d["tableStatesBefore"], tenants) == states(d["tableStatesAfter"], tenants) and d["noEffects"], "resume no writes")
    amounts = {"sold":2,"collected":40000,"applied":40000,"outstanding":0,"custody":40000,
        "issued":2,"early":2,"late":0,"counted":1,"pending":1,"fund":0,"fundEffects":0,
        "cashierAcceptances":0,"quotaConsumed":2,"ledgerQuotaConsumed":2,"ledgerCogs":24000}
    before = {k: 1 if k == "pending" else 0 for k in amounts}
    preparation = keyed(d["preparation"], lambda x:(x["tenant"], x["kind"]),
                        {(t,k) for t in tenants for k in ("warehouse-writer","grant","open","load")})
    revocations = keyed(d["revocations"], lambda x:x["tenant"], tenants)
    for t, s in subjects.items():
        writer = preparation[t,"warehouse-writer"]
        check(writer["assigned"] == 1 and writer["trip"] == s["trip"] and
              (writer["warehouseActor"] == s["actor"]) == (t == "tenant-b"), "assigned warehouse writer " + t)
        for kind, code in (("grant","B_QUOTA_GRANTED"),("open","B_VEHICLE_OPENED"),("load","MANIFEST_LOADED")):
            prep = preparation[t,kind]
            check(prep["httpStatus"] == 200 and prep["status"] == "APPLIED" and prep["outcomeCode"] == code
                  and prep["reasonCode"] is None and all(prep[k] == s[k] for k in ("trip","warehouse","sku")),
                  "warehouse preparation " + t + " " + kind)
        check(revocations[t]["actor"] == s["actor"] and revocations[t]["disabled"] == revocations[t]["restored"] == 1,
              "actual live grant revocation and restore " + t)
        original = browsers[t,"sell"]
        resumed = browsers[t,"resume"]
        body = json.loads(original["requestJson"])
        check(body == {"producerId":s["actor"],"commandId":original["commandId"],
              "sourceNumber":"W3B-"+original["commandId"],"tripId":s["trip"],"customerId":s["customer"],
              "shipToSnapshotId":s["snapshot"],"selectionId":s["selection"],"outletId":None,
              "tripManifestLineId":s["manifest"],"skuId":s["sku"],"baseQuantity":2,
              "countedCashAmount":40000,"currency":"VND","counted":True}, "original input "+t)
        check(original["guards"] == {"malformed":True,"offline":True,"countReset":True,"explicitReplay":True,"liveRevoked":False}
              and resumed["guards"] == {"malformed":False,"offline":False,"countReset":False,"explicitReplay":False,"liveRevoked":True}
              and original["revokedStatus"] == 0 and resumed["revokedStatus"] == 403, "browser guard coverage " + t)
        check(original["replayJson"] == original["requestJson"] and original["replay"]["sourceId"] == original["sourceId"]
              and original["replay"]["status"] == "APPLIED" and original["replay"]["outcomeCode"] == "B01E3_W3A_POSTED"
              and original["replay"]["replayed"] is True and resumed["replayJson"] == "" and resumed["replay"] is None,
              "explicit exact-body browser replay " + t)
        for b, posts, lookups in [(original,2,1),(resumed,0,2)]:
            check(b["status"] == "PASS" and b["runId"] == d["runId"] and b["posts"] == posts and b["lookups"] == lookups
                  and all(b[k] == s[k] for k in ("trip","customer","selection","snapshot","sku","manifest"))
                  and all(b[k] == original[k] for k in ("sourceId","commandId","requestJson")), "browser scope "+t)
            for k, replayed in [("outcome",False),("lookup",True)]:
                o=b[k]
                check(o["sourceId"] == b["sourceId"] and o["status"] == "APPLIED" and
                      o["outcomeCode"] == "B01E3_W3A_POSTED" and o["replayed"] is replayed, "browser result "+t)
        check(sql[t,"before"]["values"] == before and sql[t,"before"]["stock"] == {"quantity":4,"value":48000}
              and sql[t,"before"]["rows"] == [] and sql[t,"before"]["trip"] == s["trip"]
              and sql[t,"before"]["right"] == s["right"], "pre-sale SQL "+t)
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
    keyed(old, lambda x:(x["tenant"],x["stage"],x["credentialRole"]),
          {(t,stage,role) for t in tenants for stage in (2,3) for role in ("sales","warehouse")})
    check(all(x["actual"]==x["expected"]==401 and x["method"]=="GET"
              and x["path"]=="/api/synthetic/app03/session" and x["transport"]=="VITE_PROXY" for x in old),
          "old credentials")
    print("W3B: 4/4 Chromium receipts, 6/6 independent SQL checkpoints, two physical tenant databases, original replay and persistent session verified.")

if __name__ == "__main__":
    files=list(Path("TestResults/b01e3-w3b").glob("*/w3b-review.json"))
    check(len(files)==1, "exactly one complete run receipt")
    report = json.loads(files[0].read_text(encoding="utf-8-sig"))
    verify_browser_files(report, files[0].parent)
    verify(report)
