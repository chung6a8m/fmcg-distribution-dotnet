import copy
from pathlib import Path
import sys
import unittest
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"scripts"))
import rel755b7_instance_route as m
from test_rel755b6_instance_route import fixture as frozen_fixture, ID, T

def fixture():
    r=frozen_fixture()
    n=r["nativeIo"]
    n["schema"]="REL755B7_NATIVE_IO_V1"
    n["prelog"]["schema"]="REL755B7_PRELOG_V1"
    g=copy.deepcopy(n["prelog"]["groups"][0])
    g.update(raw=dict(scope="OUTSIDE",family="master.mdf",form="OTHER"),
             normalized=dict(scope="OUTSIDE",family="master.mdf",form="OTHER"),started=2,paired=2,
             statuses=[dict(ntStatus=0xc0000034,count=2)])
    n["prelog"]["groups"].append(g)
    def group(c,count,status):
        return dict(pid=42,scope=c["scope"],family=c["family"],form=c["form"],category="master.mdf",location="OTHER",
                    ntStatus=status,createOptions=1,shareAccess=3,createDisposition=1,fileAttributes=0,count=count,
                    firstCreateUtc=T+"03Z",lastCreateUtc=T+"03Z",firstEndUtc=T+"03.001Z",lastEndUtc=T+"03.001Z")
    n["startup"]=dict(schema="REL755B7_STARTUP_V1",overflow=0,registryUnsupported=0,imageUnclassified=0,
        desiredAccessAvailable=False,tokenScope="PRIMARY_TOKEN_SNAPSHOT_NOT_THREAD_TOKEN_OR_ACCESS_CHECK",
        fileGroups=[group(n["prelog"]["groups"][0]["normalized"],1,3221225506),group(g["normalized"],2,0xc0000034)],
        imageGroups=[dict(pid=42,category="ntdll.dll",location="WINDOWS_SYSTEM",count=1,firstUtc=T+"02.1Z",lastUtc=T+"02.1Z")],
        registryGroups=[dict(pid=42,operation="OPEN",category="SQL_INSTALL",ntStatus=0xc0000034,count=1,firstUtc=T+"02.2Z",lastUtc=T+"02.2Z")],
        tokens=[dict(pid=42,creationUtc=T+"02.000Z",sampledUtc=T+"02.3Z",status="OK",sameUserAsLauncher=True,
                     elevationType=2,elevated=1,restricted=0,appContainer=0,tokenType=1)])
    return r

class TestB7(unittest.TestCase):
    def test_full_accounting(self):
        s=m.native(fixture(),ID)
        self.assertTrue(s["prelog"]["complete"]);self.assertTrue(s["startup"]["complete"])
        self.assertTrue(s["startup"]["fileLedgerMatches"]);self.assertFalse(s["startup"]["accessAttributionComplete"])
        self.assertEqual(2,s["prelog"]["reconciliation"]["nonInstanceCreates"])
        self.assertEqual("INSTANCE_SYSTEM_ACCESS_DENIED_OBSERVED",s["startup"]["phases"][0]["phase"])
    def test_capture_failure_propagates_to_startup(self):
        for k in ("eventsLost","sourceEventsLost","holdOverflow"):
            r=fixture();r["nativeIo"][k]=1
            self.assertFalse(m.native(r,ID)["startup"]["complete"])
    def test_mismatched_ledger(self):
        r=fixture();r["nativeIo"]["outsideScopeCreates"]=3;r["nativeIo"]["outsideFamilies"][0]["count"]=3
        self.assertFalse(m.native(r,ID)["prelog"]["complete"])
        r=fixture();r["nativeIo"]["startup"]["fileGroups"][1]["count"]=1
        self.assertFalse(m.native(r,ID)["startup"]["complete"])
    def test_canary_all_rows_and_before_ready(self):
        for patch in (dict(ntStatus=0),dict(startUtc=T+"01.1Z",endUtc=T+"01.2Z")):
            r=fixture();rows=r["nativeIo"]["prelog"]["negativeCanary"]["rows"]
            rows.append(dict(rows[0],**patch))
            self.assertFalse(m.native(r,ID)["prelog"]["complete"])
    def test_prelog_only_exit(self):
        r=fixture();n=r["nativeIo"];n["opens"]=[];n["coverage"]=[]
        n["prelog"]["groups"].pop(0);n["startup"]["fileGroups"].pop(0)
        s=m.native(r,ID)
        self.assertTrue(s["prelog"]["complete"]);self.assertFalse(s["complete"])
        self.assertEqual("NO_INSTANCE_LOG_OR_SYSTEM_CREATE_OBSERVED",s["startup"]["phases"][0]["phase"])
    def test_unknown_registry_layout_and_no_images(self):
        r=fixture();n=r["nativeIo"];n["startup"]["registryGroups"][0]["ntStatus"]=None
        n["startup"]["registryUnsupported"]=1
        self.assertFalse(m.native(r,ID)["startup"]["complete"])
        r=fixture();r["nativeIo"]["startup"]["imageGroups"]=[]
        self.assertFalse(m.native(r,ID)["startup"]["complete"])
    def test_no_raw_path_or_wrong_pid_time(self):
        for patch in (dict(category="private.dll"),dict(pid=43),dict(firstUtc=T+"01Z"),dict(path="private")):
            r=fixture();r["nativeIo"]["startup"]["imageGroups"][0].update(patch)
            with self.assertRaises(ValueError):m.native(r,ID)
    def test_token_identity(self):
        r=fixture();r["nativeIo"]["startup"]["tokens"][0]["creationUtc"]=T+"03Z"
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_duplicate_or_temporal_order(self):
        r=fixture();r["nativeIo"]["startup"]["fileGroups"].append(copy.deepcopy(r["nativeIo"]["startup"]["fileGroups"][0]))
        with self.assertRaises(ValueError):m.native(r,ID)
        r=fixture();r["nativeIo"]["startup"]["fileGroups"][0]["firstEndUtc"]=T+"02.2Z"
        with self.assertRaises(ValueError):m.native(r,ID)

if __name__=="__main__":unittest.main()
