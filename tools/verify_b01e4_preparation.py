"""Independent B01E.4 preparation lifecycle raw gate, NOT trial admission."""
import json
import os
from pathlib import Path
import re
import sys

from verify_b01e3_admission import TABLES, TENANTS, index, need, read

MODES = {"CashOnlyB", "MixedAB"}
PHASES = (("start", "2026-11-23T02:00:00Z"),
          ("resume-cutoff", "2026-11-23T03:00:00Z"),
          ("next-day", "2026-11-24T02:00:00Z"))
ROUTES = {
    "/api/synthetic/app03/b-lot-warehouse/quota",
    "/api/synthetic/app03/b-lot-warehouse/open",
    "/api/synthetic/app03/b-lot-warehouse/load",
    "/api/synthetic/app03/b-cash/sales",
    "/api/synthetic/app02d2/b01d/preview",
    "/api/synthetic/app02d2/b01d/sales",
}
REJECTIONS = {"live-cutoff", "wrong-source", "wrong-day", "qualification-resume",
              "wrong-mode-tenant-a", "wrong-mode-tenant-b",
              "absent-mode-tenant-a", "absent-mode-tenant-b",
              "invalid-case-tenant", "empty-case-trip", "unknown-case-trip",
              "wrong-source-case-provision", "live-case-provision", "peer-case-trip",
              "revoked-case-tenant-a", "revoked-case-tenant-b",
              "old-day-case-tenant-a", "old-day-case-tenant-b"}


