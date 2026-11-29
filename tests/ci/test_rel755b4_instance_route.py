import copy
from pathlib import Path
import sys
import unittest
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"scripts"))
import rel755b4_instance_route as m
ID=dict(sourceHeadSha="a"*40,workflowSha="b"*40,runId="123",runAttempt="1")
T="2026-11-29T07:00:"
def fixture():
    h=dict(pid=42,creationUtc=T+"02.000Z",status="EXITED",exitCode=3221225506,exitUtc=T+"04Z",win32=None)
    e=dict(pid=42,startUtc=T+"02Z",parentPid=41,stopUtc=T+"04Z",etwExitStatus=h["exitCode"],handleMatchCount=1,handle=h)
    o=dict(sequence=1,pid=42,startUtc=T+"03Z",family="master.mdf",createOptions=1,shareAccess=3,createDisposition=1,fileAttributes=0,
           desiredAccess=None,endUtc=T+"03.001Z",ntStatus=3221225506)
    n=dict(**ID,schema="REL755B4_NATIVE_IO_V1",nonce="d"*32,arm="instance-mount",iteration=1,status="OK",hresult=None,errorStage=None,errorKind=None,
           sessionId=1,captureStartUtc=T+"00Z",readyUtc=T+"01Z",bootstrapEndUtc=T+"05Z",captureEndUtc=T+"07Z",
           armed=True,stopSeen=True,stopped=True,drained=True,eventsLost=0,sourceEventsLost=0,canaryPaired=True,canaryCollisions=0,
           engineOverflow=0,holdOverflow=0,openOverflow=0,irpCollisions=0,outsideScopeCreates=2,engines=[e],opens=[o],desiredAccessAvailable=False)
    logs=[dict(name=name,status="MISSING",bytesRead=0,rows=[],hresult=None) for name in ("error.log","error1.log","error2.log")]
    return dict(arm=n["arm"],iteration=1,disposition="BOOTSTRAP_FAILED",nativeIo=n,nativeCaptureStatus="OK",logOpenErrors=logs)
class TestNative(unittest.TestCase):
    def test_paired_failure(self):
        r=fixture();s=m.native(r,ID)
        self.assertTrue(s["complete"]);self.assertEqual(3221225506,s["failedOpens"][0]["ntStatus"])
    def test_lost_events_and_missing_handle(self):
        for field in ("eventsLost","sourceEventsLost","irpCollisions","openOverflow"):
            r=fixture();r["nativeIo"][field]=1
            self.assertFalse(m.native(r,ID)["complete"])
        r=fixture();r["nativeIo"]["engines"][0].update(handle=None,handleMatchCount=0)
        self.assertFalse(m.native(r,ID)["complete"])
    def test_bad_binding(self):
        r=fixture();r["nativeIo"]["sourceHeadSha"]="e"*40
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_bad_pid_and_unpaired(self):
        r=fixture();r["nativeIo"]["opens"][0]["pid"]=44
        with self.assertRaises(ValueError):m.native(r,ID)
        r=fixture();r["nativeIo"]["opens"][0].update(endUtc=None,ntStatus=None)
        self.assertFalse(m.native(r,ID)["complete"])
    def test_handle_reuse_and_conflicting_exit(self):
        r=fixture();r["nativeIo"]["engines"][0]["handle"]["creationUtc"]=T+"03Z"
        with self.assertRaises(ValueError):m.native(r,ID)
        r=fixture();r["nativeIo"]["engines"][0]["handle"]["exitCode"]=0
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_no_raw_paths_or_invented_desired_access(self):
        r=fixture();r["nativeIo"]["opens"][0]["path"]="C:\\secret"
        with self.assertRaises(ValueError):m.native(r,ID)
        r=fixture();r["nativeIo"]["opens"][0]["desiredAccess"]=1
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_log_projection(self):
        r=fixture();r["logOpenErrors"][0].update(status="OK",bytesRead=200,rows=[dict(sql=17204,severity=16,state=1,line=2,fileFamily="master.mdf",osError=5,detailStatus="PARSED")])
        self.assertTrue(m.native(r,ID)["complete"])
        r["logOpenErrors"][0]["rows"][0].update(osError=None,detailStatus="UNMATCHED")
        self.assertFalse(m.native(r,ID)["complete"])
if __name__=="__main__":unittest.main()
