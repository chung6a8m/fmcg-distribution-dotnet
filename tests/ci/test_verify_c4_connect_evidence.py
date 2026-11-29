"""Negative regression for the C4 evidence verifier (no SQL or browser required)."""
import copy
import datetime
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
import verify_c4_connect_evidence as c4

SOURCE = "a" * 40
NONCE = "b" * 32
BASE = datetime.datetime(2026, 11, 29, tzinfo=datetime.timezone.utc)

def t(ms):
    return (BASE + datetime.timedelta(milliseconds=ms)).isoformat()

def observer_fixture():
    identity = dict(source=SOURCE, runId=NONCE, profile="app02c4", scope="browser", tenant="tenant-a")
    proof = dict(status="ready", handshakeUtc=t(10), childStartUtc=t(15), availableUtc=t(30),
                 firstSampleStartedUtc=t(31), firstSampleUtc=t(35))
    observer = dict(identity, schema="DEV_SQL_OBSERVER_V1", implementation="managedChild", pid=300,
                    status="ready", readinessSource="flushedSample", startupFailure="none", startupProof=proof,
                    startupBudgetMs=4000, startupElapsedMs=45, handshakeElapsedMs=4,
                    handshakeTransport="syncPrivatePipe", startupPollMode="dedicatedThread",
                    jobAttachedUtc=t(1), handshakeStartedUtc=t(5), handshakeSentUtc=t(9),
                    startupPollStartedUtc=t(11), startupPollCompletedUtc=t(39), startupDecisionUtc=t(40), endedUtc=t(41))
    cleanup = dict(identity, schema="DEV_SQL_OBSERVER_CLEANUP_V1", cleanup="exited", exitCode=0, utc=t(650))
    raw = [
        dict(identity, event="start", schema="DEV_SQL_OBSERVER_V1", pid=300, observerPid=300, handshakeUtc=t(10), utc=t(15)),
        dict(event="available", sampleIntervalMs=250, commandTimeoutMs=1000, utc=t(30),
             connection=dict(mode="syncChild", attempts=1, outcome="opened", timeoutMs=2000, elapsedMs=10,
                             startedUtc=t(16), endedUtc=t(26), sqlNumber=None, sqlState=None, sqlSeverity=None)),
        dict(event="sample", startedUtc=t(31), utc=t(35), rows=[], truncated=False, finalSample=False),
        dict(event="sample", startedUtc=t(285), utc=t(290), rows=[], truncated=False, finalSample=False),
        dict(event="sample", startedUtc=t(540), utc=t(545), rows=[], truncated=False, finalSample=True),
        dict(event="stop", reason="parentEnded", finalSampleStatus="usable", utc=t(546)),
    ]
    return observer, cleanup, raw

def request_fixture():
    identity = dict(tenant="tenant-a", route="C2_SESSION", pageId="d"*32, connection=1, duringTeardown=False)
    browser = [
        dict(identity, phase="fetch-start", utc=t(100), elapsedMs=0),
        dict(identity, phase="network-start", utc=t(101)),
        dict(identity, phase="network-headers", utc=t(150), status=200),
        dict(identity, phase="fetch-headers", utc=t(151), elapsedMs=51, status=200),
        dict(identity, phase="parse-start", utc=t(152), elapsedMs=52),
        dict(identity, phase="network-finished", utc=t(155)),
        dict(identity, phase="parse-complete", utc=t(156), elapsedMs=56),
    ]
    api = [dict(schema="D2_PEER_API_V1", route="C2_SESSION", phase="start", apiPid=100, utc=t(105)),
           dict(schema="D2_PEER_API_V1", route="C2_SESSION", phase="end", apiPid=100, utc=t(149),
                status=200, faulted=False, requestAborted=False, responseStarted=True, elapsedMs=44)]
    proxy = [dict(schema="DEV_HTTP_PROXY_V1", route="C2_SESSION", phase=phase, vitePid=200, utc=t(stamp), status=200)
             for phase, stamp in (("ingress", 102), ("upstream-request", 103), ("upstream-headers", 148),
                                  ("upstream-end", 153), ("client-finish", 154))]
    return browser, api, proxy, dict(apiPid=100, vitePid=200, utc=t(50))