def verify(folder, source, head, run_id, attempt):
    receipt = read(folder / "preparation-review.json")
    mode, nonce = receipt["mode"], receipt["runId"]
    need(mode in MODES and mode == folder.parent.name, "mode inventory")
    need(re.fullmatch(r"[0-9a-f]{32}", nonce) and nonce == folder.name, "nonce mismatch")
    need(receipt["schema"] == "B01E4_PREPARATION_LIFECYCLE_V1"
         and receipt["status"] == "PREPARATION_VERIFIED" and receipt["removed"] is True
         and receipt["ownerLotWriteAdmission"] == "DISABLED"
         and receipt["physicalOwnerTrial"] == "NOT_VERIFIED", "scope or result mismatch")
    need((receipt["source"], receipt["sourceHeadSha"], receipt["workflowRunId"],
          receipt["workflowAttempt"]) == (source, head, run_id, attempt),
         "source/run/attempt mismatch")
    need(len(receipt["rejections"]) == len(REJECTIONS)
         and set(receipt["rejections"]) == REJECTIONS, "negative lifecycle inventory")
    stages = receipt["stages"]
    need([s["phase"] for s in stages] == [p for p, _ in PHASES], "phase inventory")
    first = stages[0]
    need(re.fullmatch(r"http://127\.0\.0\.1:\d+", first["webOrigin"]), "non-loopback origin")
    for i, ((phase, clock), stage) in enumerate(zip(PHASES, stages)):
        need(stage == read(folder / (phase + "-sql.json")), "raw stage differs")
        need(stage["clockUtc"] == clock and stage["webOrigin"] == first["webOrigin"]
             and stage["apiExited"] is True and stage["viteExited"] is True
             and stage["noQualificationCredentials"] is True, "lifecycle mismatch")
        need(stage["oldCredentialStatuses"] == ([401] * 4 if i else []), "old credentials")
        for key in ("apiPid", "vitePid"):
            need(type(stage[key]) is int and stage[key] > 0, "bad PID")
            if i:
                need(stage[key] != stages[i - 1][key], "host not replaced")
        need(stage["apiPid"] != stage["vitePid"], "host PIDs overlap")
        need(stage["beforeDatabases"] == stage["afterDatabases"] == first["afterDatabases"],
             "database identity changed")
        dbs = index(stage["afterDatabases"], lambda row: row["tenantId"], TENANTS)
        for tenant, db in dbs.items():
            need(db["name"] == "Fmcg_App00_" + nonce + "_" + tenant[-1].upper()
                 and db["runId"] == nonce and db["createdSource"] == source
                 and db["mode"] == mode and type(db["databaseId"]) is int
                 and db["databaseId"] > 0 and bool(db["createdAt"]), "SQL marker mismatch")
        need(dbs[TENANTS[0]]["databaseId"] != dbs[TENANTS[1]]["databaseId"], "same tenant database")
        need(stage["denials"] == read(folder / (phase + "-denials.json")), "raw denial mismatch")
        denials = index(stage["denials"], lambda row: (row["tenant"], row["route"]),
                        {(t, route) for t in TENANTS for route in ROUTES})
        need(all(row["status"] == 404 for row in denials.values()), "restricted route exposed")
        before, after = stage["beforeBusiness"], stage["afterBusiness"]
        need(before == after, "business effects changed")
        facts = index(before, lambda row: (row["tenant"], row["table"]),
                      {(t, table) for t in TENANTS for table in TABLES})
        need(all(type(row["rows"]) is int and row["rows"] >= 0
                 and re.fullmatch(r"[0-9A-Fa-f]{64}", row["sha256"]) for row in facts.values()),
             "invalid SQL digest")
        if i == 1:
            need(before == first["afterBusiness"], "same-day Resume changed business rows")
    cutoff = receipt["cutoffProof"]
    need(cutoff["before"] == PHASES[0][1] and cutoff["after"] == cutoff["retry"] == PHASES[1][1],
         "bounded cutoff or same-day retry mismatch")
    need(cutoff["beforeBusiness"] == cutoff["afterBusiness"] == first["afterBusiness"],
         "cutoff changed protected rows")
    proofs = receipt["caseProofs"]
    need(proofs == read(folder / "case-role-provision.json"), "raw CASE proof mismatch")
    by_tenant = index(proofs, lambda p: p["tenant"], TENANTS)
    role_tables = {"App02ActorRoleGrant", "App05TripOperator"}
    for tenant, proof in by_tenant.items():
        trip = proof["tripId"]
        need(re.fullmatch(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", trip)
             and trip.replace("-", "") != "0"*32, "invalid CASE trip")
        maker = "trial-case-maker-" + trip.replace("-", "")
        checker = "trial-case-checker-" + trip.replace("-", "")
        grants = index(proof["grants"], lambda row: row["actorId"], {maker, checker})
        for actor, role in ((maker, "cashier_supervisor"), (checker, "case_checker")):
            need(grants[actor] == dict(actorId=actor, roleCode=role, isActive=True,
                                      changedBy="b01e4-dev-case-provision"), "CASE grant mismatch")
        scopes = index(proof["scopes"], lambda row: row["actorId"], {maker, checker})
        need(all(row == dict(actorId=actor, tripId=trip, isActive=True)
                 for actor, row in scopes.items()), "CASE scope mismatch")
        need(proof["after"] == proof["afterReplay"], "provision replay changed rows")
        before = index(proof["before"], lambda row: (row["tenant"], row["table"]),
                       {(t, table) for t in TENANTS for table in role_tables})
        after = index(proof["after"], lambda row: (row["tenant"], row["table"]),
                      {(t, table) for t in TENANTS for table in role_tables})
        for key, old in before.items():
            new = after[key]
            need(all(type(r["rows"]) is int and r["rows"] >= 0
                     and re.fullmatch(r"[0-9A-Fa-f]{64}", r["sha256"]) for r in (old,new)),
                 "invalid CASE table digest")
            if key[0] != tenant:
                need(old == new, "CASE peer role effect")
            else:
                need(new["rows"] == old["rows"] + 2 and new["sha256"] != old["sha256"],
                     "CASE role row delta mismatch")
        need(proof["revokedRetryDenied"] is True and proof["revocationPersisted"] is True,
             "CASE revocation not preserved")
    need(len({p["tripId"] for p in proofs}) == 2, "same CASE trip across tenants")
    return nonce


def main():
    env = tuple(os.environ[k] for k in
                ("GITHUB_SHA", "APP03_SOURCE_HEAD_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    need(all(env), "missing hosted provenance")
    receipts = list(Path("TestResults/b01e4-preparation").glob("*/*/preparation-review.json"))
    need(len(receipts) == 2 and {p.parent.parent.name for p in receipts} == MODES,
         "exact two preparation modes required")
    nonces = {verify(p.parent, *env) for p in receipts}
    need(len(nonces) == 2, "reused preparation nonce")
    print("B01E.4 preparation: 2 modes, 6 lifecycle stages, 72 restricted-route denials; NOT admission.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, TypeError) as exc:
        print(f"B01E.4 preparation raw gate FAILED: {exc}", file=sys.stderr)
        sys.exit(1)
