"""Require actual Chromium UI steps on the same nonce as the E3 SQL receipts."""
import argparse
from collections import Counter
from decimal import Decimal
import json
import os
from pathlib import Path

from verify_b01e1_sql import require
from verify_b01e3_witness_sql import verify

COMMON = {
    "browser-price-propose", "browser-price-approve", "witness-select", "witness-bind",
    "witness-propose", "witness-verify", "sale", "offer", "accept", "return",
    "accounting-receive", "accounting-post", "reconcile", "close", "owner-report",
    "browser-restart-owner",
}
MIXED = {
    "assign-a", "day2-bind", "day2-transfer", "day2-open-a", "day2-load-a", "day2-deliver-a",
    "day2-unload", "day2-accounting-receive", "day2-accounting-post", "day2-reconcile", "day2-close",
}

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"), parse_float=Decimal)

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    args = parser.parse_args()
    checkout, run, attempt = (os.environ[k] for k in ("GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    receipts = [read(p) for p in Path("tests/FmcgDms.Api.Tests/bin/Release").glob("**/TestResults/LAB-E02/b01e3-browser-*.json")]
    require(len(receipts) == 4 and Counter((r["tenant"], r["mixed"]) for r in receipts) ==
            Counter((t, m) for t in ("tenant-a", "tenant-b") for m in (False, True)), "browser arm inventory")
    require(len({r["fixtureNonce"] for r in receipts}) == 4, "distinct browser nonces")
    root = Path("web/test-results/b01e3-browser")
    require({p.name for p in root.iterdir() if p.is_dir()} == {r["fixtureNonce"] for r in receipts}, "browser folder inventory")
    for r in receipts:
        verify(r, args.source, checkout, run, attempt)
        require(r["browserVerify"] is True, "browser variant required")
        o = {x["stage"]: x["result"] for x in r["observations"]}
        files = list((root / r["fixtureNonce"]).glob("*.json"))
        steps = {p.stem: read(p) for p in files}
        require(len(steps) == len(files) and set(steps) == COMMON | (MIXED if r["mixed"] else set()), "exact UI step inventory")
        day1_pid = steps["sale"]["apiPid"]
        day2_pid = steps["browser-restart-owner"]["apiPid"]
        require(day1_pid > 0 and day2_pid > 0 and day1_pid != day2_pid, "real verifier restart")
        for name, b in steps.items():
            require(b["schema"] == "B01E3_BROWSER_STEP_V1" and b["completed"] is True and
                    b["disposition"] == "UI_HTTP_OBSERVED" and b["stage"] == name and
                    b["nonce"] == r["fixtureNonce"] and b["tenant"] == r["tenant"] and
                    (b["sourceHeadSha"], b["workflowSha"], b["runId"], b["attempt"]) == (args.source, checkout, run, attempt) and
                    b["httpStatus"] == 200 and b["response"] == o[name], "UI/SQL observation binding: " + name)
            require(b["transport"] == {"requests": 1, "responses": [200], "failedRequests": 0}, "one original browser exchange: " + name)
            require(b["apiPid"] == (day2_pid if name.startswith("day2-") or name == "browser-restart-owner" else day1_pid), "same process per business day")
            require(b["origin"].startswith("http://127.0.0.1:") and b["ui"].startswith("/"), "isolated browser origin")
            if name in {"witness-bind", "witness-propose", "witness-verify"}:
                require(b["ui"] == "/qualification/b01e3", "isolated witness form")
            else:
                require(b["ui"].startswith("/work/"), "actual workspace")
        identity = o["witness-identity"]
        for stage, key in (("witness-select","select"),("witness-bind","binding"),("witness-propose","propose"),("witness-verify","approval")):
            original = steps[stage]["request"]
            for k,v in identity[key].items():
                require(original.get(k) == v, "browser original witness: " + stage + "/" + k)
        require(steps["browser-price-approve"]["response"]["id"] == r["plan"], "approved browser quote")
        require(steps["sale"]["response"]["sourceId"] == r["source"], "browser sale source")
        require(steps["witness-verify"]["actor"] == "b01e1-accountant" and steps["witness-propose"]["actor"] == "b01b-sales", "independent verification actors")
        require(steps["browser-price-approve"]["actor"] != steps["browser-price-propose"]["actor"] and
                steps["offer"]["actor"] == "b01b-sales" and steps["accept"]["actor"] == "b01b-cashier" and
                steps["return"]["actor"] == "b01b-warehouse" and steps["close"]["actor"] == "b01e1-ops" and
                steps["owner-report"]["actor"] == "b01e1-owner", "role chain")
        if r["mixed"]:
            ids = o["day2-identity"]
            for name in ("day2-open-a", "day2-load-a", "day2-deliver-a"):
                b = steps[name]
                delivery = name == "day2-deliver-a"
                role = "sales" if delivery else "warehouse"
                actor = "b01b-" + role
                prefix = "/api/synthetic/app02c" + ("4" if delivery else "3")
                trip = prefix + "/trips/" + ids["nextTrip"]
                expected = {"/api/synthetic/app02c2/session", prefix + "/trips"}
                expected.update({trip + "/lines", trip + "/ar", trip + "/cases"} if delivery else {trip + "/rights"})
                reads = b["readDependencies"]
                require({x["route"] for x in reads} == expected and all(x["status"] == 200 for x in reads),
                        "actual workspace dependency reads: " + name)
                require(b["workspaceTripSelection"] == {"matchingControls": 1, "selectedTripId": ids["nextTrip"]},
                        "actual selected successor trip: " + name)
                admission = b["workspaceAdmission"]
                require(admission["tenantId"] == r["tenant"] and admission["actorId"] == b["actor"] == actor and
                        admission["sessionId"] == r["fixtureNonce"] and admission["role"] == role and
                        admission["tripId"] == ids["nextTrip"] and
                        admission["rowId"] == ids["nextManifest" if delivery else "nextRight"],
                        "successor workspace identity: " + name)
                if delivery:
                    require(admission["available"] == 3 and admission["shipToVersion"] == b["request"]["shipToVersion"],
                            "successor delivery readiness")
                else:
                    require(admission["warehouseHeld"] == 3 and
                            admission["vehicleOpeningRequired"] == (name == "day2-open-a"), "successor opening readiness")
            require(steps["day2-deliver-a"]["response"]["sourceId"] == ids["nextSource"], "successor browser delivery")
    print("B01E.3: 4/4 isolated positive browser role journeys and exact SQL oracle verified; ordinary Owner lot-write remains disabled.")

if __name__ == "__main__":
    main()
