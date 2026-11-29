import copy
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"scripts"))
import rel755b3_instance_route as m

ID=dict(sourceHeadSha="a"*40,workflowSha="b"*40,runId="123",runAttempt="1")
def vol(d,physical=4096):
    return dict(status="OK",volumeIdentitySha256=d*64,sector=dict(status="OK",logicalBytes=512,
                physicalAtomicityBytes=physical,physicalPerformanceBytes=physical,
                effectiveAtomicityBytes=4096,maxPhysicalBytes=physical))
def fixture(arm="instance-mount",i=1):
    t=arm=="instance-mount"
    original=vol("c",8192 if t else 4096)
    target=vol("d") if t else original
    b=dict(**ID,schemaVersion="CI_LOCALDB_BOOTSTRAP_V1",mode="COLD",instance="MSSQLLocalDB",
           job="sample",deadlineSeconds=60,requireWarm=False,selectedVersion="15.0.4382.1",
           imageVersion="20261123.376.1",attempts=[dict(stage="create")],status="READY",
           failure=None,engineVersion="15.0.4382.1")
    h=hashlib.sha256(json.dumps(b).encode()).hexdigest()
    r=dict(**ID,schema="REL755B3_INSTANCE_ROUTE_V1",scope=m.SCOPE,parentSha=m.PARENT,
           arm=arm,iteration=i,osBuild=20348,disposition="READY",phase="COMPLETE",
           failure=None,cleanupFailure=None,selectedVersion=b["selectedVersion"],
           imageVersion=b["imageVersion"],coldVerified=True,coldAfterRouting=True,
           localAppDataUnchanged=True,originalDirectoryRestored=True,cleanupVerified=True,
           engineDisposition="STOPPED",originalVolume=original,targetVolume=target,targetVolumeAfter=copy.deepcopy(target),
           **{k:t for k in m.FLAGS},diskDisposition="ATTACHED_UNTIL_VM_DISPOSAL" if t else "NOT_CREATED",
           bootstrapSha256=h,bootstrapStatus="READY",systemFilesVerified=True,
           systemFiles=[dict(database=db,volumeIdentitySha256=target["volumeIdentitySha256"],resolvedPathVerified=True)
                        for db in m.DBS for _ in range(2)])
    # These synthetic receipts exercise the verifier, not Windows engine behaviour.
    def pair(name,present=False):
        if not present: return dict(name=name,state="MISSING")
        attrs=dict(Win32=0,FinalPathSha256="a"*64)
        op=dict(read=0,write=0,attributes=attrs,acl=dict(status="OK"))
        return dict(name=name,state="PRESENT",sameFinalPath=True,directAttributes=attrs,logicalAttributes=attrs,direct=op,logical=op,
                    mountObject=dict(attributes=dict(ReparseTag=2684354563)) if t and name=="parent" else None)
    r["filesAfter"]=[dict(file=n,status="PRESENT" if n in (*m.FILE_NAMES[2:8],"error.log") else "MISSING") for n in m.FILE_NAMES if n not in ("parent","instance","tempdb.mdf","templog.ldf")]
    r["earlyStartup"]=dict(schema="REL755B3_EARLY_STARTUP_V1",before=[pair(n,t and n=="parent") for n in m.FILE_NAMES],
        after=[pair(n,n in ("parent","instance",*m.FILE_NAMES[2:8],"error.log")) for n in m.FILE_NAMES],beforeStatus="OK",afterStatus="OK",eventStatus="OK",traceStatus="OK",eventCursor=10,eventEndCursor=10,eventScanned=0,events=[],
        windowStartUtc="2026-11-29T07:00:00Z",bootstrapEndUtc="2026-11-29T07:00:06Z",windowEndUtc="2026-11-29T07:00:08Z",
        processEvents=[dict(kind="Start",utc="2026-11-29T07:00:01Z",pid=42,parentPid=41,exitStatus=None)])
    return r,b,h

