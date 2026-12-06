"""W2 raw-gate mutant regression. These tests never substitute for SQL/Chromium."""
import base64
import copy
import hashlib
import importlib.util
import json
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("w2", Path("tools/verify_b01e3_w2.py"))
w2 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w2)

RUN = "1" * 32
SHA = "a" * 40
CHECKOUT = "b" * 40
G = lambda n: f"{n * 8}-{n * 4}-4{n * 3}-8{n * 3}-{n * 12}"


def fixture():
    subjects, browsers, sql, replays = [], [], [], []
    for tenant in sorted(w2.TENANTS):
        suffix = "1" if tenant == "tenant-a" else "2"
        customer, trip, selection = G(suffix), G("3" if suffix == "1" else "4"), G("5" if suffix == "1" else "6")
        snapshot, address, proposal = G("7" if suffix == "1" else "8"), G("9" if suffix == "1" else "a"), G("b" if suffix == "1" else "c")
        subject = {
            "tenant": tenant, "actor": "sales-" + suffix, "trip": trip,
            "customer": customer, "selection": selection,
            "snapshot": snapshot, "addressCommand": address
        }
        subjects.append(subject)
        original = dict(commandId=proposal, tripId=trip, customerId=customer,
                        selectionId=selection, shipToSnapshotId=snapshot,
                        outletId=None, currency="VND", amount=20000, counted=True)
        raw = json.dumps(original, separators=(",", ":"))
        expected_hash = base64.b64encode(
            hashlib.sha256(("B01E3_CASH_PROPOSE\n" + raw).encode()).digest()
        ).decode()
        address_raw = json.dumps(dict(commandId=address, tripId=trip, customerId=customer,
                                      selectionId=selection, outletId=None), separators=(",", ":"))
        address_hash = base64.b64encode(
            hashlib.sha256(("B01E3_ADDRESS_BIND\n" + address_raw).encode()).digest()
        ).decode()
        replays.append(dict(tenant=tenant, commandId=proposal, originalAmount=20000, changedAmount=21000,
                            replayStatus=200, conflictStatus=409,
                            replayBody=dict(httpStatus=200, code="APPLIED", id=proposal, replayed=True),
                            conflictBody=dict(httpStatus=409, code="COMMAND_PAYLOAD_CONFLICT")))
        for phase, posts in [("propose", 1), ("resume", 0)]:
            browsers.append({
                **subject, "runId": RUN, "phase": phase, "proposalCommand": proposal,
                "requestJson": raw, "posts": posts, "lookups": 1, "status": "PASS"
            })
            sql.append({
                **subject, "phase": "proposed" if phase == "propose" else "resumed",
                "proposalCommand": proposal, "actor": subject["actor"], "amount": 20000,
                "currency": "VND", "verificationStatus": "PENDING", "verifiedBy": None,
                "verifiedAtUtc": None, "paymentMethod": "CASH", "addressHashBase64": address_hash,
                "reference": "B01E3-CASH-" + proposal.replace("-", ""),
                "hashMatches": True, "requestHashBase64": expected_hash,
                "proposalRows": 1, "appliedProposals": 1, "verificationCommands": 0, "cashReceipts": 0,
                "arRows": 0, "sales": 0, "peerRows": 0
            })
    identities = [{
        "name": f"Fmcg_App00_{RUN}_{t[-1:]}",
        "owner": RUN, "nonce": RUN, "boundTenant": t, "databaseId": i + 10
    } for i, t in enumerate(sorted(w2.TENANTS))]
    denials = []
    for (kind, expected, actual), n in w2.DENIALS.items():
        if kind == "old-host-token":
            for stage in (2, 3):
                for tenant, role in (("tenant-a", "sales"), ("tenant-b", "sales"), ("tenant-a", "warehouse")):
                    denials.append(dict(kind=kind, tenant=tenant, stage=stage, credentialRole=role,
                                        method="GET", transport="VITE_PROXY", path="/api/synthetic/app03/session",
                                        expected=expected, actual=actual))
            continue
        for subject in subjects:
            tenant = subject["tenant"]
            first = next(b for b in browsers if b["tenant"] == tenant and b["phase"] == "propose")
            path = (w2.API + "/trips" if kind == "default-off"
                    else w2.API + "/verify" if kind in ("no-verify-default", "ordinary-checker-absent")
                    else "/__b01e3-witness/verify" if kind == "isolated-checker-absent"
                    else w2.API + "/trips/" + subject["trip"] if kind == "warehouse-read-not-writer"
                    else w2.API + "/trips/" + G("d") + "/commands/" + first["proposalCommand"]
                    if kind == "wrong-trip-original-outcome" else w2.API + "/proposals")
            direct = kind in ("ordinary-checker-absent", "isolated-checker-absent")
            method = "GET" if kind in ("default-off", "no-verify-default", "warehouse-read-not-writer",
                                       "wrong-trip-original-outcome") else "POST"
            denials.append(dict(kind=kind, expected=expected, actual=actual, tenant=tenant,
                                stage=1 if kind in ("default-off", "no-verify-default") else 2,
                                credentialRole=None, method=method, transport="API_DIRECT" if direct else "VITE_PROXY",
                                path=path))
    table_states = [dict(tenant=t, table=table, rows=0, sha256="a" * 64)
                    for t in sorted(w2.TENANTS) for table in sorted(w2.UNCHANGED)]
    return {
        "schema": "B01E3_W2_PENDING_V2", "sourceHeadSha": SHA, "source": CHECKOUT,
        "workflowRunId": "123", "workflowAttempt": "1", "runId": RUN,
        "status": "COMPLETE", "removed": True, "noEffects": True,
        "checkerAuthority": "OWNER_DECISION_REQUIRED",
        "verificationAllowed": False, "saleAllowed": False,
        "subjects": subjects, "browsers": browsers, "sql": sql, "denials": denials, "replays": replays,
        "tableStatesBefore": table_states, "tableStatesAfter": copy.deepcopy(table_states),
        "databases": [copy.deepcopy(identities) for _ in range(3)],
        "processes": [
            {"action": "Start", "qualified": False, "apiPid": 1, "vitePid": 4},
            {"action": "Resume", "qualified": True, "apiPid": 2, "vitePid": 5},
            {"action": "Resume", "qualified": True, "apiPid": 3, "vitePid": 6},
        ]
    }


