from pathlib import Path
import sys
import unittest
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"scripts"))
from test_rel755b7_instance_route import fixture as frozen_fixture, ID, T
import rel755b8_instance_route as m

def fixture():
    r=frozen_fixture(); n=r["nativeIo"]
    n["schema"]="REL755B8_NATIVE_IO_V1"
    n["prelog"]["schema"]="REL755B8_PRELOG_V1"
    n["startup"]["schema"]="REL755B8_STARTUP_V1"
    def sample(at,cpu,final=False):
        return dict(sampledUtc=T+at,cpuStatus="OK",cpuWin32=None,kernel100ns=cpu,user100ns=cpu,
                    threadStatus="NOT_SAMPLED" if final else "OK",threadCount=0 if final else 2,states={} if final else {"5":1,"2":1},
                    waitReasons={} if final else {"0":1},unknownStates=0,unknownWaitReasons=0)
    def event(at,kind,cat,location,operation,status):
        return dict(at=T+at,kind=kind,category=cat,location=location,operation=operation,ntStatus=status)
    n["tail"]=dict(schema="REL755B8_TAIL_V1",keyOverflow=0,associationConflicts=0,resolutionOverflow=0,accessAttributionComplete=False,
        registryResolution=[dict(pid=42,operation="OPEN",category="SQL_INSTALL",ntStatus=0xc0000034,resolution="PARSER_KEY_NAME",count=1)],
        registryCanary=dict(beginUtc=T+"00.3Z",endUtc=T+"00.8Z",readSucceeded=True,openUtc=T+"00.4Z",queryUtc=T+"00.6Z"),
        orderedTails=[dict(pid=42,total=5,discarded=0,rows=[event("02.1Z","IMAGE","ntdll.dll","WINDOWS_SYSTEM","IMAGE_LOAD",None),
            event("02.2Z","REGISTRY","SQL_INSTALL","UNKNOWN","OPEN",0xc0000034),
            event("03.001Z","CREATE_END","master.mdf","OTHER","CREATE_END",3221225506),
            *[event("03.001Z","CREATE_END","master.mdf","OTHER","CREATE_END",0xc0000034) for _ in range(2)]])],
        processes=[dict(pid=42,creationUtc=T+"02.000Z",sampleDiscarded=0,samples=[sample("02.8Z",10),sample("03.2Z",20),sample("03.8Z",30)],
            finalCpu=sample("05Z",40,True),restrictionQuery=dict(status="OK",value=0,win32=None,returnedBytes=4,reason="TOKEN_HAS_RESTRICTIONS"))])
    return r

class B8(unittest.TestCase):
    def test_full_projection(self):
        w=m.native(fixture(),ID);self.assertTrue(w["tail"]["complete"]);self.assertTrue(w["tail"]["registryCategoryComplete"])
        self.assertEqual(2,w["tail"]["phases"][0]["samplesAfterLast"]);self.assertEqual(10,w["tail"]["phases"][0]["observedCpuDeltaAfterLast"]["kernel100ns"])
        self.assertFalse(w["tail"]["accessAttributionComplete"])
    def test_unknown_is_not_status_loss(self):
        r=fixture();n=r["nativeIo"];n["startup"]["registryGroups"][0]["category"]="UNKNOWN"
        n["tail"]["registryResolution"][0].update(category="UNKNOWN",resolution="UNKNOWN");n["tail"]["orderedTails"][0]["rows"][1]["category"]="UNKNOWN"
        w=m.native(r,ID)["tail"];self.assertTrue(w["registryStatusComplete"]);self.assertFalse(w["registryCategoryComplete"]);self.assertEqual(1,w["registryCoverage"][0]["unknown"])
    def test_provenance_mismatch(self):
        r=fixture();r["nativeIo"]["tail"]["registryResolution"][0]["resolution"]="HANDLE_ASSOCIATION"
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_registry_ledger(self):
        r=fixture();r["nativeIo"]["tail"]["registryResolution"][0]["count"]=2
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_missing_canary_not_complete(self):
        r=fixture();r["nativeIo"]["tail"]["registryCanary"]["queryUtc"]=None
        self.assertFalse(m.native(r,ID)["tail"]["complete"])
    def test_canary_after_ready(self):
        r=fixture();r["nativeIo"]["tail"]["registryCanary"]["endUtc"]=T+"01.2Z"
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_event_order_and_raw_field(self):
        for patch in (dict(at=T+"01Z"),dict(rawHandle=123),dict(category="secret.dll")):
            r=fixture();r["nativeIo"]["tail"]["orderedTails"][0]["rows"][1].update(patch)
            with self.assertRaises(ValueError):m.native(r,ID)
    def test_cpu_regression(self):
        r=fixture();r["nativeIo"]["tail"]["processes"][0]["samples"][1]["kernel100ns"]=9
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_thread_histogram(self):
        r=fixture();r["nativeIo"]["tail"]["processes"][0]["samples"][0]["waitReasons"]["0"]=2
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_restriction_error_explicit(self):
        r=fixture();n=r["nativeIo"];n["startup"]["tokens"][0].update(status="PARTIAL",restricted=None)
        q=n["tail"]["processes"][0]["restrictionQuery"];q.update(status="WIN32_ERROR",value=None,win32=87,returnedBytes=0)
        self.assertEqual(87,m.native(r,ID)["tail"]["processes"][0]["restrictionQuery"]["win32"])
        q["value"]=0
        with self.assertRaises(ValueError):m.native(r,ID)
    def test_missing_process_sample(self):
        r=fixture();r["nativeIo"]["tail"]["processes"][0]["samples"]=[]
        self.assertFalse(m.native(r,ID)["tail"]["complete"])
    def test_loss_not_complete(self):
        r=fixture();r["nativeIo"]["eventsLost"]=1
        self.assertFalse(m.native(r,ID)["tail"]["complete"])

if __name__=="__main__":unittest.main()
