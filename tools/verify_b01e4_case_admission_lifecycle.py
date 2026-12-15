"""Independent raw gate for the internal B01E.4 CASE admission lifecycle."""
import json
import os
from pathlib import Path
import re

MODES = {"CashOnlyB", "MixedAB"}
TENANTS = {"tenant-a", "tenant-b"}
VERSION = "B01E4_CASE_WORK_V1"
TABLES = {"PhysicalStockBalance", "StockPool", "StockRight", "BusinessCommand",
          "BusinessSource", "LedgerEffect", "SaleDelivery", "CashReceipt",
          "B01E3CashDiscrepancy", "B01E3CashDiscrepancyAction"}
ROUTES = {"/api/synthetic/app03/b-lot-warehouse/quota",
          "/api/synthetic/app03/b-lot-warehouse/load", "/api/synthetic/app03/b-cash/sales"}


def need(ok, reason):
    if not ok:
        raise ValueError(reason)


def index(rows, key, expected):
    values = {key(row): row for row in rows}
    need(len(values) == len(rows) and set(values) == expected, "inventory")
    return values


def verify(doc, mode, nonce, checkout, source, run, attempt, signed=False):
    need(mode in MODES and re.fullmatch(r"[0-9a-f]{32}", nonce)
         and all(re.fullmatch(r"[0-9a-f]{40}", sha) for sha in (checkout, source))
         and run.isdecimal() and attempt.isdecimal(), "context")
    need((doc["schema"], doc["mode"], doc["runId"], doc["source"], doc["sourceHeadSha"],
          doc["workflowRunId"], doc["workflowAttempt"], doc["admissionVersion"]) ==
         ("B01E4_SIGNED_CASE_ISSUER_V1" if signed else "B01E4_CASE_ADMISSION_LIFECYCLE_V1",
          mode, nonce, checkout, source, run, attempt, VERSION), "identity")
    need(doc["status"] == "LIFECYCLE_VERIFIED" and doc["removed"] is True
         and doc["ownerLotWriteAdmission"] == "DISABLED"
         and doc["signedCaseWork"] == ("CANDIDATE_ISSUER_VERIFIED" if signed else "NOT_ISSUED")
         and doc["physicalOwnerTrial"] == "NOT_VERIFIED", "scope")
    need(doc["rejections"] == ["public-resume", "ordinary-observer-resume", "wrong-source", "stripped-manifest", "peer-version-mismatch"] + (["public-case-provision"] if signed else []), "negative inventory")
    stages = doc["stages"]
    need([s["phase"] for s in stages] == ["start", "resume", "next-day"], "stage inventory")
    previous = None
    for i, stage in enumerate(stages):
        need(stage["clockUtc"] == ("2026-11-23T02:00:00Z" if i < 2 else "2026-11-24T02:00:00Z"), "clock")
        before = index(stage["before"], lambda row: row["tenant"], TENANTS)
        need(stage["before"] == stage["after"] and stage["before"] == stages[0]["before"], "DB identity")
        for tenant, marker in before.items():
            need(marker["tenantId"] == tenant and marker["database"] == "Fmcg_App00_" + nonce +
                 ("_A" if tenant == "tenant-a" else "_B") and marker["runId"] == nonce
                 and marker["createdSource"] == checkout and marker["mode"] == mode
                 and marker["admissionVersion"] == VERSION and type(marker["databaseId"]) is int
                 and marker["databaseId"] > 0 and marker["createdAt"], "marker")
        need(len({m["databaseId"] for m in before.values()}) == 2, "DB isolation")
        protected = index(stage["beforeBusiness"], lambda row: (row["tenant"], row["table"]),
                          {(t, table) for t in TENANTS for table in TABLES})
        need(stage["beforeBusiness"] == stage["afterBusiness"], "business drift")
        need(all(type(r["rows"]) is int and r["rows"] >= 0 and
                 re.fullmatch(r"[0-9a-fA-F]{64}", r["sha256"]) for r in protected.values()), "digest")
        denials = index(stage["denials"], lambda row: (row["tenant"], row["route"]),
                        {(t, route) for t in TENANTS for route in ROUTES})
        need(all(row["status"] == 404 for row in denials.values()), "restricted route")
        need(stage["oldCredentialStatuses"] == ([] if i == 0 else [401]*4), "credential rotation")
        need(all(type(stage[k]) is int and stage[k] > 0 for k in
                 ("apiPid", "vitePid", "apiStart", "viteStart", "apiExit", "viteExit"))
             and stage["apiPid"] != stage["vitePid"]
             and stage["apiStart"] < stage["apiExit"] and stage["viteStart"] < stage["viteExit"], "process identity")
        if previous is not None:
            need(previous <= min(stage["apiStart"], stage["viteStart"]), "process overlap")
        previous = max(stage["apiExit"], stage["viteExit"])
    need(stages[0]["afterBusiness"] == stages[1]["beforeBusiness"], "same-day resume drift")
    if signed:
        verify_signed(doc, mode, nonce)
    return nonce