class RawW2VerifierTests(unittest.TestCase):
    def test_complete_synthetic_reference_and_negative_mutants(self):
        valid = fixture()
        self.assertTrue(w2.validate(valid, SHA, CHECKOUT, "123", "1"))
        changes = [
            ("verified-before-independent-check", lambda r: r["sql"][0].update(verificationStatus="VERIFIED")),
            ("checker-impersonation", lambda r: r["sql"][0].update(verifiedBy="accountant")),
            ("cash-receipt-premature", lambda r: r["sql"][1].update(cashReceipts=1)),
            ("ledger-effect", lambda r: r.update(noEffects=False)),
            ("peer-leak", lambda r: r["sql"][1].update(peerRows=1)),
            ("duplicate-proposal", lambda r: r["sql"][1].update(proposalRows=2)),
            ("corrupt-payload-hash", lambda r: r["sql"][1].update(requestHashBase64=base64.b64encode(b"X" * 32).decode())),
            ("mutated-browser-body", lambda r: r["browsers"][0].update(requestJson='{"fake":"payment"}')),
            ("remove-browser", lambda r: r["browsers"].pop()),
            ("pretend-checker-authorized", lambda r: r.update(checkerAuthority="accountant")),
            ("pretend-verified", lambda r: r.update(verificationAllowed=True)),
            ("wrong-denial-result", lambda r: r["denials"][0].update(actual=200)),
            ("checker-probed-through-vite", lambda r: next(
                d for d in r["denials"] if d["kind"] == "isolated-checker-absent"
            ).update(transport="VITE_PROXY")),
            ("checker-probed-with-get", lambda r: next(
                d for d in r["denials"] if d["kind"] == "isolated-checker-absent"
            ).update(method="GET")),
            ("checker-probed-on-wrong-path", lambda r: next(
                d for d in r["denials"] if d["kind"] == "ordinary-checker-absent"
            ).update(path="/api/synthetic/app03/b-cash/proposals")),
            ("incorrect-source", lambda r: r.update(sourceHeadSha="c" * 40)),
            ("reuse-database", lambda r: r["databases"][2][0].update(databaseId=99)),
            ("replay-post", lambda r: r["browsers"][1].update(posts=1)),
            ("duplicate-denial-tenant", lambda r: next(
                d for d in r["denials"] if d["kind"] == "peer-binding" and d["tenant"] == "tenant-b"
            ).update(tenant="tenant-a")),
            ("duplicate-old-host-stage", lambda r: next(
                d for d in r["denials"] if d["kind"] == "old-host-token" and d["stage"] == 3
            ).update(stage=2)),
            ("wrong-old-host-role", lambda r: next(
                d for d in r["denials"] if d["kind"] == "old-host-token" and d["credentialRole"] == "warehouse"
            ).update(credentialRole="sales")),
            ("wrong-nonchecker-path", lambda r: next(
                d for d in r["denials"] if d["kind"] == "warehouse-read-not-writer"
            ).update(path=w2.API + "/trips")),
            ("missing-table-digest", lambda r: [r[k].pop() for k in ("tableStatesBefore", "tableStatesAfter")]),
            ("changed-table-digest", lambda r: r["tableStatesAfter"][0].update(sha256="b" * 64)),
            ("missing-replay-proof", lambda r: r["replays"].pop()),
            ("wrong-replay-id", lambda r: r["replays"][0]["replayBody"].update(id=G("e"))),
            ("wrong-replay-conflict", lambda r: r["replays"][0]["conflictBody"].update(code="APPLIED")),
            ("corrupt-address-hash", lambda r: r["sql"][0].update(
                addressHashBase64=base64.b64encode(b"Z" * 32).decode())),
            ("verified-at-set", lambda r: r["sql"][0].update(verifiedAtUtc="2026-12-06T00:00:00Z")),
            ("extra-applied-proposal", lambda r: r["sql"][0].update(appliedProposals=2)),
        ]
        for kind, change in changes:
            with self.subTest(kind=kind):
                bad = copy.deepcopy(valid)
                change(bad)
                with self.assertRaises(AssertionError):
                    w2.validate(bad, SHA, CHECKOUT, "123", "1")

    def test_junit_must_be_original_unskipped_browser_case(self):
        name = "cash proposal remains PENDING after lost ACK and new ordinary Owner host"
        good = (f'<testsuites tests="1" failures="0" errors="0" skipped="0">'
                f'<testsuite tests="1" failures="0" errors="0" skipped="0">'
                f'<testcase name="{name}"/></testsuite></testsuites>')
        self.assertTrue(w2.verify_junit(good))
        for bad in [
            good.replace('failures="0"', 'failures="1"', 1),
            good.replace('errors="0"', 'errors="1"', 1),
            good.replace('skipped="0"', 'skipped="1"', 1),
            good.replace(name, "unrelated browser case"),
            good.replace('/></testsuite>', '><error/></testcase></testsuite>'),
        ]:
            with self.subTest(bad=bad):
                with self.assertRaises(AssertionError):
                    w2.verify_junit(bad)


if __name__ == "__main__":
    unittest.main()