class EvidenceTests(unittest.TestCase):
    def test_exact_sql_and_partial_or_substituted_rows(self):
        valid = dict(runId=NONCE, source=SOURCE, fixtureVersion=1, matches=True,
                     expected=list(c4.EXPECTED_SQL), actual=list(c4.EXPECTED_SQL),
                     dates=dict(BusinessDate="2026-11-29", DueDate="2026-12-06"),
                     expectedTenantBEffects=0, actualTenantBEffects=0)
        c4.verify_sql(valid, SOURCE)
        for replacement in (c4.EXPECTED_SQL[:-1], ["fabricated"]*13, c4.EXPECTED_SQL+[c4.EXPECTED_SQL[0]]):
            with self.subTest(rows=len(replacement)), self.assertRaises(ValueError):
                c4.verify_sql(dict(valid, expected=replacement, actual=replacement), SOURCE)

    def test_exact_inventory_coherently_missing_or_duplicate_refresh(self):
        c4.verify_inventory(c4.EXPECTED_COUNTS.copy())
        for delta in (-1, 1):
            counts = c4.EXPECTED_COUNTS.copy()
            for route in c4.ROUTES[2:]:
                counts["tenant-a", route] += delta
            with self.assertRaises(ValueError):
                c4.verify_inventory(counts)

    def test_request_lifecycle(self):
        c4.verify_request(*request_fixture())
        for mutation in ("missing", "duplicate", "wrong_api_pid", "wrong_vite_pid", "stale", "reversed", "missing_parse"):
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                browser, api, proxy, host = request_fixture()
                if mutation == "missing": proxy.pop()
                elif mutation == "duplicate": browser.append(copy.deepcopy(browser[0]))
                elif mutation == "wrong_api_pid":
                    for row in api: row["apiPid"] = 999
                elif mutation == "wrong_vite_pid":
                    for row in proxy: row["vitePid"] = 999
                elif mutation == "stale":
                    for row in api: row["utc"] = t(-2000)
                elif mutation == "reversed": api[1]["utc"] = t(99)
                elif mutation == "missing_parse": browser.pop()
                c4.verify_request(browser, api, proxy, host)

    def test_observer_startup_raw_proof_and_cadence(self):
        c4.verify_observer(*observer_fixture(), SOURCE, NONCE, "tenant-a")
        for mutation in ("wrong_pid", "wrong_nonce", "proof", "reversed", "partial", "gap", "cadence", "no_final"):
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                observer, cleanup, raw = observer_fixture()
                if mutation == "wrong_pid": raw[0]["observerPid"] = 999
                elif mutation == "wrong_nonce": raw[0]["runId"] = "c"*32
                elif mutation == "proof": observer["startupProof"]["firstSampleUtc"] = t(34)
                elif mutation == "reversed": raw[3]["startedUtc"] = t(20)
                elif mutation == "partial": raw[3]["event"] = "sampleUnavailable"
                elif mutation == "gap":
                    raw[3]["startedUtc"], raw[3]["utc"] = t(3000), t(3005)
                    raw[4]["startedUtc"], raw[4]["utc"] = t(3255), t(3260)
                    raw[5]["utc"], cleanup["utc"] = t(3261), t(3300)
                elif mutation == "cadence": raw[1]["sampleIntervalMs"] = 10000
                elif mutation == "no_final": raw[4]["finalSample"] = False
                c4.verify_observer(observer, cleanup, raw, SOURCE, NONCE, "tenant-a")

    def test_sql_bracket_stale_and_interior_gap(self):
        stamp = lambda ms: dict(utc=t(ms))
        c4.verify_bracket([stamp(0), stamp(250), stamp(500)], c4.utc(t(100)), c4.utc(t(400)))
        with self.assertRaises(ValueError):
            c4.verify_bracket([stamp(0), stamp(5000)], c4.utc(t(2000)), c4.utc(t(2100)))
        with self.assertRaises(ValueError):
            c4.verify_bracket([stamp(0), stamp(5000)], c4.utc(t(100)), c4.utc(t(4900)))

if __name__ == "__main__":
    unittest.main()
