using System.Text;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

internal static partial class Program
{
    // All pointers and paths remain process-local. Only allowlisted categories,
    // PID/timestamps and kernel OperationEnd statuses leave this VM.
    private sealed class Prelog
    {
        private sealed record Classification(string Scope,string Family,string Form);
        private sealed record Proc(int Pid,int ParentPid,ulong Key,string Role,string Relation,DateTime Start)
        {
            public DateTime? Stop {get;set;}
            public uint? Exit {get;set;}
        }
        private sealed class Group(int pid,Classification raw,Classification normalized,DateTime time)
        {
            public int Pid=pid,Started,Paired;
            public Classification Raw=raw,Normalized=normalized;
            public DateTime First=time,Last=time;
            public DateTime? FirstFailure;
            public readonly Dictionary<uint,int> Statuses=[];
        }
        private sealed record Pending(Group Group,DateTime Start,ulong Object,StartupOpen? Startup);
        private sealed record ObjectWitness(int Pid,Classification Normalized,DateTime End);
        private readonly Dictionary<int,Proc> procs=[];
        private readonly Dictionary<ulong,Pending> pending=[];
        private readonly Dictionary<(int,Classification,Classification),Group> groups=[];
        private readonly Dictionary<ulong,ObjectWitness> objects=[];
        private readonly string[] roots,volumeRoots;
        private readonly int ownPid;
        private readonly StartupWitness? startup;
        private int overflow,collisions,processOverflow,rawUnavailable,objectOverflow,objectReuse,bridged,bridgeChanged,bridgeWithoutCreate,bridgeUnknownName;
        private static string VolumeRoot(string path)
        {
            string n=Norm(path);
            if(Form(n)=="DOS")return n[..2];
            if(Form(n)=="GUID")return n.Split('\\')[0];
            if(Form(n)=="DEVICE")
            {
                int i=n.IndexOf('\\',8);
                return i<0?n:n[..i];
            }
            return "";
        }
        public Prelog(int launcher,int own,DateTime start,string[] instanceRoots,Resolved lp,Resolved dp,StartupWitness? witness=null)
        {
            startup=witness;ownPid=own;roots=instanceRoots;
            volumeRoots=new[]{VolumeRoot(dp.Dos),VolumeRoot(dp.Guid),VolumeRoot(dp.Device)}
                .Concat(lp.Suffix==""?Aliases(lp.Anchor).Select(Norm):Array.Empty<string>())
                .Where(x=>x.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            procs.Add(launcher,new(launcher,0,0,"LAUNCHER","ROOT",start.ToUniversalTime()));
        }
        private Classification Classify(string? path)
        {
            if(string.IsNullOrWhiteSpace(path))return new("UNKNOWN","OTHER","OTHER");
            string n=Norm(path),form=Form(path);
            string? family=Family(path,roots);
            if(family is not null)return new("INSTANCE",family,form);
            string leaf=OutsideFamily(path);
            if(volumeRoots.Any(r=>n.Equals(r,StringComparison.OrdinalIgnoreCase)||n.StartsWith(r+"\\",StringComparison.OrdinalIgnoreCase)))
                return new("ROUTE_VOLUME",leaf,form);
            return new(form=="OTHER"?"UNKNOWN":"OUTSIDE",leaf,form);
        }
        public void ProcessStart(int pid,int parent,ulong key,DateTime utc,string name)
        {
            if(pid==ownPid||parent==ownPid||pid<=0)return;
            bool descendant=procs.TryGetValue(parent,out var pp)&&pp.Stop is null&&pp.Start<=utc.ToUniversalTime()&&pp.Relation!="SESSION_ONLY";
            string role=name.Equals("sqlservr.exe",StringComparison.OrdinalIgnoreCase)?"ENGINE":
                name.Equals("SqlLocalDB.exe",StringComparison.OrdinalIgnoreCase)?"LOCALDB_TOOL":"OTHER_DESCENDANT";
            if(!descendant&&role=="OTHER_DESCENDANT")return;
            if(procs.Count>=128||procs.ContainsKey(pid)){processOverflow++;return;}
            procs.Add(pid,new(pid,parent,key,role,descendant?"DESCENDANT":"SESSION_ONLY",utc.ToUniversalTime()));
        }
        public void ProcessStop(int pid,ulong key,DateTime utc,uint code)
        {
            if(procs.TryGetValue(pid,out var p)&&p.Relation!="ROOT"&&p.Key==key&&utc.ToUniversalTime()>=p.Start)
            {p.Stop=utc.ToUniversalTime();p.Exit=code;}
        }
        public bool IsEngine(int pid,DateTime utc)=>Active(pid,utc)&&procs[pid].Role=="ENGINE";
        private bool Active(int pid,DateTime utc)=>procs.TryGetValue(pid,out var p)&&p.Start<=utc.ToUniversalTime()&&(p.Stop is null||p.Stop>=utc.ToUniversalTime());
        // Pinned TraceEvent 3.1.21 FileIOCreateTraceData.FileName calls
        // KernelToUser(GetUnicodeStringAt(HostOffset(24,3 or 2))).
        // Decode only known CLASSIC kernel layouts 2/3. Unknown payloads remain
        // UNKNOWN, never guessed; bytes and names are not retained or uploaded.
        private static string? RawPath(FileIOCreateTraceData d)
        {
            if(!d.IsClassicProvider||d.Version is not (2 or 3)||d.PointerSize is not (4 or 8)||d.EventDataLength>65536)return null;
            int offset=24+(d.PointerSize-4)*(d.Version<=2?3:2);
            return DecodePath(d.EventData(),offset);
        }
        private static string? DecodePath(byte[] bytes,int offset)
        {
            if(offset<0||offset>=bytes.Length||(bytes.Length-offset)%2!=0)return null;
            for(int i=offset;i+1<bytes.Length;i+=2)
                if(bytes[i]==0&&bytes[i+1]==0)
                {
                    try{return new UnicodeEncoding(false,false,true).GetString(bytes,offset,i-offset);}
                    catch(DecoderFallbackException){return null;}
                }
            return null;
        }
        public void Invalidate(ulong irp){if(irp!=0&&pending.Remove(irp))collisions++;}
        public void Create(FileIOCreateTraceData d)
        {
            ulong irp=(ulong)d.IrpPtr;
            Invalidate(irp);
            if(!Active(d.ProcessID,d.TimeStamp))return;
            var raw=RawPath(d);
            if(raw is null)rawUnavailable++;
            var normalized=Classify(d.FileName);
            StartupOpen? detail=IsEngine(d.ProcessID,d.TimeStamp)&&startup is not null
                ? startup.Describe(d.ProcessID,d.TimeStamp,d.FileName,normalized.Scope,normalized.Family,normalized.Form,
                    (uint)d.CreateOptions,(uint)d.ShareAccess,(uint)d.CreateDisposition,(uint)d.FileAttributes):null;
            Start(irp,(ulong)d.FileObject,d.ProcessID,d.TimeStamp,Classify(raw),normalized,detail);
        }
        private void Start(ulong irp,ulong obj,int pid,DateTime time,Classification raw,Classification normalized,StartupOpen? detail=null)
        {
            var utc=time.ToUniversalTime();
            var key=(pid,raw,normalized);
            if(!groups.TryGetValue(key,out var b))
            {
                if(groups.Count>=2048){overflow++;return;}
                groups.Add(key,b=new(pid,raw,normalized,utc));
            }
            b.Started++;if(utc<b.First)b.First=utc;if(utc>b.Last)b.Last=utc;
            if(irp==0||pending.Count>=16384){overflow++;return;}
            pending.Add(irp,new(b,utc,obj,detail));
        }
        public void End(ulong irp,DateTime time,uint status)
        {
            if(!pending.Remove(irp,out var p))return;
            var utc=time.ToUniversalTime();
            if(utc<p.Start){collisions++;return;}
            var b=p.Group;b.Paired++;
            if(p.Startup is not null)startup?.Complete(p.Startup,utc,status);
            if(b.Statuses.TryGetValue(status,out var count))b.Statuses[status]=count+1;
            else if(b.Statuses.Count<64)b.Statuses.Add(status,1);
            else overflow++;
            if((status&0x80000000)!=0&&(b.FirstFailure is null||utc<b.FirstFailure))b.FirstFailure=utc;
            if(status==0&&p.Object!=0)
            {
                if(objects.ContainsKey(p.Object)){objectReuse++;objects.Remove(p.Object);}
                if(objects.Count>=16384){objectOverflow++;return;}
                objects.Add(p.Object,new(b.Pid,b.Normalized,utc));
            }
        }
        public void Bridge(FileIOReadWriteTraceData d)
        {
            Invalidate((ulong)d.IrpPtr);
            if(!Active(d.ProcessID,d.TimeStamp))return;
            if((ulong)d.FileKey==0||(ulong)d.FileObject==0||!objects.TryGetValue((ulong)d.FileObject,out var o)||
                o.Pid!=d.ProcessID||o.End>d.TimeStamp.ToUniversalTime()){bridgeWithoutCreate++;return;}
            bridged++;
            var resolved=Classify(d.FileName);
            if(resolved.Scope=="UNKNOWN")bridgeUnknownName++;
            if(resolved!=o.Normalized)bridgeChanged++;
        }
        public void Close(ulong irp,ulong obj){Invalidate(irp);objects.Remove(obj);}
        public object Receipt(int? win32,object negativeRows,int canaryOverflow)=>new {
            schema="REL755B7_PRELOG_V1",negativeCanary=new {win32,rows=negativeRows,overflow=canaryOverflow},
            processOverflow,overflow,collisions,rawUnavailable,objectOverflow,objectReuse,bridged,bridgeChanged,bridgeWithoutCreate,bridgeUnknownName,
            processes=procs.Values.OrderBy(x=>x.Start).Select(x=>new {pid=x.Pid,parentPid=x.ParentPid,role=x.Role,relation=x.Relation,startUtc=Utc(x.Start),
                stopUtc=x.Stop is DateTime stop?Utc(stop):null,exitCode=x.Exit}).ToArray(),
            groups=groups.Values.Select(b=>new {pid=b.Pid,raw=b.Raw,normalized=b.Normalized,started=b.Started,paired=b.Paired,unpaired=b.Started-b.Paired,
                firstCreateUtc=Utc(b.First),lastCreateUtc=Utc(b.Last),firstFailureUtc=b.FirstFailure is DateTime failed?Utc(failed):null,
                statuses=b.Statuses.OrderBy(x=>x.Key).Select(x=>new {ntStatus=x.Key,count=x.Value}).ToArray()}).ToArray()
        };
        public static void SelfTest()
        {
            var t=DateTime.UtcNow;
            var r=new Resolved(@"E:\","",@"\\?\E:\",@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\",@"\Device\HarddiskVolume42\");
            var x=new Prelog(10,11,t,new[]{@"E:\MSSQLLocalDB",@"\Device\HarddiskVolume42\MSSQLLocalDB"},r,r);
            Require(x.Classify(@"E:\MSSQLLocalDB\master.mdf").Scope=="INSTANCE");
            Require(x.Classify(@"\Device\HarddiskVolume42\other\master.mdf").Scope=="ROUTE_VOLUME");
            Require(x.Classify(@"C:\other\master.mdf").Scope=="OUTSIDE");
            Require(x.Classify("").Scope=="UNKNOWN");
            x.ProcessStart(12,10,12,t,"SqlLocalDB.exe");x.ProcessStart(13,12,13,t,"sqlservr.exe");
            x.ProcessStart(14,99,14,t,"sqlservr.exe");
            Require(x.procs[13].Relation=="DESCENDANT"&&x.procs[14].Relation=="SESSION_ONLY");
            var raw=x.Classify(@"\Device\HarddiskVolume42\MSSQLLocalDB\master.mdf");
            var dos=x.Classify(@"E:\MSSQLLocalDB\master.mdf");
            x.Start(1,100,13,t,raw,dos);x.End(1,t,0xc0000022);
            x.Start(2,101,13,t,x.Classify(@"C:\foo"),x.Classify(@"C:\foo"));x.End(2,t,0xc0000034);
            Require(x.groups.Count==2&&x.groups.Values.All(b=>b.Paired==1)&&x.objects.Count==0);
            x.Start(3,102,13,t,raw,dos);x.Invalidate(3);x.End(3,t,0);
            Require(x.collisions==1);
            byte[] bytes=Encoding.Unicode.GetBytes("x\0");
            Require(DecodePath(bytes,0)=="x"&&DecodePath(bytes[..2],0) is null);
        }
    }
}
