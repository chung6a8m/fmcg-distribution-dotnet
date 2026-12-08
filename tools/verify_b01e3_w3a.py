"""Fail-closed, literal W3A two-tenant synthetic SQL receipt verification.

This reads SQL facts captured by xUnit in independent nonce-owned LocalDB
databases. It is not product/browser/PREPROD or real-cash acceptance.
"""
import argparse
from collections import Counter
from decimal import Decimal
import hashlib
import json
import os
from pathlib import Path
import re

TENANTS = ("tenant-a", "tenant-b")
EXPECTED = {
    "sold": 4, "collected": 80000, "applied": 80000,
    "outstanding": 0, "custody": 80000, "issued": 4,
    "early": 4, "late": 0, "counted": 2, "pending": 1, "fund": 0,
    "fundEffects": 0, "cashierAcceptances": 0, "quotaConsumed": 4,
    "ledgerQuotaConsumed": 4, "ledgerCogs": 48000,
}


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def verify(receipt, source, checkout, run, attempt):
    require(receipt.get("schema") == "B01E3_W3A_ATOMIC_CASH_SQL_V1", "schema")
    require(receipt.get("complete") is True, "incomplete")
    require(receipt.get("sourceHeadSha") == source and receipt.get("workflowSha") == checkout
            and str(receipt.get("runId")) == run and str(receipt.get("attempt")) == attempt,
            "source/run identity")
    tenant = receipt.get("tenant")
    require(tenant in TENANTS, "tenant")
    nonce = receipt.get("fixtureNonce")
    require(isinstance(nonce, str) and re.fullmatch("[a-f0-9]{32}", nonce), "nonce")
    observations = receipt.get("observations")
    require(isinstance(observations, list) and len(observations) == 2
            and Counter(o.get("stage") for o in observations) ==
            Counter(("rollback", "posted-atomic")), "stages")
    o = {row["stage"]: row for row in observations}
    rollback = o["rollback"]
    require(rollback.get("error") == 51997, "controlled SQL rollback")
    before, after = rollback.get("beforeFault"), rollback.get("afterFault")
    require(isinstance(before, str) and re.fullmatch("[A-F0-9]{64}", before)
            and before == after, "rollback did not restore all business SQL tables")
    posted = o["posted-atomic"]
    require(posted.get("tenant") == tenant and posted.get("replay") is True, "replay scope")
    require(isinstance(posted.get("source"), str)
            and posted.get("lookupSource") == posted["source"]
            and posted.get("lookupCode") == "B01E3_W3A_POSTED"
            and posted.get("rejectedLookupCode") == "B01E3_W3A_REJECTED"
            and posted.get("legacyLookupMissing") is True, "original outcome profile/source")
    peer_before, peer_after = posted.get("peerBefore"), posted.get("peerAfter")
    require(isinstance(peer_before, str) and re.fullmatch("[A-F0-9]{64}", peer_before)
            and peer_before == peer_after, "peer SQL drift")
    money = posted.get("values")
    require(isinstance(money, dict) and set(money) == set(EXPECTED)
            and all(Decimal(str(money[k])) == Decimal(v) for k, v in EXPECTED.items()),
            "literal independent SQL stock/AR/custody/FEFO oracle")
    stock = posted.get("stock")
    require(isinstance(stock, dict) and
            Decimal(str(stock.get("quantity"))) == 0 and
            Decimal(str(stock.get("value"))) == 0, "vehicle not fully issued")
    race = posted.get("race")
    require(isinstance(race, list) and len(race) == 2
            and Counter(x.get("status") for x in race) == Counter(("APPLIED", "REJECTED"))
            and any(x.get("status") == "APPLIED"
                    and x.get("outcomeCode") == "B01E3_W3A_POSTED" for x in race)
            and any(x.get("status") == "REJECTED"
                    and x.get("outcomeCode") == "B01E3_W3A_REJECTED"
                    and x.get("reasonCode") == "B_QUOTA_INSUFFICIENT" for x in race),
            "two-command concurrent quota gate")
    rows = posted.get("rows")
    require(isinstance(rows, list) and len(rows) == 2, "sale/witness cardinality")
    command_ids = set()
    refs = set()
    for row in rows:
        require(row.get("actorId") == row.get("verifiedBy") == "b01b-sales"
                and row.get("commandStatus") == "APPLIED"
                and row.get("outcomeCode") == "B01E3_W3A_POSTED"
                and row.get("verificationStatus") == "VERIFIED", "writer count provenance")
        require(row.get("tripId") == posted.get("trip")
                and isinstance(row.get("customerId"), str)
                and isinstance(row.get("shipToSnapshotId"), str), "source scope")
        producer, command, ref = (row.get(k) for k in ("producerId", "commandId", "evidenceRef"))
        require(producer == "b01b-sales" and isinstance(command, str)
                and isinstance(ref, str), "command identity")
        digest = hashlib.sha256((tenant + "\0" + producer + "\0" + command).encode()).hexdigest().upper()
        require(ref == "B01E3-W3A-" + digest, "cash ref is not server-bound SHA-256")
        require(Decimal(str(row.get("verifiedAmount"))) == 40000
                and Decimal(str(row.get("receivedAmount"))) == 40000
                and Decimal(str(row.get("appliedAmount"))) == 40000
                and Decimal(str(row.get("payableAmount"))) == 40000
                and Decimal(str(row.get("baseQuantity"))) == 2
                and Decimal(str(row.get("costAmount"))) == 24000,
                "one-sale SQL payment/delivery/COGS")
        command_ids.add(command)
        refs.add(ref)
    require(len(command_ids) == len(refs) == 2, "duplicate command/evidence ref")
    require(len({row.get("sourceId") for row in rows}) == 2
            and any(row.get("commandId") == posted.get("originalCommandId")
                    and row.get("sourceId") == posted["source"] for row in rows)
            and all(isinstance(row.get("sourceId"), str) for row in rows),
            "original command/source linkage")
    return len(EXPECTED) + len(rows) * 6


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    args = parser.parse_args()
    checkout, run, attempt = (os.environ[k] for k in
                              ("GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    paths = sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob(
        "**/TestResults/LAB-E02/b01e3-w3a-tenant-*.json"))
    require(len(paths) == 2, "expected exactly two W3A xUnit LocalDB SQL receipts")
    receipts = [json.loads(p.read_text(encoding="utf-8-sig"), parse_float=Decimal)
                for p in paths]
    require(Counter(r.get("tenant") for r in receipts) == Counter(TENANTS),
            "missing/duplicate tenant")
    require(len({r.get("fixtureNonce") for r in receipts}) == 2, "scratch nonce reused")
    cells = sum(verify(r, args.source, checkout, run, attempt) for r in receipts)
    require(cells == 56, "literal matrix completeness")
    print("W3A: 2/2 tenant receipts, 56/56 literal SQL cells and source-bound writer cash references.")


if __name__ == "__main__":
    main()