class TestRoute(unittest.TestCase):
    def test_both_arms(self):
        for arm in m.ARMS:
            r,b,h=fixture(arm)
            self.assertEqual("READY",m.validate(r,b,h,(arm,1),ID))
    def test_missing_route_or_cleanup_proof(self):
        for flag in (*m.FLAGS,"cleanupVerified","coldAfterRouting","systemFilesVerified","localAppDataUnchanged"):
            r,b,h=fixture()
            r[flag]=False
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                m.validate(r,b,h,("instance-mount",1),ID)
    def test_foreign_volume_or_missing_file(self):
        for case in ("volume","missing"):
            r,b,h=fixture()
            if case=="volume": r["systemFiles"][0]["volumeIdentitySha256"]="c"*64
            else: r["systemFiles"]=r["systemFiles"][:-2]
            with self.assertRaises(ValueError): m.validate(r,b,h,("instance-mount",1),ID)
    def test_changed_geometry(self):
        r,b,h=fixture()
        r["targetVolumeAfter"]=vol("d",8192)
        with self.assertRaises(ValueError): m.validate(r,b,h,("instance-mount",1),ID)
    def test_wrong_attempt_digest_or_duplicate_create(self):
        for case in ("attempt","hash","create"):
            r,b,h=fixture()
            if case=="attempt": b["runAttempt"]="2"
            elif case=="hash": h="e"*64
            else: b["attempts"].append(dict(stage="create"))
            with self.assertRaises(ValueError): m.validate(r,b,h,("instance-mount",1),ID)
    def test_setup_failure_not_ready(self):
        r,b,h=fixture()
        r.update(disposition="INCOMPLETE",failure="MOUNT_PARTITION_MISMATCH",bootstrapSha256=None)
        self.assertEqual("INCOMPLETE",m.validate(r,None,None,("instance-mount",1),ID))
    def test_bootstrap_failure_not_ready(self):
        r,b,h=fixture()
        r.update(disposition="BOOTSTRAP_FAILED",bootstrapStatus="FAILED",systemFilesVerified=False)
        b.update(status="FAILED",failure="InstanceStartFailed")
        self.assertEqual("BOOTSTRAP_FAILED",m.validate(r,b,h,("instance-mount",1),ID))
    def test_early_negative_evidence(self):
        r,b,h=fixture()
        r["disposition"]="BOOTSTRAP_FAILED"
        e=r["earlyStartup"]
        self.assertFalse(m.early(r)["evidenceComplete"])
        e["processEvents"].append(dict(kind="Stop",utc="2026-11-29T07:00:05Z",pid=42,parentPid=None,exitStatus=3221225477))
        self.assertTrue(m.early(r)["evidenceComplete"])
        for row in r["filesAfter"]:
            if row["file"]=="error.log": row["status"]="MISSING"
        self.assertFalse(m.early(r)["errorLogPresent"])
        e["eventStatus"]="TRUNCATED_OR_GAP"
        self.assertFalse(m.early(r)["evidenceComplete"])
    def test_reparse_tag_and_missing_file_inventory(self):
        r,b,h=fixture()
        r["earlyStartup"]["before"][0]["mountObject"]["attributes"]["ReparseTag"]=0
        self.assertFalse(m.early(r)["evidenceComplete"])
        r["earlyStartup"]["after"].pop()
        with self.assertRaises(ValueError): m.early(r)
    def test_invalid_event_or_process_identity(self):
        r,b,h=fixture()
        e=r["earlyStartup"]
        e["processEvents"][0]["utc"]="2026-11-28T07:00:01Z"
        with self.assertRaises(ValueError): m.early(r)
    def test_summary_no_gate_waiver_and_missing_cell(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            for a,i in m.CELLS:
                r,b,h=fixture(a,i)
                p=root/f"rel755b3-123-1-{a}-{i}"
                p.mkdir()
                (p/"route.json").write_bytes(json.dumps(r).encode())
                (p/"bootstrap.json").write_bytes(json.dumps(b).encode())
            s=m.summarize(root,ID)
            self.assertEqual("EARLY_STARTUP_EVIDENCE_CAPTURED",s["disposition"])
            self.assertFalse(s["officialEligible"])
            self.assertFalse(s["causalRemediationProven"])
            (root/"rel755b3-123-1-instance-mount-2"/"bootstrap.json").unlink()
            self.assertEqual("INCOMPLETE_OR_FAILED",m.summarize(root,ID)["disposition"])

if __name__=="__main__":
    unittest.main()