def verify_signed(doc, mode, nonce):
    roles = {"App02ActorRoleGrant", "App05TripOperator"}
    cash = {"CashHandoverOffer", "CashHandoverAcceptance", "B01E3CashDiscrepancyRecount", "CashierCountEvidence"}
    def digests(rows, tables):
        indexed = index(rows, lambda r: (r["tenant"], r["table"]), {(t, a) for t in TENANTS for a in tables})
        need(all(type(r["rows"]) is int and r["rows"] >= 0 and re.fullmatch(r"[0-9a-fA-F]{64}", r["sha256"])
                 for r in indexed.values()), "signed digest")
        return indexed
    provisions = index(doc["provisionProofs"], lambda r: r["tenant"], TENANTS)
    proofs = index(doc["signedProofs"], lambda r: r["tenant"], TENANTS)
    stale = index(doc["staleProofs"], lambda r: r["tenant"], TENANTS)
    need(len({p["trip"] for p in proofs.values()}) == 2, "trip isolation")
    for tenant, p in proofs.items():
        trip = p["trip"]
        need(re.fullmatch(r"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}", trip)
             and trip.replace("-", "") != "0"*32, "trip identity")
        for label, role in (("maker", "cashier_supervisor"), ("checker", "case_checker")):
            b = p[label+"Session"]
            need(b["tenantId"] == tenant and b["actorId"] == "trial-case-"+label+"-"+trip.replace("-", "")
                 and b["sessionId"] == nonce and b["businessDate"] == "2026-11-23"
                 and b["trialCaseWork"] == {"tripId": trip, "roleCode": role, "mode": mode}
                 and b["cashDiscrepancyWork"] is True and all(b[k] is False for k in
                     ("sales", "warehouse", "ownerBLotWarehouse", "ownerBAddressBinding", "ownerBCashProposal", "ownerBCashChecker")),
                 "signed session")
            need(p[label+"List"] == [] and p[label+"Guards"] == [401]*4, "list/route")
        need(p["prepDenied"] == 401 and all(p[k] == 403 for k in
             ("ordinaryDenied", "crossTrip", "makerWrong", "checkerWrong", "revokedMaker", "revokedChecker"))
             and all(p[k] is True for k in ("peerDenied", "unknownDenied", "makerReissueDenied", "checkerReissueDenied")),
             "signed authority")
        role_before = digests(p["roleBefore"], roles)
        role_after = digests(p["roleAfter"], roles)
        need(role_before == digests(p["roleBeforeRevocation"], roles), "pre-revocation role drift")
        changed = (tenant, "App02ActorRoleGrant")
        need(all(role_before[k] == role_after[k] for k in role_before if k != changed)
             and role_before[changed]["rows"] == role_after[changed]["rows"]
             and role_before[changed]["sha256"] != role_after[changed]["sha256"], "role drift")
        v = p["roleVersionProof"]
        need(v["actor"] == "trial-case-checker-"+trip.replace("-", "")
             and all(re.fullmatch(r"[0-9A-F]{16}", v[k]) for k in ("before", "revoked", "after"))
             and v["before"] < v["revoked"] < v["after"]
             and re.fullmatch(r"[0-9A-F]{64}", v["logicalBefore"])
             and v["logicalBefore"] == v["logicalAfter"], "scoped rowversion")
        need(digests(p["cashBefore"], cash) == digests(p["cashAfter"], cash), "cash drift")
        q = provisions[tenant]
        before, after, replay = (digests(q[k], roles) for k in ("before", "after", "replay"))
        need(q["trip"] == trip and after == replay and all(after[k] == before[k] for k in after if k[0] != tenant)
             and all(after[(tenant, t)]["rows"] == before[(tenant, t)]["rows"] + 2 for t in roles), "provision isolation/replay")
        n = stale[tenant]
        need(n["trip"] == trip and n["statuses"] == [401, 401] and n["makerDenied"] is True and n["checkerDenied"] is True,
             "stale credential")


def main():
    env = tuple(os.environ[k] for k in
                ("GITHUB_SHA", "APP03_SOURCE_HEAD_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    receipts = list(Path("TestResults/b01e4-case-admission-lifecycle").glob("*/*/case-admission-lifecycle.json"))
    need(len(receipts) == 2 and {p.parent.parent.name for p in receipts} == MODES, "two modes")
    nonces = {verify(json.loads(p.read_text(encoding="utf-8-sig")), p.parent.parent.name, p.parent.name, *env)
              for p in receipts}
    need(len(nonces) == 2, "reused nonce")
    print("B01E.4 CASE admission lifecycle: 2 modes, 6 stages, 36 route denials; NOT Owner admission.")
    signed = list(Path("TestResults/b01e4-signed-case-issuer").glob("*/*/case-admission-lifecycle.json"))
    need(len(signed) == 2 and {p.parent.parent.name for p in signed} == MODES, "signed modes")
    signed_nonces = {verify(json.loads(p.read_text(encoding="utf-8-sig")), p.parent.parent.name,
                            p.parent.name, *env, signed=True) for p in signed}
    need(len(signed_nonces) == 2 and not nonces & signed_nonces, "signed nonce isolation")
    print("B01E.4 signed CASE issuer: four tenant/mode arms, eight scoped identities, empty CASE lists and role/revocation/stale guards. NOT positive CASE posting or Owner admission.")


if __name__ == "__main__":
    main()
