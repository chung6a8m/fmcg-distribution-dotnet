import copy
from pathlib import Path
import sys
import unittest
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"scripts"))
import rel755b6_instance_route as m
ID=dict(sourceHeadSha="a"*40,workflowSha="b"*40,runId="123",runAttempt="1")
T="2026-11-29T07:00:"
def fixture():
    h=dict(pid=42,creationUtc=T+"02.000Z",status="EXITED",exitCode=3221225506,exitUtc=T+"04Z",win32=None)
    e=dict(pid=42,startUtc=T+"02Z",parentPid=41,stopUtc=T+"04Z",etwExitStatus=h["exitCode"],handleMatchCount=1,handle=h)
    o=dict(sequence=1,pid=42,startUtc=T+"03Z",family="master.mdf",createOptions=1,shareAccess=3,createDisposition=1,fileAttributes=0,
           desiredAccess=None,endUtc=T+"03.001Z",ntStatus=3221225506,pathForm="DEVICE")
    n=dict(**ID,schema="REL755B6_NATIVE_IO_V1",nonce="d"*32,arm="instance-mount",iteration=1,status="OK",hresult=None,errorStage=None,errorKind=None,
           sessionId=1,captureStartUtc=T+"00Z",readyUtc=T+"01Z",bootstrapEndUtc=T+"05Z",captureEndUtc=T+"07Z",
           armed=True,stopSeen=True,stopped=True,drained=True,eventsLost=0,sourceEventsLost=0,canaryPaired=True,canaryCollisions=0,
           engineOverflow=0,holdOverflow=0,openOverflow=0,irpCollisions=0,outsideScopeCreates=2,engines=[e],opens=[o],desiredAccessAvailable=False,routeCanaryAnchor="EXACT_PARENT",
           aliasForms=["DEVICE","DOS","GUID"],routeCanaries=[dict(requested=k,paired=True,observedForms=["DOS"]) for k in ("LOGICAL","DIRECT","GUID")],
           coverage=[dict(pid=42,family="master.mdf",started=1,paired=1,retained=1,omitted=0,unpaired=0,statuses=[dict(ntStatus=3221225506,count=1)])],
           outsideFamilies=[dict(pid=42,family="master.mdf",pathForm="OTHER",count=2)])
    c=dict(scope="INSTANCE",family="master.mdf",form="DEVICE")
    n["prelog"]=dict(schema="REL755B6_PRELOG_V1",negativeCanary=dict(win32=2,overflow=0,rows=[dict(pathForm="DOS",startUtc=T+"00.1Z",endUtc=T+"00.2Z",ntStatus=0xc0000034)]),
        processOverflow=0,overflow=0,collisions=0,rawUnavailable=0,objectOverflow=0,objectReuse=0,bridged=0,bridgeChanged=0,bridgeWithoutCreate=0,bridgeUnknownName=0,
        processes=[dict(pid=41,parentPid=0,role="LAUNCHER",relation="ROOT",startUtc=T+"00Z",stopUtc=None,exitCode=None),
                   dict(pid=42,parentPid=41,role="ENGINE",relation="DESCENDANT",startUtc=e["startUtc"],stopUtc=e["stopUtc"],exitCode=e["etwExitStatus"])],
        groups=[dict(pid=42,raw=c,normalized=c,started=1,paired=1,unpaired=0,firstCreateUtc=T+"03Z",lastCreateUtc=T+"03Z",
                     firstFailureUtc=T+"03.001Z",statuses=[dict(ntStatus=3221225506,count=1)])])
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
        r["nativeIo"]["coverage"][0].update(paired=0,unpaired=1,statuses=[])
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
    def test_alias_canaries(self):
        r=fixture();r["nativeIo"]["routeCanaries"][2].update(paired=False,observedForms=[])
        r["nativeIo"]["canaryPaired"]=False
        self.assertFalse(m.native(r,ID)["complete"])
        r=fixture();r["nativeIo"]["routeCanaryAnchor"]="ANCESTOR"
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_accounting(self):
        r=fixture();r["nativeIo"]["coverage"][0]["started"]=2
        with self.assertRaises(ValueError):m.native(r,ID)
        r=fixture();r["nativeIo"]["outsideFamilies"][0]["count"]=1
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_sampling_not_loss(self):
        r=fixture();n=r["nativeIo"];row=n["opens"][0]
        n["opens"]=[dict(row,sequence=i) for i in range(1,33)]
        n["coverage"][0].update(started=2001,paired=2001,retained=32,omitted=1969,statuses=[dict(ntStatus=3221225506,count=2001)])
        s=m.native(r,ID)
        self.assertTrue(s["complete"]);self.assertEqual(s["totalPaired"],2001);self.assertEqual(s["sampledOut"],1969)
    def test_outside_not_scope(self):
        r=fixture();r["nativeIo"].update(opens=[],coverage=[])
        self.assertFalse(m.native(r,ID)["complete"])
    def test_no_unapproved_filename(self):
        r=fixture();r["nativeIo"]["outsideFamilies"][0]["family"]="secret.txt"
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_prelog_unfiltered_status(self):
        r=fixture();p=r["nativeIo"]["prelog"];g=p["groups"][0]
        g["raw"]=g["normalized"]=dict(scope="OUTSIDE",family="OTHER",form="DOS")
        r["nativeIo"].update(opens=[],coverage=[])
        s=m.native(r,ID);self.assertFalse(s["complete"]);self.assertTrue(s["prelog"]["complete"])
        self.assertEqual(s["prelog"]["engineCreates"],1);self.assertEqual(s["prelog"]["engineSystemFileCreates"],0)
    def test_negative_canary_no_inference(self):
        r=fixture();r["nativeIo"]["prelog"]["negativeCanary"]["rows"]=[]
        self.assertFalse(m.native(r,ID)["prelog"]["complete"])
    def test_prelog_bad_accounting_and_pointer_leak(self):
        r=fixture();r["nativeIo"]["prelog"]["groups"][0]["statuses"][0]["count"]=2
        with self.assertRaises(ValueError):m.native(r,ID)
        r=fixture();r["nativeIo"]["prelog"]["groups"][0]["fileObject"]=123
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_prelog_loss_and_raw_unavailable(self):
        for field in ("rawUnavailable","overflow","collisions","processOverflow","objectOverflow"):
            r=fixture();r["nativeIo"]["prelog"][field]=1
            self.assertFalse(m.native(r,ID)["prelog"]["complete"])
if __name__=="__main__":unittest.main()
