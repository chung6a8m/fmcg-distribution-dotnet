"""B01E.4: verify separate two-tenant ordinary service/SQL quota competition.
Never a product trial admission receipt. Fixed independent literal oracles.
"""
import argparse
from collections import Counter
from decimal import Decimal
import json
import os
from pathlib import Path
import re
import uuid

TENANTS = ("tenant-a", "tenant-b")
COLUMNS = [
    "mainQ", "mainV", "vehicleQ", "vehicleV", "poolQ", "allocated", "free",
    "aRemainingAllTrips", "bGrantedTrip", "bHoldEarly", "bHoldLate",
    "bLoadEarly", "bLoadLate", "bReturnEarly", "bReturnLate", "released",
    "neverLoaded", "saleRows", "arRows", "financialEffects",
]
BEFORE = [10, 120000, None, None, 10, 3, 7, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
WINNER = [10, 120000, None, None, 10, 8, 2, 3, 5, 1, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0]
LOSER = [10, 120000, None, None, 10, 8, 2, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def guid(value):
    require(isinstance(value, str), "missing GUID")
    parsed = uuid.UUID(value)
    require(parsed.int != 0 and value == str(parsed), "noncanonical GUID")
    return parsed


def number(value, expected):
    return (type(value) in (int, Decimal) and value == expected)


def digest_equal(a, b):
    return isinstance(a, str) and re.fullmatch("[A-F0-9]{64}", a) and a == b


def verify_cross(cross, tenant, winner, winner_right, original_a, peer_digest, original_ids):
    rows = cross.get("rows")
    waits = cross.get("waits")
    stages = ("reserve-vs-quota", "load-vs-receipt", "load-first", "D3-first", "preservation")
    gate_stages = ("E4-A-reserve-vs-B-quota", "E4-B-load-vs-receipt",
                   "E4-load-first-B-load-vs-D3", "E4-D3-first-B-load-vs-D3")
    require(isinstance(rows,list) and [r.get("stage") for r in rows]==list(stages),"cross-operation row inventory")
    require(isinstance(waits,list) and [r.get("stage") for r in waits]==list(gate_stages),"cross-operation lock inventory")
    gate="APP03:GR:WRITE:"+tenant
    for i,w in enumerate(waits):
        direct=2 if i<2 else 1
        holder=w.get("holderSpid")
        ws=w.get("waiters")
        require(w.get("gate")==gate and type(holder) is int and holder>0
                and w.get("expectedWaiters")==2 and w.get("expectedDirectGateWaiters")==direct
                and w.get("releasedBy")=="ROLLBACK"
                and isinstance(ws,list) and len(ws)==2,"cross-operation held gate")
        ids={x.get("sessionId") for x in ws}
        require(len(ids)==2 and holder not in ids and all(type(x) is int and x>0 for x in ids),
                "distinct directed waiter SPIDs")
        app=[x for x in ws if x.get("kind")=="APPLICATION_GATE"]
        roles=[x for x in ws if x.get("kind")=="WAREHOUSE_ROLE_KEY"]
        require(len(app)==direct and len(roles)==2-direct
                and all(x.get("blockedBySpid")==holder and x.get("requestStatus")=="WAIT"
                        and x.get("requestMode")=="X" and gate[:32] in x.get("resourceDescription","") for x in app)
                and all(x.get("blockedBySpid") in {y["sessionId"] for y in app}
                        and x.get("requestStatus") in ("WAIT","CONVERT")
                        and x.get("requestMode") in ("U","RangeS-U","X") for x in roles),
                "directed application/role-key wait evidence")

    def fixed(actual,expected):
        require(isinstance(actual,list) and len(actual)==len(expected)
                and all(x is None if y is None else number(x,y) for x,y in zip(actual,expected)),
                "cross-operation literal SQL values")
    def applied(outcome,source):
        guid(source)
        require(outcome.get("status")=="APPLIED" and outcome.get("sourceId")==source,"cross-operation applied source")
    def command(value, compact=False):
        if compact:
            require(isinstance(value,str) and re.fullmatch("[a-f0-9]{32}",value),"compact D3 identity")
            value=str(uuid.UUID(hex=value))
        parsed=guid(value)
        require(parsed not in original_ids,"reused cross-operation command")
        original_ids.add(parsed)
    alloc,load,load_first,d3_first,preserve=rows
    race_trip=guid(alloc.get("raceTrip"))
    require(race_trip!=guid(winner["tripId"]) and guid(alloc.get("raceVehicle"))
            and alloc.get("warehouse")==winner["warehouseId"] and alloc.get("sku")==winner["skuId"]
            and number(alloc.get("quantity"),2),"cross-operation allocation scope")
    command(alloc.get("reserveCommandId")); command(alloc.get("quotaCommandId"))
    ar,br=alloc["aResult"],alloc["bResult"]
    require(Counter((ar.get("status"),br.get("status")))==Counter(("APPLIED","REJECTED")),"A/B winner")
    a_wins=ar["status"]=="APPLIED"
    applied(ar if a_wins else br,alloc["winningSource"])
    require((br if a_wins else ar).get("sourceId","missing") is None
            and alloc.get("sourceCounts")==([1,0] if a_wins else [0,1]),"allocation loser has no source")
    ah=5 if a_wins else 3
    fixed(alloc.get("before"),[10,120000,None,None,10,8,2,3,0,0,0,0,0,0,0,0,0,0,0,0])
    fixed(alloc.get("after"),[10,120000,None,None,10,10,0,ah,0 if a_wins else 2,0,
        0 if a_wins else 2,0,0,0,0,0,0,0,0,0])
    holds=alloc.get("holds")
    require(isinstance(holds,list) and len(holds)==1 and holds[0].get("code")=="LATE"
            and number(holds[0].get("quantity"),2),"new allocation exact lot")
    guid(holds[0].get("lotId")); guid(holds[0].get("rightId"))
    require(load.get("trip")==winner["tripId"] and load.get("right")==winner_right,"load original B right")
    guid(load.get("vehicle"))
    command(load.get("loadCommandId")); command(load.get("receiptCommandId"))
    applied(load["loadResult"],load["loadSource"])
    guid(load.get("receiptSource"))
    require(load.get("receiptCode")=="APPLIED" and number(load.get("receiptQuantity"),2)
            and number(load.get("receiptCost"),24000),"receipt quantity/value")
    fixed(load.get("before"),[10,120000,0,0,10,10,0,ah,5,1,4,0,0,0,0,0,0,0,0,0])
    fixed(load.get("after"),[10,120000,2,24000,10,8,2,ah,5,1,4,1,1,0,0,0,0,0,0,0])
    exit_trips=set()
    for is_load_first,row in ((True,load_first),(False,d3_first)):
        trip=guid(row.get("exitTrip")); guid(row.get("exitVehicle"))
        require(trip not in exit_trips and trip!=race_trip and trip!=guid(winner["tripId"]),"distinct exit trip")
        exit_trips.add(trip)
        guid(row.get("exitRight")); guid(row.get("grantSource"))
        command(row.get("grantCommandId")); command(row.get("loadCommandId")); command(row.get("unloadCommandId"),True)
        applied(row["unloadResult"],row["returnSource"])
        if is_load_first:
            applied(row["exitLoadResult"],row["exitLoadResult"].get("sourceId"))
        else:
            require(row["exitLoadResult"].get("status")=="REJECTED"
                    and row["exitLoadResult"].get("reasonCode")=="TRIP_NOT_PREPARED"
                    and row["exitLoadResult"].get("sourceId","missing") is None,"load after D3")
        q=2 if is_load_first else 0
        require(row.get("lotFacts")==dict(held=2,loaded=q,returned=q),"exact THIRD lot exit")
        fixed(row.get("before"),[10,120000,0,0,10,10,0,ah,2,0,0,0,0,0,0,0,0,0,0,0])
        fixed(row.get("after"),[10,120000,0,0,10,8,2,ah,2,0,0,0,0,0,0,2,2-q,0,0,0])
        require(row.get("replayed") is True and row.get("replaySource")==row["returnSource"]
                and digest_equal(row.get("beforeReplay"),row.get("afterReplay")),"D3 replay no effect")
    require(preserve.get("aBefore")==preserve.get("aAfter")==original_a
            and digest_equal(preserve.get("peerBefore"),preserve.get("peerAfter"))
            and preserve.get("peerBefore")==peer_digest,"cross-operation preserved original A and peer")


PAIR_NEGATIVES = {
    "unapproved-pair": (1,[0,0,0,0,None,None,None,None,0,0]),
    "receive-only": (1,[1,0,0,2,2,24000,None,None,0,0]),
    "gift": (1,[1,1,1,2,2,24000,2,0,1,0]),
}
FIXTURE_NEGATIVES = {
    "qa": {
        "qa-received": (7,[6,72000,6,0,2,0,1,0,0]),
        "qa-approved": (7,[6,72000,6,0,2,0,1,1,0]),
    },
    "expiry": {
        "partial-expiry": (7,[10,120000,10,3,7,6,1]),
        "full-expiry": (1,[10,120000,10,3,7,0,7]),
    },
}


def verify_eligibility(rows, tenant, specs, ids):
    require(isinstance(rows,list) and [row.get("stage") for row in rows]==list(specs),
            "eligibility stage inventory")
    scopes=set()
    trips=set()
    peer=None
    cells=0
    for row in rows:
        quantity,expected=specs[row["stage"]]
        require(row.get("tenant")==tenant and number(row.get("quantity"),quantity)
                and row.get("status")=="REJECTED" and row.get("reasonCode")=="B01B_QUOTA_NOT_ELIGIBLE"
                and row.get("sourceId","missing") is None and number(row.get("sourceCount"),0),
                "ordinary eligibility disposition")
        command=guid(row.get("commandId"))
        require(command not in ids,"reused eligibility command")
        ids.add(command)
        scopes.add((guid(row.get("warehouseId")),guid(row.get("skuId"))))
        trips.add(guid(row.get("tripId")))
        for key in ("before","after"):
            values=row.get(key)
            require(isinstance(values,list) and len(values)==len(expected)
                    and all(x is None if y is None else number(x,y) for x,y in zip(values,expected)),
                    "eligibility independent literal facts")
            cells+=len(expected)
        require(digest_equal(row.get("beforeDigest"),row.get("afterDigest"))
                and digest_equal(row.get("peerBefore"),row.get("peerAfter")),"eligibility effects/peer drift")
        if peer is None: peer=row["peerBefore"]
        require(peer==row["peerBefore"],"eligibility peer changed across stages")
    require(len(scopes)==1 and len(trips)==(2 if "full-expiry" in specs else 1),"eligibility pair/trip scope")
    return cells


def verify_fixture_eligibility(receipt, source, checkout, run, attempt):
    fixture=receipt.get("fixture")
    tenant=receipt.get("tenant")
    require(receipt.get("schema")=="B01E4_ORDINARY_EXISTING_FIXTURE_NEGATIVES_V1"
            and receipt.get("scope")=="SERVICE_SQL_QUALIFICATION_ONLY"
            and receipt.get("complete") is True and tenant in TENANTS and fixture in FIXTURE_NEGATIVES,
            "eligibility fixture schema/scope")
    require(receipt.get("sourceHeadSha")==source and receipt.get("workflowSha")==checkout
            and receipt.get("runId")==run and receipt.get("attempt")==attempt,"eligibility fixture provenance")
    require(isinstance(receipt.get("fixtureNonce"),str) and re.fullmatch("[a-f0-9]{32}",receipt["fixtureNonce"]),
            "eligibility fixture nonce")
    return verify_eligibility(receipt.get("proofs"),tenant,FIXTURE_NEGATIVES[fixture],set())


def verify(receipt, source, checkout, run, attempt):
    require(receipt.get("schema") == "B01E4_ORDINARY_QUOTA_COMPETITION_V1"
            and receipt.get("scope") == "SERVICE_SQL_QUALIFICATION_ONLY", "schema/scope")
    require(receipt.get("complete") is True, "incomplete")
    require(receipt.get("sourceHeadSha") == source and receipt.get("workflowSha") == checkout
            and receipt.get("runId") == run and receipt.get("attempt") == attempt,
            "source/run/attempt")
    require(receipt.get("tenant") in TENANTS, "tenant")
    nonce = receipt.get("fixtureNonce")
    require(isinstance(nonce, str) and re.fullmatch("[a-f0-9]{32}", nonce), "nonce")
    require(receipt.get("columns") == COLUMNS, "literal column inventory")
    observations = receipt.get("observations")
    require(isinstance(observations, list) and all(isinstance(x, dict) for x in observations)
            and Counter(x.get("stage") for x in observations) ==
            Counter({"before": 2, "after": 2, "outcomes": 1, "journal": 1, "negatives":1, "preservation": 1,"cross-operations":1,"eligibility":1}),
            "exact stage inventory")
    get = lambda stage: next(x for x in observations if x["stage"] == stage)
    commands = get("outcomes").get("commands")
    require(isinstance(commands, list) and len(commands) == 2
            and Counter(x.get("status") for x in commands) == Counter(("APPLIED", "REJECTED")),
            "one winner and one loser")
    require(len({guid(x.get("commandId")) for x in commands}) == 2
            and len({guid(x.get("tripId")) for x in commands}) == 2
            and len({guid(x.get("warehouseId")) for x in commands}) == 1
            and len({guid(x.get("skuId")) for x in commands}) == 1
            and all(number(x.get("quantity"), 5) for x in commands),
            "distinct commands/trips, shared warehouse/SKU and fixed quantities")
    winner = next(x for x in commands if x["status"] == "APPLIED")
    loser = next(x for x in commands if x["status"] == "REJECTED")
    source_id = winner.get("sourceId")
    guid(source_id)
    require(winner.get("outcomeCode") == "B_QUOTA_GRANTED"
            and loser.get("reasonCode") == "B01B_QUOTA_NOT_ELIGIBLE"
            and "sourceId" in loser and loser["sourceId"] is None, "exact quota dispositions")
    cells = 0
    for stage in ("before", "after"):
        rows = [x for x in observations if x["stage"] == stage]
        require(all(type(x.get("index")) is int for x in rows)
                and {x["index"] for x in rows} == {0, 1}, "distinct observation indexes")
        for row in rows:
            command = commands[row["index"]]
            require(row.get("tripId") == command["tripId"], "observation trip")
            expected = BEFORE if stage == "before" else WINNER if command is winner else LOSER
            actual = row.get("actual")
            require(isinstance(actual, list) and len(actual) == len(expected)
                    and all(a is None if e is None else number(a, e) for a, e in zip(actual, expected)),
                    "literal physical stock, pool, A/B hold, FEFO and zero financial effects")
            cells += len(expected)
    journal = get("journal").get("rows")
    require(isinstance(journal, list) and len(journal) == 2
            and {x.get("commandId") for x in journal} ==
            {guid(x["commandId"]).hex for x in commands}, "original journal identities")
    for command in commands:
        row = next(x for x in journal if x["commandId"] == guid(command["commandId"]).hex)
        require(row.get("status") == command["status"], "journal outcome")
        if command is winner:
            require(row.get("sourceId") == source_id and row.get("tripId") == winner["tripId"]
                    and number(row.get("granted"), 5), "one exact source/right")
            guid(row.get("rightId"))
        else:
            require(all(k in row and row[k] is None for k in ("sourceId", "rightId", "tripId", "granted")),
                    "rejected command created effects")
    negatives=get("negatives").get("rows")
    expected_negatives={
        "zero":("before-race","REJECTED","QUANTITY_INVALID"),
        "fractional":("before-race","REJECTED","B01B_QUOTA_NOT_ELIGIBLE"),
        "excess-free":("before-race","REJECTED","B01B_QUOTA_NOT_ELIGIBLE"),
        "unknown-sku":("before-race","REJECTED","B01B_QUOTA_NOT_ELIGIBLE"),
        "old-day":("before-race","REJECTED","APP03_B_TRIP_DAY_CLOSED"),
        "wrong-role":("before-race","DENIED","AUTHORIZATION_DENIED"),
        "unassigned-trip":("before-race","DENIED","AUTHORIZATION_DENIED"),
        "stale-warehouse-held":("after-race","REJECTED","C3_STALE_WAREHOUSE_HELD"),
        "missing-opening":("after-race","REJECTED","PHYSICAL_OPENING_REQUIRED"),
        "unconfirmed-opening":("after-race","REJECTED","B01B_VEHICLE_CONFIRMATION_REQUIRED"),
    }
    require(isinstance(negatives,list) and Counter(x.get("label") for x in negatives)==Counter(expected_negatives.keys()),
            "negative inventory")
    ids={guid(x.get("commandId")) for x in negatives}
    require(len(ids)==len(negatives) and not ids.intersection({guid(x["commandId"]) for x in commands}),
            "negative command identities")
    for row in negatives:
        phase,status,reason=expected_negatives[row["label"]]
        require((row.get("phase"),row.get("status"),row.get("reason"))==(phase,status,reason)
                and row.get("expectedReason")==reason
                and row.get("sourceId","missing") is None and number(row.get("sourceCount"),0),
                "negative disposition/source")
        expected=BEFORE if phase=="before-race" else WINNER
        observed=commands[0]["tripId"] if phase=="before-race" else winner["tripId"]
        require(row.get("observedTrip")==observed,"negative observed trip")
        for key in ("before","after"):
            values=row.get(key)
            require(isinstance(values,list) and len(values)==len(expected)
                    and all(a is None if e is None else number(a,e) for a,e in zip(values,expected)),
                    "negative SQL literal oracle")
    preservation = get("preservation")
    guid(preservation.get("aSource"))
    a_before, a_after = preservation.get("aBefore"), preservation.get("aAfter")
    require(isinstance(a_before, dict) and a_before == a_after
            and a_before.get("code") == "EARLY" and number(a_before.get("quantity"), 3),
            "A hold changed")
    guid(a_before.get("rightId"))
    guid(a_before.get("lotId"))
    require(preservation.get("lookupSource") == preservation.get("replaySource") == source_id
            and preservation.get("replayed") is True and preservation.get("conflict") == "CONFLICT",
            "lookup/replay/conflict")
    require(digest_equal(preservation.get("beforeReplay"), preservation.get("afterReplay"))
            and digest_equal(preservation.get("peerBefore"), preservation.get("peerAfter")),
            "replay or peer SQL drift")
    all_ids=ids|{guid(x["commandId"]) for x in commands}
    verify_cross(get("cross-operations"),receipt["tenant"],winner,
                 next(row["rightId"] for row in journal if row["status"]=="APPLIED"),a_before,
                 preservation["peerBefore"],all_ids)
    pair_rows=get("eligibility").get("rows")
    require(verify_eligibility(pair_rows,receipt["tenant"],PAIR_NEGATIVES,all_ids)==60,
            "pair eligibility cells")
    require(all(row["skuId"]!=winner["skuId"] and row["warehouseId"]!=winner["warehouseId"]
                and row["peerBefore"]==preservation["peerBefore"] for row in pair_rows),
            "new pair and unchanged peer")
    require(cells == 80, "matrix completeness")
    return cells


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    args = parser.parse_args()
    checkout, run, attempt = (os.environ[k] for k in
                              ("GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    paths = sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob(
        "**/TestResults/LAB-E02/b01e4-owner-quota-race-tenant-*.json"))
    require(len(paths) == 2, "exact two B01E.4 competition receipts required")
    receipts = [json.loads(p.read_text(encoding="utf-8-sig"), parse_float=Decimal) for p in paths]
    require(Counter(x.get("tenant") for x in receipts) == Counter(TENANTS), "tenant inventory")
    require(len({x.get("fixtureNonce") for x in receipts}) == 2, "reused nonce")
    cells = sum(verify(x, args.source, checkout, run, attempt) for x in receipts)
    require(cells == 160, "two-tenant literal matrix")
    eligibility_paths=sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob(
        "**/TestResults/LAB-E02/b01e4-owner-eligibility-*-tenant-*.json"))
    require(len(eligibility_paths)==4,"exact QA/expiry eligibility receipt inventory")
    eligibility=[json.loads(p.read_text(encoding="utf-8-sig"),parse_float=Decimal) for p in eligibility_paths]
    require(Counter((x.get("fixture"),x.get("tenant")) for x in eligibility)==
            Counter((fixture,tenant) for fixture in FIXTURE_NEGATIVES for tenant in TENANTS),
            "QA/expiry two-tenant inventory")
    require(len({x.get("fixtureNonce") for x in receipts+eligibility})==6,"separate scratch nonce inventory")
    extra=sum(verify_fixture_eligibility(x,args.source,checkout,run,attempt) for x in eligibility)
    require(extra==128,"QA/expiry literal cells")
    print("B01E.4: 160 quota cells; 20 base negatives/800 cells; 8 directed cross-operations/320 cells; "
          "14 eligibility negatives/248 cells (4 separate QA/expiry receipts). NOT trial admission.")


if __name__ == "__main__":
    main()
